using System.Text.Json;
using System.Text.RegularExpressions;
using Depscan.Infrastructure;

namespace Depscan.Projects;

/// <summary>
///     The shared frameworks (beyond Microsoft.NETCore.App) a scan root references, detected
///     from the same inputs MSBuild uses: the SDK attribute, explicit
///     <c>&lt;FrameworkReference&gt;</c> items, <c>UseWindowsForms</c>/<c>UseWPF</c>,
///     project.assets.json's per-target frameworkReferences, and
///     <c>*.runtimeconfig.json</c> (issue #74).
/// </summary>
/// <remarks>
///     The SDK-implied references mirror what the SDKs declare on disk:
///     <c>Microsoft.NET.Sdk.Web/Targets/Sdk.Server.props</c> adds
///     <c>Microsoft.AspNetCore.App</c> for .NETCoreApp 3.0+, and
///     <c>Microsoft.NET.Sdk.WindowsDesktop/targets/Microsoft.NET.Sdk.WindowsDesktop.props</c>
///     adds <c>Microsoft.WindowsDesktop.App</c> (both), <c>.WPF</c> or <c>.WindowsForms</c>
///     depending on the two Use* properties. The Worker, Razor and Blazor Web Assembly SDKs
///     add none of their own.
/// </remarks>
internal static partial class TreeFrameworks
{
    public static List<(string Name, string Evidence)> Detect(string root) => Detect(root, null);

    /// <summary>
    ///     The shared frameworks the tree declares. With a <paramref name="projectFilter" /> only
    ///     the projects it accepts count, and the restore and runtime-config evidence (which is
    ///     not tied to one project file here) is left out: the answer for one family of a mixed
    ///     tree, whose shared-framework notes must name only that family's own projects.
    /// </summary>
    public static List<(string Name, string Evidence)> Detect(string root, Func<string, bool>? projectFilter)
    {
        var frameworks = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var projects = SafeFileRead.EnumerateTreeFiles(root, "*.csproj")
                .Concat(SafeFileRead.EnumerateTreeFiles(root, "*.fsproj"))
                .Concat(SafeFileRead.EnumerateTreeFiles(root, "*.vbproj"))
                .Where(file => !MsBuildImports.IsUnderBuildDirectory(root, file))
                .Where(file => projectFilter is null || projectFilter(file))
                .Order(SafeFileRead.PathComparer)
                .ToList();
            foreach (var project in projects)
            {
                if (!SafeFileRead.TryReadAllText(project, out var rawContent))
                {
                    continue;
                }

                // A commented-out FrameworkReference or Use* property is not part of the build.
                var content = MsBuildImports.WithoutXmlComments(rawContent);

                var projectDirectory = Path.GetDirectoryName(project)!;
                var reference = Path.GetRelativePath(root, project);
                var sdks = ProjectSdks(content);
                if (sdks.Contains("Microsoft.NET.Sdk.Web"))
                {
                    // Sdk.Server.props: Microsoft.AspNetCore.App for .NETCoreApp >= 3.0.
                    Claim(frameworks, "Microsoft.AspNetCore.App", $"Sdk=Microsoft.NET.Sdk.Web in {reference}");
                }

                if (sdks.Contains("Microsoft.NET.Sdk.WindowsDesktop") || PropertyIsTrue(root, project, projectDirectory, content, "UseWindowsForms") || PropertyIsTrue(root, project, projectDirectory, content, "UseWPF"))
                {
                    var useForms = PropertyIsTrue(root, project, projectDirectory, content, "UseWindowsForms");
                    var useWpf = PropertyIsTrue(root, project, projectDirectory, content, "UseWPF");
                    // Microsoft.NET.Sdk.WindowsDesktop.props: both -> Microsoft.WindowsDesktop.App,
                    // else the one sub-framework that is enabled.
                    var name = useForms && useWpf ? "Microsoft.WindowsDesktop.App" : useForms ? "Microsoft.WindowsDesktop.App.WindowsForms" : "Microsoft.WindowsDesktop.App.WPF";
                    Claim(frameworks, name, $"{(useForms && useWpf ? "UseWindowsForms+UseWPF" : useForms ? "UseWindowsForms" : "UseWPF")} in {reference}");
                }

                // The project file and everything it imports: a FrameworkReference set in an
                // imported file is part of the build (issue #116's repro imports one from a
                // build/ props file).
                foreach (var (file, match, _) in MsBuildImports.Items(MsBuildImports.Expand(root, project), "FrameworkReference"))
                {
                    var include = MsBuildImports.Attributes(match).GetValueOrDefault("Include");
                    if (!string.IsNullOrWhiteSpace(include))
                    {
                        Claim(frameworks, include, $"FrameworkReference in {Path.GetRelativePath(root, file)}");
                    }
                }
            }

            foreach (var buildFile in SafeFileRead.EnumerateTreeFiles(root, "Directory.Build.props")
                         .Concat(SafeFileRead.EnumerateTreeFiles(root, "Directory.Build.targets"))
                         .Where(file => !MsBuildImports.IsUnderBuildDirectory(root, file)).Order(SafeFileRead.PathComparer))
            {
                // Each build file's own expansion: an import inside one brings its items too.
                foreach (var (file, match, _) in MsBuildImports.Items(MsBuildImports.Expand(root, buildFile), "FrameworkReference"))
                {
                    var include = MsBuildImports.Attributes(match).GetValueOrDefault("Include");
                    if (!string.IsNullOrWhiteSpace(include))
                    {
                        Claim(frameworks, include, $"FrameworkReference in {Path.GetRelativePath(root, file)}");
                    }
                }
            }

            if (projectFilter is null)
            {
                CollectFromAssetsFiles(root, frameworks);
                CollectFromRuntimeConfigs(root, frameworks);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException)
        {
            // Best effort: framework detection only widens references.
        }

        return frameworks.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => (pair.Key, pair.Value)).ToList();
    }

    /// <summary>
    ///     The assembly names the tree builds from source: every project's <c>&lt;AssemblyName&gt;</c>,
    ///     else its file name (MSBuild's default), for projects outside build output. A
    ///     framework pack must not supply one of these: the source is already in the
    ///     compilation, and a second copy in metadata makes every extension method of it
    ///     ambiguous - which Roslyn then resolves by evaluation timing, so the call graph
    ///     changed with the worker count (dotnet/runtime builds the Microsoft.Extensions.*
    ///     assemblies the ASP.NET Core pack also ships).
    /// </summary>
    public static IReadOnlySet<string> SourceAssemblyNames(string root) => SourceProjects(root).Names;

    /// <summary>
    ///     The directories of the tree's projects that build <paramref name="assemblyName" /> from
    ///     source (the same projects <see cref="SourceAssemblyNames" /> reads), in path order; empty
    ///     when the tree does not build it.
    /// </summary>
    public static IReadOnlyList<string> ProjectDirectoriesBuilding(string root, string assemblyName) =>
        SourceProjects(root).DirectoriesByName.TryGetValue(assemblyName, out var directories) ? directories : [];

    private static SourceProjectSet SourceProjects(string root)
    {
        string key;
        try
        {
            key = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return SourceProjectSet.Empty;
        }

        return SourceProjectsByRoot.GetOrAdd(key, ComputeSourceProjects);
    }

    /// <summary>
    ///     Whether <paramref name="assemblyPath" /> is a metadata copy of an assembly the tree at
    ///     <paramref name="root" /> builds from source (judged by file name, which is the
    ///     assembly name for build output and NuGet packages): such a reference must stay out of
    ///     the source compilation. The tree's own build output under <c>bin/</c> is the common
    ///     case - OrchardCore's src holds both <c>OrchardCore.AuditTrail.Abstractions.csproj</c>
    ///     and its built dll, and calls into it bound to one copy or the other from run to run.
    /// </summary>
    public static bool IsBuiltFromSource(string root, string assemblyPath) =>
        SourceAssemblyNames(root).Contains(Path.GetFileNameWithoutExtension(assemblyPath));

    /// <summary>
    ///     Every assembly name the tree's application code can carry: the names built from source
    ///     (<see cref="SourceAssemblyNames" />), plus the simple names of the libraries the build
    ///     outputs' <c>*.deps.json</c> files list as <c>project</c> type. A build output names its
    ///     sibling projects even when the project that builds them sits outside the scan root
    ///     (scanning <c>src/Web</c> of a solution leaves <c>src/ApplicationCore</c>'s assembly in
    ///     <c>src/Web/bin</c>), and that assembly is application code, not a package.
    /// </summary>
    public static IReadOnlySet<string> ApplicationAssemblyNames(string root)
    {
        string key;
        try
        {
            key = TargetFrameworkDetection.ProjectContextRoot(Path.GetFullPath(root));
        }
        catch (ArgumentException)
        {
            return SourceAssemblyNames(root);
        }

        return ApplicationAssemblyNamesByRoot.GetOrAdd(key, ComputeApplicationAssemblyNames);
    }

    private static IReadOnlySet<string> ComputeApplicationAssemblyNames(string root)
    {
        var names = new HashSet<string>(SourceAssemblyNames(root), StringComparer.OrdinalIgnoreCase);
        try
        {
            var sourceNames = SourceAssemblyNames(root);
            foreach (var depsFile in SafeFileRead.EnumerateTreeFiles(root, "*.deps.json"))
            {
                // A deps file the tree supplies by hand names whatever it likes as a project,
                // and a package named that way would lose its purl. Only a build's own deps
                // file counts: one in a bin or obj directory below the root, beside the
                // assembly it describes - never one an npm package ships (issue #153).
                if (PathSegments.IsUnderNodeModules(root, depsFile) || !IsBuildOutputDepsFile(root, depsFile))
                {
                    continue;
                }
                var depsDirectory = Path.GetDirectoryName(depsFile)!;
                if (!SafeFileRead.TryReadAllText(depsFile, out var content))
                {
                    continue;
                }
                try
                {
                    using var document = JsonDocument.Parse(content);
                    if (!document.RootElement.TryGetProperty("libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }
                    foreach (var library in libraries.EnumerateObject())
                    {
                        // "ApplicationCore/8.0.0" names the assembly; the type says it is a
                        // project reference, which is application code (issue #107's
                        // classification).
                        if (!library.Value.TryGetProperty("type", out var type) || !string.Equals(type.GetString(), "project", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }
                        var slash = library.Name.IndexOf('/', StringComparison.Ordinal);
                        var name = slash > 0 ? library.Name[..slash] : library.Name;
                        // The project is built from source here, or its assembly sits beside
                        // the deps file (a sibling project's copy in the build output).
                        if (name.Length > 0 && PathSegments.IsSafeSegment(name) && (sourceNames.Contains(name) || AssemblyBeside(depsDirectory, name)))
                        {
                            names.Add(name);
                        }
                    }
                }
                catch (JsonException)
                {
                    // A malformed deps file names nothing.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Best effort: an unreadable tree keeps the names built from source.
        }
        return names;
    }

    private static bool IsBuildOutputDepsFile(string root, string depsFile)
    {
        try
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(depsFile));
            if (directory is null)
            {
                return false;
            }
            var relative = Path.GetRelativePath(Path.GetFullPath(root), directory);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            {
                return false;
            }
            var inOutput = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
                .Any(segment => segment.Equals("bin", StringComparison.OrdinalIgnoreCase) || segment.Equals("obj", StringComparison.OrdinalIgnoreCase));
            if (!inOutput)
            {
                return false;
            }
            var fileName = Path.GetFileName(depsFile);
            var ownName = fileName[..^".deps.json".Length];
            return ownName.Length > 0 && AssemblyBeside(directory, ownName);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool AssemblyBeside(string directory, string name)
    {
        try
        {
            return File.Exists(Path.Combine(directory, name + ".dll")) || File.Exists(Path.Combine(directory, name + ".exe"));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Forgets every per-root answer; the MCP server calls it before each tool call.</summary>
    internal static void ResetCache()
    {
        SourceProjectsByRoot.Clear();
        ApplicationAssemblyNamesByRoot.Clear();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SourceProjectSet> SourceProjectsByRoot = new(SafeFileRead.PathComparer);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlySet<string>> ApplicationAssemblyNamesByRoot = new(SafeFileRead.PathComparer);

    /// <summary>The assembly names a tree builds from source, and the project directories building each.</summary>
    private sealed record SourceProjectSet(IReadOnlySet<string> Names, IReadOnlyDictionary<string, string[]> DirectoriesByName)
    {
        public static SourceProjectSet Empty { get; } = new(new HashSet<string>(StringComparer.OrdinalIgnoreCase), new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase));
    }

    private static SourceProjectSet ComputeSourceProjects(string root)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(root))
        {
            return SourceProjectSet.Empty;
        }

        try
        {
            foreach (var project in SafeFileRead.EnumerateTreeFiles(root, "*.csproj")
                         .Concat(SafeFileRead.EnumerateTreeFiles(root, "*.vbproj"))
                         .Concat(SafeFileRead.EnumerateTreeFiles(root, "*.fsproj"))
                         .Where(file => !MsBuildImports.IsUnderBuildDirectory(root, file)))
            {
                var name = Path.GetFileNameWithoutExtension(project);
                if (SafeFileRead.TryReadAllText(project, out var content)
                    && AssemblyNameRegex().Match(MsBuildImports.WithoutXmlComments(content)) is { Success: true } declared
                    && declared.Groups[1].Value.Trim() is { Length: > 0 } value
                    && !value.Contains("$(", StringComparison.Ordinal))
                {
                    name = value;
                }

                names.Add(name);
                if (Path.GetDirectoryName(Path.GetFullPath(project)) is { } projectDirectory)
                {
                    if (!directories.TryGetValue(name, out var list))
                    {
                        list = [];
                        directories.Add(name, list);
                    }

                    list.Add(projectDirectory);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // Best effort: an unreadable tree keeps every pack assembly.
        }

        return new SourceProjectSet(names, directories.ToDictionary(pair => pair.Key, pair => pair.Value.Distinct(SafeFileRead.PathComparer).Order(StringComparer.Ordinal).ToArray(), StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>project.assets.json records the frameworks restore resolved per target, including framework references NuGet downloaded.</summary>
    private static void CollectFromAssetsFiles(string root, Dictionary<string, string> frameworks)
    {
        // obj/ is excluded from discovery by design, so these files are enumerated explicitly.
        foreach (var assetsFile in SafeFileRead.EnumerateTreeFiles(root, "project.assets.json"))
        {
            if (PathSegments.IsUnderNodeModules(root, assetsFile) || !SafeFileRead.TryReadAllText(assetsFile, out var content))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(content);
                // Restore writes the resolved frameworks under `project`; a root-level
                // `frameworks` (older or hand-written files) is read as a fallback. Claim is
                // first-wins and idempotent, so a file carrying both keeps the first answers.
                JsonElement? frameworkTargets = null;
                if (document.RootElement.TryGetProperty("project", out var project)
                    && project.ValueKind == JsonValueKind.Object
                    && project.TryGetProperty("frameworks", out var projectFrameworks)
                    && projectFrameworks.ValueKind == JsonValueKind.Object)
                {
                    frameworkTargets = projectFrameworks;
                }
                else if (document.RootElement.TryGetProperty("frameworks", out var rootFrameworks) && rootFrameworks.ValueKind == JsonValueKind.Object)
                {
                    frameworkTargets = rootFrameworks;
                }

                if (frameworkTargets is null)
                {
                    continue;
                }

                foreach (var target in frameworkTargets.Value.EnumerateObject())
                {
                    if (!target.Value.TryGetProperty("frameworkReferences", out var references))
                    {
                        continue;
                    }

                    // Object form: { "Microsoft.AspNetCore.App": { "type": "platform" } }; array
                    // form also occurs in older formats.
                    if (references.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var reference in references.EnumerateObject())
                        {
                            Claim(frameworks, reference.Name, $"project.assets.json ({Path.GetRelativePath(root, assetsFile)})");
                        }
                    }
                    else if (references.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var reference in references.EnumerateArray())
                        {
                            if (reference.ValueKind == JsonValueKind.String)
                            {
                                Claim(frameworks, reference.GetString() ?? string.Empty, $"project.assets.json ({Path.GetRelativePath(root, assetsFile)})");
                            }
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A malformed assets file contributes nothing.
            }
        }
    }

    /// <summary>A built tree's runtimeconfig names the exact frameworks the app runs on.</summary>
    private static void CollectFromRuntimeConfigs(string root, Dictionary<string, string> frameworks)
    {
        foreach (var runtimeConfig in SafeFileRead.EnumerateTreeFiles(root, "*.runtimeconfig.json"))
        {
            if (PathSegments.IsUnderNodeModules(root, runtimeConfig) || !SafeFileRead.TryReadAllText(runtimeConfig, out var content))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(content);
                if (!document.RootElement.TryGetProperty("runtimeOptions", out var runtimeOptions) || runtimeOptions.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (runtimeOptions.TryGetProperty("frameworks", out var runtimeFrameworks) && runtimeFrameworks.ValueKind == JsonValueKind.Array)
                {
                    foreach (var framework in runtimeFrameworks.EnumerateArray())
                    {
                        if (framework.ValueKind == JsonValueKind.Object
                            && framework.TryGetProperty("name", out var name)
                            && name.ValueKind == JsonValueKind.String)
                        {
                            Claim(frameworks, name.GetString() ?? string.Empty, $"runtimeconfig ({Path.GetRelativePath(root, runtimeConfig)})");
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A malformed runtimeconfig contributes nothing.
            }
        }
    }

    private static void Claim(Dictionary<string, string> frameworks, string name, string evidence)
    {
        if (name.Length == 0)
        {
            return;
        }

        // Keep the first evidence (projects are visited in path order); Microsoft.NETCore.App
        // itself is not tracked - the base set is the framework references' job.
        if (!string.Equals(name, "Microsoft.NETCore.App", StringComparison.OrdinalIgnoreCase))
        {
            frameworks.TryAdd(name, evidence);
        }
    }

    private static HashSet<string> ProjectSdks(string project)
    {
        var sdks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match declaration in ProjectSdkAttributeRegex().Matches(project))
        {
            foreach (var sdk in declaration.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                sdks.Add(sdk);
            }
        }

        return sdks;
    }

    /// <summary>
    ///     Whether the property's effective value is true across the MSBuild evaluation order
    ///     (the nearest Directory.Build.props, the project file and everything it imports, the
    ///     nearest Directory.Build.targets), last definition winning.
    /// </summary>
    private static bool PropertyIsTrue(string root, string project, string projectDirectory, string content, string propertyName) =>
        MsBuildImports.PropertyValue(root, projectDirectory, project, content, propertyName)?.Equals("true", StringComparison.OrdinalIgnoreCase) == true;

    [GeneratedRegex(@"<Project\b[^>]*?\bSdk\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex ProjectSdkAttributeRegex();

    [GeneratedRegex(@"<AssemblyName\b[^>]*>([^<]*)</AssemblyName\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex AssemblyNameRegex();
}
