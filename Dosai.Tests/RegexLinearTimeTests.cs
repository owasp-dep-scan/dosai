using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Depscan;
using Depscan.Crypto;
using Xunit;

namespace Depscan.Tests;

[Collection(WallClockCollection.Name)]
public class RegexLinearTimeTests
{
    // Every regex that runs on tree content uses RegexOptions.NonBacktracking, so a hostile
    // file cannot buy quadratic matching. This test reflects over every static
    // member of the Dosai assembly that carries a Regex and fails when one is missing the
    // option, outside the allowlist below. The allowlist holds the patterns that do not run
    // on tree content, or whose input is bounded by something other than a file: user-supplied
    // pattern strings (compiled once with a one-second match timeout, the timeout counting as
    // no match for that value with a per-pattern count in the diagnostics, so a catastrophic
    // pattern costs one second per value), the child
    // process output of `dotnet --list-runtimes`, and lookaround splitters that only ever see
    // one identifier or one rendered display string.
    private static readonly (Type DeclaringType, string Member, string Reason)[] Allowlist =
    [
        (typeof(Depscan.DataFlow.DataFlowAnalyzer.ReDoSAnalyzer), "NestedQuantifierRegex", "parses user-supplied pattern strings, bounded to 200 characters"),
        (typeof(Depscan.DataFlow.DataFlowAnalyzer.ReDoSAnalyzer), "OverlappingAlternationRegex", "parses user-supplied pattern strings, bounded to 200 characters"),
        // The user-pattern matcher compiles --patterns regexes once with a match timeout; the
        // constructor is not a static Regex member, so this entry documents the reason the
        // timeout exists rather than excusing a scan.

        (typeof(Depscan.CallGraphs.GraphIdNormalizer), "PredefinedTypeNameRegex", "lookarounds have no NonBacktracking form; runs on rendered display strings, bounded by name length"),
    ];

    [Fact]
    public void EveryStaticRegex_CarriesNonBacktracking()
    {
        var assembly = typeof(Dosai).Assembly;
        var violations = new List<string>();
        var seen = 0;
        foreach (var type in assembly.GetTypes())
        {
            // The source generator's own implementation types (System.Text.RegularExpressions.Generated.*)
            // mirror the patterns the generator copied; the declaring types are the check.
            if (type.Namespace is null || !type.Namespace.StartsWith("System.Text.RegularExpressions.Generated", StringComparison.Ordinal))
            {
                ScanForRegexMembers(type, violations, ref seen);
            }
        }

        Assert.True(seen > 50, $"the reflection guard found only {seen} regexes; the scan is not seeing the assembly's patterns");
        Assert.True(violations.Count == 0,
            "a regex is missing NonBacktracking outside the allowlist:\n" + string.Join("\n", violations));
    }

    private static void ScanForRegexMembers(Type type, List<string> violations, ref int seen)
    {
        {
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.FieldType != typeof(Regex))
                {
                    continue;
                }
                seen++;
                if (IsAllowlisted(type, field.Name))
                {
                    continue;
                }
                var options = ((Regex)field.GetValue(null)!).Options;
                if (!options.HasFlag(RegexOptions.NonBacktracking))
                {
                    violations.Add($"{type.FullName}.{field.Name}: static Regex field without NonBacktracking");
                }
            }

            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (method.ReturnType != typeof(Regex) || method.GetParameters().Length != 0)
                {
                    continue;
                }

                var attribute = method.GetCustomAttribute<GeneratedRegexAttribute>();
                if (attribute is null)
                {
                    // A static Regex-returning method without the generator is one the guard
                    // cannot inspect; the source-scan test below catches new static calls.
                    continue;
                }
                seen++;
                if (!attribute.Options.HasFlag(RegexOptions.NonBacktracking) && !IsAllowlisted(type, method.Name))
                {
                    violations.Add($"{type.FullName}.{method.Name}: GeneratedRegex without NonBacktracking");
                }
            }
        }
    }

    private static bool IsAllowlisted(Type type, string member) =>
        Allowlist.Any(entry => entry.DeclaringType == type && entry.Member == member);

    // A new static Regex call with a literal pattern in Dosai/ fails here, unless it is on
    // the short allowlist: the dynamic user-pattern dispatch sites (value, pattern.Pattern),
    // the `dotnet --list-runtimes` output parse, and the dynamic glob compiler in
    // PathExclusions (patterns over CLI arguments).
    private static readonly (string File, string Marker, string Reason)[] StaticCallAllowlist =
    [
        ("Dosai/DataFlow/DataFlow.cs", "UserPatternRegex.IsMatch(value, pattern)", "user-supplied --patterns regexes keep their backtracking semantics, compiled once with a one-second match timeout"),
        ("Dosai/DataFlow/DataFlow.cs", "pattern.CompiledRegex = new Regex(pattern.Pattern, RegexOptions.CultureInvariant, MatchTimeout)", "the user-pattern compile: the --patterns regex with its match timeout"),
        ("Dosai/DataFlow/DataFlow.cs", "compiled = new Regex(pattern.Pattern, RegexOptions.CultureInvariant);", "a built-in pattern that uses a lookaround or backreference, which NonBacktracking cannot express: repo-authored, matched against short extracted names"),
        ("Dosai/DataFlow/DataFlowAssembly.cs", "UserPatternRegex.IsMatch(value, pattern)", "user-supplied --patterns regexes keep their backtracking semantics, compiled once with a one-second match timeout"),
        ("Dosai/Dosai.cs", "Regex.Matches(output, @\"\\[(.*?)\\]\")", "the output of `dotnet --list-runtimes`, not tree content"),
        ("Dosai/Infrastructure/PathExclusions.cs", "new Regex(regex.ToString(), options)", "the --exclude glob compiler: patterns over CLI arguments"),
        ("Dosai/Projects/MsBuildImports.cs", "PropertyRegexes.GetOrAdd(propertyName, static name => new Regex(", "the name is Regex.Escaped into the pattern, which then runs NonBacktracking"),
        ("Dosai/Projects/MsBuildImports.cs", "ItemRegexes.GetOrAdd(itemName, static name => new Regex(", "the name is Regex.Escaped into the pattern, which then runs NonBacktracking"),
        ("Dosai/Projects/MsBuildImports.cs", "ReservedPropertyRegexes.GetOrAdd(property, static name => new Regex(Regex.Escape(name)", "an escaped literal that runs NonBacktracking"),
        ("Dosai/Crypto/CryptoAnalysis.cs", "Regex.Matches(identifier,", "the CamelCase splitter: one identifier per call, see its comment"),
    ];

    [Fact]
    public void NoNewStaticRegexCalls_WithLiteralPatterns()
    {
        var projectDirectory = FindProjectDirectory();
        var violations = new List<string>();
        foreach (var sourceFile in Directory.EnumerateFiles(projectDirectory, "*.cs", SearchOption.AllDirectories))
        {
            // Forward slashes on every OS: the allowlist entries are written with them, and
            // Windows' backslash form never matched, which flagged every allowlisted call on
            // that platform.
            var relative = Path.GetRelativePath(Path.GetDirectoryName(projectDirectory)!, sourceFile).Replace('\\', '/');
            foreach (var line in File.ReadAllLines(sourceFile))
            {
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }
                var staticCall = System.Text.RegularExpressions.Regex.IsMatch(trimmed, "(?<![A-Za-z0-9_.])Regex\\.(?:Match|Matches|IsMatch|Replace|Split)\\(")
                    || trimmed.Contains("new Regex(", StringComparison.Ordinal);
                if (!staticCall)
                {
                    continue;
                }

                // A literal pattern declared inline with NonBacktracking on the same line is
                // the documented form for the misuse-check tables.
                if (trimmed.Contains("NonBacktracking", StringComparison.Ordinal))
                {
                    continue;
                }

                // GeneratedRegex declarations and their options lines carry no static calls.
                if (trimmed.Contains("GeneratedRegex", StringComparison.Ordinal))
                {
                    continue;
                }

                if (StaticCallAllowlist.Any(entry => entry.File == relative && trimmed.Contains(entry.Marker, StringComparison.Ordinal)))
                {
                    continue;
                }

                violations.Add($"{relative}: {trimmed.Trim()}");
            }
        }

        Assert.True(violations.Count == 0,
            "a new static Regex call appeared in Dosai/ outside the allowlist:\n" + string.Join("\n", violations));
    }

    private static string FindProjectDirectory()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "Dosai", "Dosai.csproj")))
        {
            current = current.Parent;
        }
        Assert.NotNull(current);
        return Path.Combine(current!.FullName, "Dosai");
    }

    // ------------------------------------------------------------------ timing per attack shape

    private static string Repeat(string token, int size, string prefix = "", string suffix = "")
    {
        var builder = new StringBuilder(size + 64);
        builder.Append(prefix);
        while (builder.Length + token.Length + suffix.Length <= size)
        {
            builder.Append(token);
        }
        builder.Append(suffix);
        return builder.ToString();
    }

    private static void WriteTree((string Name, string Content)[] files, out TemporaryDirectory root)
    {
        root = new TemporaryDirectory();
        foreach (var (name, content) in files)
        {
            var path = Path.Combine(root.Path, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }
        var project = Path.Combine(root.Path, "App.csproj");
        if (!File.Exists(project))
        {
            File.WriteAllText(project, "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
        }
    }

    private static void AssertCompletes(string name, Action scan)
    {
        // Generous bound: a healthy scan of a 512 KB hostile file finishes in seconds, and a
        // quadratic regression costs minutes at this size, so the test is stable on CI while
        // still failing the regression it exists for.
        var watch = Stopwatch.StartNew();
        scan();
        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"{name} took {watch.Elapsed.TotalSeconds:F1}s: a super-linear regex is back.");
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-redos-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public void HostileProjectSdkAttributeFile_ScansLinearly()
    {
        WriteTree([("Hostile.csproj", Repeat("<Project ", 512 * 1024))], out var root);
        AssertCompletes("methods on a hostile .csproj (ProjectSdkAttributeRegex)", () => Dosai.GetMethodsSlice(root.Path));
    }

    [Fact]
    public void HostileAssemblyNameFile_ScansLinearly()
    {
        WriteTree([("Hostile.csproj", Repeat("<AssemblyName ", 512 * 1024))], out var root);
        AssertCompletes("methods on a hostile .csproj (AssemblyNameRegex)", () => Dosai.GetMethodsSlice(root.Path));
    }

    [Fact]
    public void HostileMsBuildAttributeFile_ScansLinearly()
    {
        WriteTree([("Directory.Build.props", Repeat("a", 512 * 1024))], out var root);
        AssertCompletes("methods on a hostile .props (MsBuild attribute regex)", () => Dosai.GetMethodsSlice(root.Path));
    }

    [Fact]
    public void HostileRazorPageFile_ScansLinearly()
    {
        WriteTree([("Pages/Blank.razor", Repeat("\n", 512 * 1024))], out var root);
        AssertCompletes("methods on a hostile .razor (page directive)", () => Dosai.GetMethodsSlice(root.Path));
    }

    [Fact]
    public void HostileRazorAuthorizeFile_ScansLinearly()
    {
        WriteTree([("Pages/Authorize.razor", Repeat("@page \"/x\"\n@attribute [Authorize(", 512 * 1024 / 26))], out var root);
        AssertCompletes("methods on a hostile .razor (Authorize directive)", () => Dosai.GetMethodsSlice(root.Path));
    }

    [Fact]
    public void HostileProtobufFile_ScansLinearly()
    {
        WriteTree([("Api.proto", Repeat("package p", 512 * 1024)), ("Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>")], out var root);
        AssertCompletes("methods on a hostile .proto (package)", () => Dosai.GetMethodsSlice(root.Path));
    }

    [Fact]
    public void HostileFSharpFile_ScansLinearly()
    {
        WriteTree([("Hostile.fs", Repeat("open ", 512 * 1024))], out var root);
        AssertCompletes("methods on a hostile .fs (open)", () => Dosai.GetMethodsSlice(root.Path));
    }

    [Fact]
    public void HostileCppFile_ScansLinearly()
    {
        WriteTree([("Hostile.cpp", Repeat("Foo", 512 * 1024))], out var root);
        AssertCompletes("crypto on a hostile .cpp (function call)", () => CryptoAnalyzer.Analyze(root.Path));
    }

    [Fact]
    public void HostileCryptoIvFile_ScansLinearly()
    {
        // The report's attack shape: one long identifier line, on which the old backtracking
        // engine retried the name scan from every position.
        WriteTree([("Hostile.cs", Repeat("a", 512 * 1024))], out var root);
        AssertCompletes("crypto on a hostile .cs (Iv assignment)", () => CryptoAnalyzer.Analyze(root.Path));
    }

    [Fact]
    public void HostileRouteTemplateFile_ScansLinearly()
    {
        var template = Repeat("[HttpGet(\"{controller=Home}\")]\npublic void H() { }\n", 512 * 1024 / 42);
        WriteTree([("Controllers/Tokens.cs", "public class C : Microsoft.AspNetCore.Mvc.ControllerBase\n" + template)], out var root);
        AssertCompletes("methods on a hostile controller (route tokens)", () => Dosai.GetMethodsSlice(root.Path));
    }
}
