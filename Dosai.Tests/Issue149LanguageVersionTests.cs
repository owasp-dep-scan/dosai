using Depscan;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Depscan.Tests;

/// <summary>
///     Issue #149: parsing every file at C# preview changed what already-legal code binds to. A
///     net8.0 project parsed at C# 14 bound <c>names.Reverse()</c> on an array to the span
///     extension (returning void, which also lost the <c>ToArray</c> chained on it and the calls
///     inside the loop over it) and read a <c>field</c> identifier in a property accessor as the
///     synthesized backing field. The tree now parses at the version its projects build with:
///     the project's <c>&lt;LangVersion&gt;</c>, else the target framework's documented default,
///     and a tree of disagreeing projects compiles each version on its own because one compilation
///     holds one language version. Fixtures are temporary directories.
/// </summary>
public class Issue149LanguageVersionTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue149-" + Guid.NewGuid().ToString("N"));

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
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private const string Net8Project = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <OutputType>Library</OutputType>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>
</Project>
""";

    // Both constructs changed meaning between C# 12 and C# 14: `names.Reverse()` on an array
    // gained a void-returning span extension as a candidate, and `field` in an accessor became
    // the synthesized backing field's keyword.
    private const string NamesSource = """
using System;
using System.Linq;
using Newtonsoft.Json;

namespace Repro
{
    public static class Names
    {
        public static string[] Backwards(string[] names)
        {
            return names.Reverse().ToArray();
        }

        public static void Print(string[] names)
        {
            foreach (var name in names.Reverse())
            {
                Console.WriteLine(JsonConvert.SerializeObject(name));
            }
        }
    }
}
""";

    private const string HolderSource = """
using System.Reflection;

namespace Repro
{
    public class Holder
    {
        private readonly FieldInfo field;

        public Holder(FieldInfo info)
        {
            field = info;
        }

        public object Current
        {
            get { return field.GetValue(null); }
        }

        public object Read(object target)
        {
            return field.GetValue(target);
        }
    }
}
""";

    [Fact]
    public void GetMethods_Net8Project_ParsesAtCSharp12AndKeepsTheCallsItsBuildMakes()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", Net8Project);
        Write(fixture.Path, "Names.cs", NamesSource);
        Write(fixture.Path, "Holder.cs", HolderSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var reverse = slice.MethodCalls!.Where(call => call.TargetId!.Contains("Reverse", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(reverse);
        // The array binds the LINQ extension the net8.0 build binds, not the span extension a
        // C# 14 parse reaches for, and the loop body keeps its calls.
        Assert.All(reverse, call => Assert.DoesNotContain("MemoryExtensions", call.TargetId, StringComparison.Ordinal));
        Assert.Contains(slice.MethodCalls!, call => call.TargetId!.Contains("Enumerable.ToArray", StringComparison.Ordinal));
        Assert.Contains(slice.MethodCalls!, call => call.TargetId!.Contains("JsonConvert.SerializeObject", StringComparison.Ordinal));
        // The accessor's `field` identifier reads the FieldInfo, so both GetValue calls have
        // rows; a C# 14 parse loses the getter's.
        var getterRows = slice.MethodCalls!.Where(call => call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, getterRows.Count);
        Assert.DoesNotContain(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("build at different C# versions", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_ExplicitPreviewLangVersion_KeepsThePreviewParse()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Repro.csproj", Net8Project.Replace("<OutputType>Library</OutputType>", "<OutputType>Library</OutputType><LangVersion>preview</LangVersion>", StringComparison.Ordinal));
        Write(fixture.Path, "Names.cs", NamesSource);
        Write(fixture.Path, "Holder.cs", HolderSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The project pins preview itself, so the accessor's `field` is the synthesized backing
        // field again and the getter's GetValue stays unrecorded, exactly as its own build
        // behaves. That answer depends on the language version alone. What `names.Reverse()`
        // binds to does not: the span extension at preview, but only while the base library has
        // no `Enumerable.Reverse(T[])` overload, which .NET 10 and later add, so a machine
        // without the net8.0 reference pack (a plain .NET 11 SDK image) binds the LINQ method
        // either way.
        Assert.Equal(1, slice.MethodCalls!.Count(call => call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)));
        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
        Assert.DoesNotContain(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("different C# versions", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_MixedProjects_EachParsesAtItsOwnVersionAndNamesTheDifference()
    {
        using var fixture = new TempDir();
        WriteMixedTree(fixture.Path);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("build at different C# versions", StringComparison.Ordinal) && diagnostic.Contains("C# 14", StringComparison.Ordinal) && diagnostic.Contains("C# 12", StringComparison.Ordinal));
        // The net8.0 project's accessor reads a field named `field` (C# 12), as its build does:
        // both GetValue calls have rows, which a tree parsed at the highest version (C# 14)
        // lost for the getter's.
        Assert.Equal(2, slice.MethodCalls!.Count(call => call.FileName == "Holder.cs" && call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)));
        // The net10.0 project's `field` keyword is the backing field (C# 14): `field.Trim()`
        // is a string call, which a C# 12 parse would leave unbound.
        Assert.Contains(slice.MethodCalls!, call => call.FileName == "Named.cs" && call.TargetId!.Contains(".Trim(", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
    }

    [Fact]
    public void GetMethods_MixedProjects_CallsIntoAnotherVersionsFilesStillBind()
    {
        using var fixture = new TempDir();
        WriteMixedTree(fixture.Path);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The net10.0 project calls a class of the net8.0 project: that file is compiled into
        // the net10.0 compilation too (parsed again at C# 14, bound only), so the call resolves
        // to the source member and the callee's own rows are not listed twice.
        Assert.Contains(slice.MethodCalls!, call => call.FileName == "Caller.cs" && call.TargetId!.Contains("Greeter.Hello", StringComparison.Ordinal));
        Assert.Single(slice.Methods!, method => method.ClassName == "Greeter" && method.Name == "Hello");
        Assert.Single(slice.Methods!, method => method.ClassName == "Holder" && method.Name == "Read");
    }

    [Fact]
    public void GetMethods_MixedProjects_AreByteIdenticalForEveryWorkerCount()
    {
        using var fixture = new TempDir();
        WriteMixedTree(fixture.Path);
        var previous = Depscan.Dosai.MaxSymbolAnalysisWorkers;
        try
        {
            var outputs = new List<string>();
            foreach (var workers in new[] { 1, 8 })
            {
                Depscan.Dosai.MaxSymbolAnalysisWorkers = workers;
                var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);
                outputs.Add(string.Join('\n', slice.MethodCalls!.Select(call => $"{call.FileName}:{call.LineNumber} {call.TargetId}")) + "\n" + string.Join('\n', slice.Methods!.Select(method => $"{method.ClassName}.{method.Name}")));
            }

            Assert.Equal(outputs[0], outputs[1]);
        }
        finally
        {
            Depscan.Dosai.MaxSymbolAnalysisWorkers = previous;
        }
    }

    [Fact]
    public void DataFlowsAndCrypto_MixedProjects_CompileEachVersionOnItsOwn()
    {
        using var fixture = new TempDir();
        WriteMixedTree(fixture.Path);

        var flows = DataFlowAnalyzer.Analyze(fixture.Path);
        var crypto = CryptoAnalyzer.Analyze(fixture.Path);

        Assert.Contains(flows.Diagnostics, diagnostic => diagnostic.Contains("several C# language versions", StringComparison.Ordinal));
        Assert.Contains(crypto.Diagnostics, diagnostic => diagnostic.Contains("several C# language versions", StringComparison.Ordinal));
        Assert.DoesNotContain(flows.Diagnostics, diagnostic => diagnostic.Contains("Inconsistent language versions", StringComparison.Ordinal));
    }

    /// <summary>
    ///     A net8.0 project (C# 12) with a class a net10.0 project (C# 14) calls, and a net10.0
    ///     project whose accessor uses the C# 14 <c>field</c> keyword.
    /// </summary>
    private static void WriteMixedTree(string root)
    {
        var old = System.IO.Path.Combine(root, "Old");
        var modern = System.IO.Path.Combine(root, "Modern");
        Write(old, "Old.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(modern, "Modern.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
        Write(old, "Holder.cs", HolderSource);
        Write(old, "Greeter.cs", "namespace Old;\n\npublic class Greeter\n{\n    public string Hello() => \"hello\";\n}\n");
        Write(modern, "Caller.cs", "namespace Modern;\n\npublic class Caller\n{\n    public string Run() => new Old.Greeter().Hello();\n}\n");
        Write(modern, "Named.cs", "namespace Modern;\n\npublic class Named\n{\n    public string Name { get => field.Trim(); set; } = \"x\";\n}\n");
    }

    [Fact]
    public void GetMethods_MixedProjects_DispatchFromALibraryReachesImplementersAtAnotherVersion()
    {
        using var fixture = new TempDir();
        var lib = System.IO.Path.Combine(fixture.Path, "Lib");
        var app = System.IO.Path.Combine(fixture.Path, "App");
        Write(lib, "Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(app, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
        Write(lib, "Plugin.cs", "namespace Lib;\n\npublic interface IPlugin { void Run(); }\n\npublic static class Runner\n{\n    public static void RunAll(IPlugin plugin) { plugin.Run(); }\n}\n");
        Write(app, "AppPlugin.cs", "namespace App;\n\npublic sealed class AppPlugin : Lib.IPlugin\n{\n    public void Run() { }\n}\n");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The call site sits in the net8.0 project; its implementer in the net10.0 project, whose
        // compilation holds a C# 14 copy of the interface's file.
        Assert.Contains(slice.CallGraph?.Edges ?? [], edge => edge.SourceId!.Contains("RunAll", StringComparison.Ordinal)
            && edge.EvidenceKind == AnalysisEvidenceKind.SourceRoslynVirtualCandidate
            && edge.TargetId!.Contains("AppPlugin.Run", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_FileBasedAppBesideNet48Project_NeverRaisesTheProjectsVersion()
    {
        using var fixture = new TempDir();
        var legacy = System.IO.Path.Combine(fixture.Path, "Legacy");
        Write(legacy, "Legacy.csproj", Net48Project);
        Write(legacy, "Holder.cs", HolderSource);
        Write(System.IO.Path.Combine(fixture.Path, "tools"), "report.cs", "#!/usr/bin/env dotnet\nSystem.Console.WriteLine(\"report\");\n");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The project keeps C# 7.3, where `field` is an ordinary identifier: both GetValue
        // calls have rows. The app parses and compiles on its own.
        Assert.Equal(2, slice.MethodCalls!.Count(call => call.FileName == "Holder.cs" && call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)));
        Assert.Contains(slice.MethodCalls!, call => call.FileName == "report.cs" && call.TargetId!.Contains("Console.WriteLine", StringComparison.Ordinal));
        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
        Assert.Equal(7, LanguageVersionDetection.ForRoot(fixture.Path).Choice.Major);
        Assert.True(LanguageVersionDetection.ForFile(fixture.Path, System.IO.Path.Combine(fixture.Path, "tools", "report.cs")).IsPreview);
        Assert.True(LanguageVersionDetection.IsFileBasedApp(fixture.Path, System.IO.Path.Combine(fixture.Path, "tools", "report.cs")));
        Assert.False(LanguageVersionDetection.IsFileBasedApp(fixture.Path, System.IO.Path.Combine(legacy, "Holder.cs")));
    }

    [Fact]
    public void GetMethods_LooseSnippetWithoutDirectives_GetsItsOwnVersion_AndALooseClassFollowsTheTree()
    {
        using var fixture = new TempDir();
        var legacy = System.IO.Path.Combine(fixture.Path, "Legacy");
        Write(legacy, "Legacy.csproj", Net48Project);
        Write(legacy, "Holder.cs", HolderSource);
        var snippet = Write(System.IO.Path.Combine(fixture.Path, "docs", "snippets"), "hello.cs", "System.Console.WriteLine(\"snippet\");\n");
        var loose = Write(System.IO.Path.Combine(fixture.Path, "docs", "snippets"), "Helper.cs", "namespace Docs { public class Helper { public string Name() => \"h\"; } }\n");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Equal(2, slice.MethodCalls!.Count(call => call.FileName == "Holder.cs" && call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)));
        Assert.Contains(slice.MethodCalls!, call => call.FileName == "hello.cs" && call.TargetId!.Contains("Console.WriteLine", StringComparison.Ordinal));
        Assert.Contains(slice.Methods!, method => method.ClassName == "Helper" && method.Name == "Name");
        Assert.True(LanguageVersionDetection.ForFile(fixture.Path, snippet).IsPreview);
        Assert.True(LanguageVersionDetection.IsFileBasedApp(fixture.Path, snippet));
        // A loose class is no entry point: it follows the tree's representative, not a version of its own.
        Assert.False(LanguageVersionDetection.IsFileBasedApp(fixture.Path, loose));
        Assert.Equal(LanguageVersionDetection.ForRoot(fixture.Path).Choice, LanguageVersionDetection.ForFile(fixture.Path, loose));
    }

    [Fact]
    public void GetMethods_FileBasedAppWithItsOwnLangVersion_ParsesAtIt()
    {
        using var fixture = new TempDir();
        var modern = System.IO.Path.Combine(fixture.Path, "Modern");
        Write(modern, "Modern.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");
        Write(modern, "A.cs", "namespace M { public class A { public int V() => 1; } }\n");
        var app = Write(System.IO.Path.Combine(fixture.Path, "tools"), "old.cs", "#:property LangVersion=12\nSystem.Console.WriteLine(\"old\");\n");

        var version = LanguageVersionDetection.ForFile(fixture.Path, app);

        Assert.Equal(12, version.Major);
        Assert.Equal(14, LanguageVersionDetection.ForRoot(fixture.Path).Choice.Major);
    }

    [Fact]
    public void GetMethods_AboveRootDirectoryBuildProps_IsNeverReadOrNamedUnderConfinement()
    {
        using var fixture = new TempDir();
        // The props file above the confined root sets a version and, being unreadable or not,
        // must neither be probed, named, nor change the project's C# 7.3 parse.
        Write(fixture.Path, "Directory.Build.props", LatestProps);
        var confined = System.IO.Path.Combine(fixture.Path, "confined");
        var legacy = System.IO.Path.Combine(confined, "Legacy");
        Write(legacy, "Legacy.csproj", Net48Project);
        Write(legacy, "Holder.cs", HolderSource);

        MethodsSlice confinedSlice;
        using (SafeFileRead.ConfineTo(confined))
        {
            LanguageVersionDetection.ResetCache();
            confinedSlice = Depscan.Dosai.GetMethodsSlice(legacy);
        }

        Assert.Equal(2, confinedSlice.MethodCalls!.Count(call => call.FileName == "Holder.cs" && call.TargetId!.Contains("FieldInfo.GetValue", StringComparison.Ordinal)));
        Assert.DoesNotContain(confinedSlice.Diagnostics ?? [], diagnostic => diagnostic.Contains("Directory.Build", StringComparison.Ordinal));
        Assert.DoesNotContain(confinedSlice.Diagnostics ?? [], diagnostic => diagnostic.Contains("could not be read", StringComparison.Ordinal));

        // Inside the confined root the lookup still runs, and an unconfined scan still reads
        // the file above its root.
        Write(confined, "Directory.Build.props", LatestProps);
        LanguageVersionDetection.ResetCache();
        MethodsSlice inside;
        using (SafeFileRead.ConfineTo(confined))
        {
            inside = Depscan.Dosai.GetMethodsSlice(legacy);
        }

        Assert.Contains(inside.Diagnostics ?? [], diagnostic => diagnostic.Contains("above the scan root", StringComparison.Ordinal) && diagnostic.Contains("Directory.Build.props", StringComparison.Ordinal) && !diagnostic.Contains("../../", StringComparison.Ordinal));
    }

    private const string RecordSource = """
namespace System.Runtime.CompilerServices { internal static class IsExternalInit { } }

namespace Legacy
{
    public record Order(string Id, decimal Total)
    {
        public string Describe() => System.String.Format("{0}:{1}", Id, Total);
    }

    public static class Shop
    {
        public static string Run() => new Order("a", 1m).Describe();
    }
}
""";

    private const string Net48Project = "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net48</TargetFramework></PropertyGroup></Project>\n";

    private static string LatestProps => "<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>\n";

    /// <summary>The record parsed: its members belong to the type, not to the placeholder a failed parse leaves.</summary>
    private static void AssertRecordParsed(MethodsSlice slice)
    {
        Assert.Contains(slice.Methods!, method => method.ClassName == "Order" && method.Name == "Describe");
        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
    }

    [Fact]
    public void GetMethods_LangVersionInAFileDirectoryBuildPropsImports_IsRead()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Directory.Build.props", "<Project>\n  <Import Project=\"build/Common.props\" />\n</Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "build"), "Common.props", LatestProps);
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Legacy.csproj", Net48Project);
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Order.cs", RecordSource);

        AssertRecordParsed(Depscan.Dosai.GetMethodsSlice(fixture.Path));
    }

    [Fact]
    public void GetMethods_CommentedOutLangVersion_IsNotRead()
    {
        using var fixture = new TempDir();
        var app = System.IO.Path.Combine(fixture.Path, "App");
        Write(app, "Directory.Build.props", "<Project>\n  <PropertyGroup>\n    <!-- Older branches pinned <LangVersion>7.3</LangVersion>; the SDK default applies now. -->\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n</Project>\n");
        Write(app, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(app, "Order.cs", "namespace App;\n\npublic record Order(string Id, decimal Total)\n{\n    public string Describe() => string.Format(\"{0}:{1}\", Id, Total);\n}\n");

        var slice = Depscan.Dosai.GetMethodsSlice(app);

        Assert.Contains(slice.Methods!, method => method.ClassName == "Order" && method.Name == "Describe");
        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
        Assert.Equal(12, LanguageVersionDetection.ForRoot(app).Choice.Major);
    }

    [Fact]
    public void GetMethods_LangVersionThroughAPropertyReference_IsResolved()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Directory.Build.props", "<Project><PropertyGroup><RepoLangVersion>latest</RepoLangVersion><LangVersion>$(RepoLangVersion)</LangVersion></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Legacy.csproj", Net48Project);
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Order.cs", RecordSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        AssertRecordParsed(slice);
        Assert.DoesNotContain(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("refers to a property Dosai cannot evaluate", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_LangVersionThroughAnUnknownProperty_ParsesHighAndSaysSo()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Directory.Build.props", "<Project><PropertyGroup><LangVersion>$(FromTheEnvironment)</LangVersion></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Legacy.csproj", Net48Project);
        Write(System.IO.Path.Combine(fixture.Path, "Legacy"), "Order.cs", RecordSource);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        AssertRecordParsed(slice);
        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("'$(FromTheEnvironment)'", StringComparison.Ordinal) && diagnostic.Contains("cannot evaluate", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_ScanOfASubdirectory_ReadsTheDirectoryBuildPropsAboveTheRoot()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Directory.Build.props", LatestProps);
        var legacy = System.IO.Path.Combine(fixture.Path, "src", "Legacy");
        Write(legacy, "Legacy.csproj", Net48Project);
        Write(legacy, "Order.cs", RecordSource);

        var slice = Depscan.Dosai.GetMethodsSlice(legacy);

        AssertRecordParsed(slice);
        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("above the scan root", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_ConditionedLangVersion_DoesNotLowerAnotherTarget()
    {
        using var fixture = new TempDir();
        var lib = System.IO.Path.Combine(fixture.Path, "Lib");
        Write(lib, "Lib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFrameworks>netstandard2.0;net8.0</TargetFrameworks>\n  </PropertyGroup>\n  <PropertyGroup Condition=\"'$(TargetFramework)' == 'netstandard2.0'\">\n    <LangVersion>8.0</LangVersion>\n  </PropertyGroup>\n</Project>\n");
        Write(lib, "Modern.cs", "#if NET8_0_OR_GREATER\nnamespace Lib.Modern;\n\npublic readonly record struct Point(int X, int Y)\n{\n    public int Length() => System.Math.Max(X, Y);\n}\n\npublic static class Geometry\n{\n    public static int Run() => new Point(1, 2).Length();\n}\n#endif\n");

        var slice = Depscan.Dosai.GetMethodsSlice(lib);

        Assert.Contains(slice.Methods!, method => method.ClassName == "Point" && method.Name == "Length");
        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
        Assert.Equal(12, LanguageVersionDetection.ForRoot(lib).Choice.Major);
        Assert.Contains(slice.Diagnostics ?? [], diagnostic => diagnostic.Contains("under a condition", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_LatestOnNet11_IsCSharp15()
    {
        using var fixture = new TempDir();
        var app = System.IO.Path.Combine(fixture.Path, "App");
        Write(app, "App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework><LangVersion>latest</LangVersion></PropertyGroup></Project>\n");
        Write(app, "Pets.cs", "namespace App;\n\npublic record Cat(string Name);\npublic record Dog(string Name);\npublic union Pet(Cat, Dog);\n\npublic static class Vet\n{\n    public static string Name(Pet pet) => pet switch\n    {\n        Cat c => c.Name.ToUpperInvariant(),\n        Dog d => d.Name.ToLowerInvariant(),\n    };\n}\n");

        var slice = Depscan.Dosai.GetMethodsSlice(app);

        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
        Assert.True(LanguageVersionDetection.ForRoot(app).Choice.IsPreview);
    }

    [Fact]
    public void GetMethods_FileBasedAppBesideAnOlderProject_ParsesAtTheSdksVersionOnItsOwn()
    {
        using var fixture = new TempDir();
        var legacy = System.IO.Path.Combine(fixture.Path, "Legacy");
        Write(legacy, "Legacy.csproj", Net48Project);
        Write(legacy, "Shop.cs", "namespace Legacy\n{\n    public static class Shop\n    {\n        public static string Run() => System.String.Concat(\"a\", \"b\");\n    }\n}\n");
        Write(System.IO.Path.Combine(fixture.Path, "tools"), "report.cs", "#!/usr/bin/env dotnet\n#:package Newtonsoft.Json@13.0.3\nvar order = new Order(\"a\", 1m);\nSystem.Console.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(order.Describe()));\n\nrecord Order(string Id, decimal Total)\n{\n    public string Describe() => string.Format(\"{0}:{1}\", Id, Total);\n}\n");

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        Assert.Contains(slice.Methods!, method => method.ClassName == "Order" && method.Name == "Describe");
        Assert.DoesNotContain(slice.Methods!, method => method.ClassName == "<invalid-global-code>");
        // The app builds at the SDK's version on its own; the tree's representative is the project's.
        Assert.Equal(7, LanguageVersionDetection.ForRoot(fixture.Path).Choice.Major);
        Assert.True(LanguageVersionDetection.ForFile(fixture.Path, System.IO.Path.Combine(fixture.Path, "tools", "report.cs")).IsPreview);
    }

    [Fact]
    public void GetMethods_ProjectsAtTheSameVersion_GiveNoDisagreementNote()
    {
        using var fixture = new TempDir();
        Write(System.IO.Path.Combine(fixture.Path, "AWin"), "AWin.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0-windows</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "BCore"), "BCore.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "BCore"), "B.cs", "namespace B { public class C { public int M() => 1; } }\n");

        var notes = LanguageVersionDetection.ForRoot(fixture.Path).Notes;

        Assert.DoesNotContain(notes, note => note.Contains("different C# versions", StringComparison.Ordinal));
    }

    [Fact]
    public void GetMethods_MixedVersions_NoteExplainsTheRoslynLimit()
    {
        using var fixture = new TempDir();
        Write(System.IO.Path.Combine(fixture.Path, "A"), "A.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "B"), "B.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>\n");

        var notes = LanguageVersionDetection.ForRoot(fixture.Path).Notes;

        Assert.Contains(notes, note => note.Contains("Roslyn rejects a compilation whose syntax trees carry different language versions", StringComparison.Ordinal));
    }

    [Fact]
    public void Roslyn_RejectsATreeAtAnotherLanguageVersionInOneCompilation()
    {
        // The fact the per-version compilations stand on: a project's own version cannot be given
        // to its files beside another project's in one compilation.
        var low = CSharpSyntaxTree.ParseText("class A {}", new CSharpParseOptions(LanguageVersion.CSharp12));
        var high = CSharpSyntaxTree.ParseText("class B {}", new CSharpParseOptions(LanguageVersion.CSharp14));
        Assert.Throws<ArgumentException>(() => CSharpCompilation.Create("mixed", [low, high]));
    }

    [Fact]
    public void ParseExplicit_LatestNeverFallsBelowTheTargetsDefault()
    {
        AssertPreview(LanguageVersionDetection.ParseExplicit("latest", LanguageVersionDetection.ForTargetFramework("net11.0"))!.Value);
        AssertPreview(LanguageVersionDetection.ParseExplicit("default", LanguageVersionDetection.ForTargetFramework("net11.0"))!.Value);
        AssertChoice(LanguageVersionDetection.ParseExplicit("latestMajor", LanguageVersionDetection.ForTargetFramework("net8.0"))!.Value, LanguageVersionDetection.LatestNamedMajor, 0);
    }

    [Fact]
    public void ForTargetFramework_MapsTheSdkDefaults()
    {
        AssertPreview(LanguageVersionDetection.ForTargetFramework("net11.0"));
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net10.0"), 14, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net9.0"), 13, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net8.0"), 12, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net7.0"), 11, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net6.0"), 10, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net5.0"), 9, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netcoreapp3.1"), 8, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netcoreapp2.1"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netstandard2.1"), 8, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netstandard2.0"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("netstandard1.6"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net48"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net472"), 7, 3);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("net8.0-windows"), 12, 0);
        AssertChoice(LanguageVersionDetection.ForTargetFramework("junk"), 7, 3);
    }

    [Fact]
    public void ParseExplicit_MapsTheSdkLangVersionValues()
    {
        AssertPreview(LanguageVersionDetection.ParseExplicit("preview")!.Value);
        AssertPreview(LanguageVersionDetection.ParseExplicit("Preview")!.Value);
        AssertChoice(LanguageVersionDetection.ParseExplicit("latest")!.Value, LanguageVersionDetection.LatestNamedMajor, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("latestMajor")!.Value, LanguageVersionDetection.LatestNamedMajor, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("default")!.Value, LanguageVersionDetection.LatestNamedMajor, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("12")!.Value, 12, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("12.0")!.Value, 12, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("9")!.Value, 9, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("7.3")!.Value, 7, 3);
        AssertChoice(LanguageVersionDetection.ParseExplicit("7.1")!.Value, 7, 1);
        AssertChoice(LanguageVersionDetection.ParseExplicit("7")!.Value, 7, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("iso-2")!.Value, 2, 0);
        AssertChoice(LanguageVersionDetection.ParseExplicit("1")!.Value, 1, 0);
        // A version the referenced compiler cannot name parses at Preview.
        AssertPreview(LanguageVersionDetection.ParseExplicit("15")!.Value);
        AssertPreview(LanguageVersionDetection.ParseExplicit("15.0")!.Value);
        Assert.Null(LanguageVersionDetection.ParseExplicit("$(PropertyVersion)"));
        Assert.Null(LanguageVersionDetection.ParseExplicit("banana"));
        Assert.Null(LanguageVersionDetection.ParseExplicit(null));
    }

    [Fact]
    public void ParseExplicit_AndDefaults_RankPreviewAboveEveryNamedVersion()
    {
        var preview = LanguageVersionDetection.ForTargetFramework("net11.0");
        var csharp14 = LanguageVersionDetection.ForTargetFramework("net10.0");
        var csharp12 = LanguageVersionDetection.ForTargetFramework("net8.0");
        Assert.True(preview.CompareTo(csharp14) > 0);
        Assert.True(csharp14.CompareTo(csharp12) > 0);
        Assert.True(csharp12.CompareTo(LanguageVersionDetection.ForTargetFramework("net48")) > 0);
        Assert.Equal("C# 12", csharp12.DisplayName);
        Assert.Equal("preview", preview.DisplayName);
    }

    private static void AssertPreview(LanguageVersionDetection.LanguageVersionChoice choice)
    {
        Assert.True(choice.IsPreview);
        Assert.Equal(LanguageVersion.Preview, choice.Version);
    }

    private static void AssertChoice(LanguageVersionDetection.LanguageVersionChoice choice, int major, int minor)
    {
        Assert.False(choice.IsPreview);
        Assert.Equal(major, choice.Major);
        Assert.Equal(minor, choice.Minor);
    }
}
