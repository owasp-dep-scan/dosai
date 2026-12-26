using System.Collections.Immutable;
using System.Globalization;
using Depscan.Infrastructure;
using Depscan.References;
using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Depscan.Projects;

/// <summary>
///     The compilations of the projects whose references carry an extern alias (issue #157,
///     <see cref="SourceFamilies.AliasPlan" />), built after the family compilations by the
///     methods, data-flow and crypto pipelines alike.
/// </summary>
/// <remarks>
///     <para>
///         A plan's compilation holds its own trees (the same instances as in its family's
///         compilation, and the implicit-usings tree, plus the files its own
///         <c>&lt;Compile Include&gt;</c> items link) and references the project's assemblies
///         with the aliases its build gives them. The rest of the family, every other project's
///         trees, is one compilation reference: the family's compilation without the plan's trees
///         and without the trees of the binding compilations the plan references, so no type is
///         declared twice. The family's compilation keeps every tree, so calls from other projects
///         into the plan's project bind as before; the trees are analyzed only in the project's
///         own compilation (the home map).
///     </para>
///     <para>
///         A project needs a binding compilation, an assembly of its own named as the project
///         builds, when a plan references it through <c>&lt;ProjectReference Aliases&gt;</c>, or
///         when it is itself an alias plan that another project of the family references and its
///         trees declare an extern alias (those aliases bind only in a compilation that carries
///         the project's references). Each such project gets one binding per family, built on
///         first use and shared by every plan: its own trees, its own references (the plan's,
///         when it has one), the bindings of the projects it reaches through its project
///         references (under the aliases it gives them, else <c>global</c>), and the rest of the
///         family without those trees as a compilation reference that takes the same bindings
///         with the <c>global</c> alias. A binding is compiled for binding only and never
///         analyzed. A plan references the bindings of its aliased project references, of every
///         sibling plan the family references, and of the projects those reach; its rest takes
///         them with <c>global</c> as the build's transitive references do, except an aliased
///         reference no other project of the family uses.
///     </para>
///     <para>
///         Plan and binding compilations carry their project's assembly name, so an
///         <c>[assembly: InternalsVisibleTo]</c> naming the project keeps granting it access to
///         the internals of the projects it references. Every output field renders them under
///         their family's shared name (<see cref="SourceAssemblyDisplays" />), as every
///         compilation of the tree does. A strong-named friend declaration carries the public key
///         the friend must have, so the compilation takes that key
///         (<see cref="CompilationOptions.WithCryptoPublicKey" />); a key that cannot be read is
///         named in a diagnostic.
///     </para>
/// </remarks>
internal static class AliasCompilations
{
    /// <summary>The longest public key, in bytes, read from a friend declaration (an RSA-16384 blob is under 2,100).</summary>
    private const int MaxPublicKeyBytes = 4096;

    /// <summary>
    ///     Adds one compilation per alias plan to <paramref name="compilations" /> and makes it
    ///     the home of the plan's files in <paramref name="homeByPath" />.
    /// </summary>
    /// <param name="partition">The tree's partition.</param>
    /// <param name="root">The scan root, which bounds the MSBuild lookups of the projects' linked files and references.</param>
    /// <param name="compilations">The family compilations, in order; the plans' compilations are appended.</param>
    /// <param name="homeByPath">Each analyzed file's compilation; a plan's files move to the plan's compilation.</param>
    /// <param name="implicitUsingsPath">The path of the implicit-usings tree, or null when there is none.</param>
    /// <param name="ownReferences">The plan's metadata references, aliased by assembly name; called once per plan.</param>
    /// <param name="diagnostic">Receives a note for an alias, link or friend key that could not be applied.</param>
    internal static void Add(
        SourceFamilies.PartitionPlan partition,
        string? root,
        List<CSharpCompilation> compilations,
        Dictionary<string, CSharpCompilation> homeByPath,
        string? implicitUsingsPath,
        Func<SourceFamilies.AliasPlan, IReadOnlyList<MetadataReference>> ownReferences,
        Action<string> diagnostic)
    {
        if (partition.AliasPlans.Count == 0)
        {
            return;
        }

        var builder = new Builder(partition, root, implicitUsingsPath, ownReferences, diagnostic);
        foreach (var plan in partition.AliasPlans)
        {
            if (plan.CSharpFiles.FirstOrDefault(homeByPath.ContainsKey) is not { } first)
            {
                continue;
            }

            var (compilation, own) = builder.BuildPlan(plan, homeByPath[first]);
            compilations.Add(compilation);
            var ownPaths = new HashSet<string>(own.Select(tree => tree.FilePath), StringComparer.Ordinal);
            foreach (var file in plan.CSharpFiles)
            {
                if (ownPaths.Contains(file) && homeByPath.ContainsKey(file))
                {
                    homeByPath[file] = compilation;
                }
            }
        }
    }

    /// <summary>One family compilation's trees and the binding compilations built against it.</summary>
    private sealed class Family(CSharpCompilation shared, SyntaxTree? implicitTree)
    {
        public CSharpCompilation Shared { get; } = shared;
        public SyntaxTree? ImplicitTree { get; } = implicitTree;
        public Dictionary<string, SyntaxTree> TreesByPath { get; } = TreesOf(shared);
        public Dictionary<string, List<SyntaxTree>> ProjectTrees { get; } = new(SafeFileRead.PathComparer);

        /// <summary>Each analyzed path of the family under the platform's path comparer, to its spelling in <see cref="TreesByPath" />.</summary>
        public Dictionary<string, string> PathsByComparer => _pathsByComparer ??= PathsOf(TreesByPath.Keys);

        private Dictionary<string, string>? _pathsByComparer;

        private static Dictionary<string, string> PathsOf(IEnumerable<string> paths)
        {
            var byComparer = new Dictionary<string, string>(SafeFileRead.PathComparer);
            foreach (var path in paths)
            {
                byComparer.TryAdd(path, path);
            }

            return byComparer;
        }
        public Dictionary<string, CSharpCompilation?> Bindings { get; } = new(SafeFileRead.PathComparer);

        private static Dictionary<string, SyntaxTree> TreesOf(CSharpCompilation compilation)
        {
            var trees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
            foreach (var tree in compilation.SyntaxTrees)
            {
                trees.TryAdd(tree.FilePath, tree);
            }

            return trees;
        }
    }

    /// <summary>A binding a compilation references, with the aliases it gives it and whether its rest takes it too.</summary>
    private readonly record struct UsedBinding(string ProjectDirectory, CSharpCompilation Binding, ImmutableArray<string> Aliases, bool InRest);

    /// <summary>
    ///     Builds the plan compilations of one partition in three stages: the trees a project
    ///     compiles (<see cref="OwnTrees" />), the binding compilations of the projects a plan
    ///     uses (<see cref="Binding" />, one per project and family), and the friend key a
    ///     strong-named <c>InternalsVisibleTo</c> asks for (<see cref="WithFriendKey" />).
    /// </summary>
    private sealed class Builder(
        SourceFamilies.PartitionPlan partition,
        string? root,
        string? implicitUsingsPath,
        Func<SourceFamilies.AliasPlan, IReadOnlyList<MetadataReference>> ownReferences,
        Action<string> diagnostic)
    {
        private readonly Dictionary<CSharpCompilation, Family> _families = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<SourceFamilies.AliasPlan, IReadOnlyList<MetadataReference>> _ownReferences = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<string, SourceFamilies.AliasPlan> _planByDirectory = partition.AliasPlans
            .GroupBy(plan => plan.Project.ProjectDirectory, SafeFileRead.PathComparer)
            .ToDictionary(group => group.Key, group => group.First(), SafeFileRead.PathComparer);
        private readonly Dictionary<string, string> _projectFileByDirectory = ProjectFiles(partition);
        private readonly IReadOnlyDictionary<string, ImmutableHashSet<string>> _referenceTargets = ExternAliases.ProjectReferenceTargets(root);
        private readonly HashSet<string> _reported = new(StringComparer.Ordinal);

        /// <summary>The compilation of <paramref name="plan" /> in the family of <paramref name="shared" />, and its own trees.</summary>
        public (CSharpCompilation Compilation, List<SyntaxTree> Own) BuildPlan(SourceFamilies.AliasPlan plan, CSharpCompilation shared)
        {
            var family = FamilyOf(shared);
            var own = OwnTrees(family, plan.Project.ProjectDirectory);
            var used = PlanBindings(family, plan);
            var references = new List<MetadataReference>(OwnReferences(plan));
            if (Rest(family, own, used) is { } rest)
            {
                references.Add(rest);
            }

            references.AddRange(used.Select(binding => binding.Binding.ToMetadataReference(binding.Aliases)));
            var compilation = CSharpCompilation.Create(plan.Project.AssemblyName, WithImplicit(family, own), references, shared.Options);
            compilation = WithFriendKey(compilation, references, plan.Project.ProjectFile);
            SourceAssemblyDisplays.RenameToShared(compilation, shared, own);
            return (compilation, own);
        }

        /// <summary>
        ///     The bindings a plan references: its aliased project references (with
        ///     <c>global</c> added when another project of the family uses the same project), the
        ///     family's other alias plans that a project of the family references and whose trees
        ///     declare extern aliases (their aliases bind only in their own compilation, so the
        ///     projects in the rest bind against the binding, as they bind against the built
        ///     assembly), and the projects those reach.
        /// </summary>
        private List<UsedBinding> PlanBindings(Family family, SourceFamilies.AliasPlan plan)
        {
            var used = new List<UsedBinding>();
            foreach (var reference in plan.Project.ProjectReferences)
            {
                if (Binding(family, reference.ProjectDirectory, []) is not { } binding)
                {
                    Report(string.Create(CultureInfo.InvariantCulture,
                        $"The extern alias(es) {string.Join(", ", reference.Aliases)} that {Path.GetFileName(plan.Project.ProjectFile)} gives its reference to {Path.GetFileName(reference.ProjectFile)} were not applied: no C# file of that project compiles beside it, so calls through those aliases stay unresolved."));
                    continue;
                }

                var familyShared = plan.FamilySharedReferences.Contains(reference.ProjectDirectory);
                var aliases = familyShared && !reference.Aliases.Contains(ExternAliases.GlobalAlias, StringComparer.Ordinal)
                    ? reference.Aliases.Add(ExternAliases.GlobalAlias)
                    : reference.Aliases;
                Use(used, new UsedBinding(reference.ProjectDirectory, binding, aliases, familyShared));
            }

            foreach (var other in partition.AliasPlans)
            {
                var directory = other.Project.ProjectDirectory;
                if (!ReferenceEquals(other, plan)
                    && partition.AliasDirectoriesReferencedByFamily.Contains(directory)
                    && Binding(family, directory, []) is { } binding)
                {
                    Use(used, new UsedBinding(directory, binding, ImmutableArray.Create(ExternAliases.GlobalAlias), InRest: true));
                }
            }

            foreach (var reached in Reached(family, used.Select(binding => binding.ProjectDirectory).ToList(), plan.Project.ProjectDirectory))
            {
                Use(used, reached);
            }

            return used;
        }

        private Family FamilyOf(CSharpCompilation shared)
        {
            if (!_families.TryGetValue(shared, out var family))
            {
                var implicitTree = implicitUsingsPath is null ? null : shared.SyntaxTrees.FirstOrDefault(tree => string.Equals(tree.FilePath, implicitUsingsPath, StringComparison.Ordinal));
                family = new Family(shared, implicitTree);
                _families[shared] = family;
            }

            return family;
        }

        private IReadOnlyList<MetadataReference> OwnReferences(SourceFamilies.AliasPlan plan)
        {
            if (!_ownReferences.TryGetValue(plan, out var references))
            {
                references = ownReferences(plan);
                _ownReferences[plan] = references;
            }

            return references;
        }

        /// <summary>
        ///     The binding compilation of the project in <paramref name="directory" />, built once
        ///     per family, or null when the project needs none (it is no aliased reference target
        ///     and no alias plan the family references whose trees declare an extern alias) or
        ///     none of its C# files compiles in the family.
        ///     <paramref name="building" /> holds the bindings under construction, so a cycle of
        ///     project references (tree content, not a build that succeeded) ends instead of
        ///     recursing.
        /// </summary>
        private CSharpCompilation? Binding(Family family, string directory, ImmutableHashSet<string> building)
        {
            if (family.Bindings.TryGetValue(directory, out var memo))
            {
                return memo;
            }

            if (building.Contains(directory))
            {
                return null;
            }

            var plan = _planByDirectory.GetValueOrDefault(directory);
            var needed = IsReferencedAliasTarget(directory) || plan is not null && partition.AliasDirectoriesReferencedByFamily.Contains(directory);
            var trees = needed ? OwnTrees(family, directory) : [];
            if (trees.Count == 0 || !IsReferencedAliasTarget(directory) && !trees.Any(DeclaresExternAlias))
            {
                family.Bindings[directory] = null;
                return null;
            }

            building = building.Count == 0 ? ImmutableHashSet.Create(SafeFileRead.PathComparer, directory) : building.Add(directory);
            var used = Reached(family, [directory], directory, building);
            var references = new List<MetadataReference>(plan is null ? family.Shared.References : OwnReferences(plan));
            if (Rest(family, trees, used) is { } rest)
            {
                references.Add(rest);
            }

            references.AddRange(used.Select(binding => binding.Binding.ToMetadataReference(binding.Aliases)));
            var name = plan?.Project.AssemblyName ?? AssemblyNameOf(directory);
            var binding = CSharpCompilation.Create(name, WithImplicit(family, trees), references, family.Shared.Options);
            binding = WithFriendKey(binding, references, _projectFileByDirectory.GetValueOrDefault(directory) ?? directory);
            SourceAssemblyDisplays.RenameToShared(binding, family.Shared, trees);
            family.Bindings[directory] = binding;
            return binding;
        }

        /// <summary>Whether a plan of the partition names <paramref name="directory" /> in a <c>&lt;ProjectReference Aliases&gt;</c>.</summary>
        private bool IsReferencedAliasTarget(string directory) =>
            partition.AliasPlans.Any(plan => plan.Project.ProjectReferences.Any(reference => SafeFileRead.PathComparer.Equals(reference.ProjectDirectory, directory)));

        /// <summary>
        ///     The bindings of the projects that the projects in <paramref name="from" /> reach
        ///     through their project references, in walk order, without <paramref name="self" />.
        ///     A project reached directly from <paramref name="self" /> under aliases keeps those
        ///     aliases; every other one is <c>global</c>, the way a transitive reference is.
        /// </summary>
        private List<UsedBinding> Reached(Family family, List<string> from, string self, ImmutableHashSet<string>? building = null)
        {
            var reached = new List<UsedBinding>();
            var selfAliases = _planByDirectory.GetValueOrDefault(self)?.Project.ProjectReferences;
            var visited = new HashSet<string>(SafeFileRead.PathComparer) { self };
            var queue = new Queue<string>(from);
            while (queue.Count > 0)
            {
                var directory = queue.Dequeue();
                if (!_projectFileByDirectory.TryGetValue(directory, out var projectFile)
                    || !_referenceTargets.TryGetValue(projectFile, out var targets))
                {
                    continue;
                }

                foreach (var target in targets.Order(StringComparer.Ordinal))
                {
                    var targetDirectory = Path.GetDirectoryName(target)!;
                    if (!visited.Add(targetDirectory))
                    {
                        continue;
                    }

                    queue.Enqueue(targetDirectory);
                    _projectFileByDirectory.TryAdd(targetDirectory, target);
                    if (Binding(family, targetDirectory, building ?? ImmutableHashSet.Create(SafeFileRead.PathComparer, self)) is not { } binding)
                    {
                        continue;
                    }

                    var aliases = SafeFileRead.PathComparer.Equals(directory, self)
                                  && selfAliases?.FirstOrDefault(reference => SafeFileRead.PathComparer.Equals(reference.ProjectDirectory, targetDirectory)) is { } aliased
                        ? aliased.Aliases
                        : ImmutableArray.Create(ExternAliases.GlobalAlias);
                    reached.Add(new UsedBinding(targetDirectory, binding, aliases, InRest: true));
                }
            }

            return reached;
        }

        /// <summary>
        ///     The family without <paramref name="own" /> and the trees of <paramref name="used" />,
        ///     as a compilation reference that takes the bindings its projects use with the
        ///     <c>global</c> alias, or null when only the implicit-usings tree would be left.
        /// </summary>
        private static MetadataReference? Rest(Family family, List<SyntaxTree> own, List<UsedBinding> used)
        {
            var removed = new HashSet<SyntaxTree>(own, ReferenceEqualityComparer.Instance);
            foreach (var binding in used)
            {
                foreach (var tree in binding.Binding.SyntaxTrees)
                {
                    if (!ReferenceEquals(tree, family.ImplicitTree))
                    {
                        removed.Add(tree);
                    }
                }
            }

            var rest = family.Shared.RemoveSyntaxTrees(removed);
            if (!rest.SyntaxTrees.Any(tree => !ReferenceEquals(tree, family.ImplicitTree)))
            {
                return null;
            }

            var global = used.Where(binding => binding.InRest).Select(binding => binding.Binding.ToMetadataReference(ImmutableArray.Create(ExternAliases.GlobalAlias))).ToList();
            return (global.Count == 0 ? rest : rest.WithReferences([.. rest.References, .. global])).ToMetadataReference();
        }

        private static List<SyntaxTree> WithImplicit(Family family, List<SyntaxTree> trees) =>
            family.ImplicitTree is null ? trees : [family.ImplicitTree, .. trees];

        private static void Use(List<UsedBinding> used, UsedBinding binding)
        {
            if (!used.Exists(existing => SafeFileRead.PathComparer.Equals(existing.ProjectDirectory, binding.ProjectDirectory)))
            {
                used.Add(binding);
            }
        }

        /// <summary>
        ///     The trees the project in <paramref name="directory" /> compiles in the family: its
        ///     own C# files (a plan's, else those an aliased reference names) and the files its
        ///     <c>&lt;Compile Include&gt;</c> items link, each once, in that order, without the
        ///     files its <c>&lt;Compile Remove&gt;</c> items take out.
        /// </summary>
        private List<SyntaxTree> OwnTrees(Family family, string directory)
        {
            if (family.ProjectTrees.TryGetValue(directory, out var memo))
            {
                return memo;
            }

            var plan = _planByDirectory.GetValueOrDefault(directory);
            var files = plan?.CSharpFiles ?? partition.AliasReferencedFiles.GetValueOrDefault(directory) ?? [];
            var (linked, removed) = CompileItems(family, directory, files);
            var seen = new HashSet<SyntaxTree>(ReferenceEqualityComparer.Instance);
            var trees = new List<SyntaxTree>();
            foreach (var file in files.Concat(linked))
            {
                if (family.TreesByPath.GetValueOrDefault(file) is { } tree
                    && !ReferenceEquals(tree, family.ImplicitTree)
                    && !removed.Exists(pattern => MatchesLink(pattern, file))
                    && seen.Add(tree))
                {
                    trees.Add(tree);
                }
            }

            family.ProjectTrees[directory] = trees;
            return trees;
        }

        /// <summary>
        ///     What the project's <c>&lt;Compile&gt;</c> items add to and take from its own files:
        ///     the analyzed files of the family outside the project's own that an <c>Include</c>
        ///     links (files outside every project, or in another project's directory, which the
        ///     project's build compiles as well), less the item's <c>Exclude</c>, and the full
        ///     <c>Remove</c> patterns. Item paths are relative to the project's directory, as
        ///     MSBuild evaluates them, and a <c>Remove</c> applies to every file whatever its
        ///     position among the items. An item that names its files through an MSBuild property
        ///     is not evaluated; a diagnostic names its project once.
        /// </summary>
        private (List<string> Linked, List<string> Removed) CompileItems(Family family, string directory, List<string> ownFiles)
        {
            List<string> linked = [];
            List<string> removed = [];
            if (root is null
                || _projectFileByDirectory.GetValueOrDefault(directory) is not { } projectFile
                || !SafeFileRead.TryReadAllText(projectFile, out var content))
            {
                return (linked, removed);
            }

            var segments = MsBuildImports.ExpandProject(root, directory, projectFile, content);
            if (!segments.Any(segment => segment.Content.Contains("Compile", StringComparison.OrdinalIgnoreCase)))
            {
                return (linked, removed);
            }

            var own = new HashSet<string>(ownFiles, SafeFileRead.PathComparer);
            var seen = new HashSet<string>(SafeFileRead.PathComparer);
            foreach (var (_, match, _) in MsBuildImports.Items(segments, "Compile"))
            {
                var attributes = MsBuildImports.Attributes(match);
                var include = attributes.GetValueOrDefault("Include");
                var remove = attributes.GetValueOrDefault("Remove");
                var exclude = attributes.GetValueOrDefault("Exclude");
                if (new[] { include, remove, exclude }.Any(value => value is not null && value.Contains("$(", StringComparison.Ordinal)))
                {
                    Report(string.Create(CultureInfo.InvariantCulture,
                        $"A <Compile> item of {Path.GetFileName(projectFile)} names its files through an MSBuild property, which Dosai does not evaluate, so the files it would add to or take from the project's own compilation are left as the project's directory has them."));
                    continue;
                }

                removed.AddRange(FullPatterns(directory, remove));
                var includes = FullPatterns(directory, include);
                if (includes.Count == 0)
                {
                    continue;
                }

                var excludes = FullPatterns(directory, exclude);
                foreach (var candidate in Candidates(family, includes))
                {
                    if (!own.Contains(candidate) && !seen.Contains(candidate) && !excludes.Exists(pattern => MatchesLink(pattern, candidate)))
                    {
                        seen.Add(candidate);
                        linked.Add(candidate);
                    }
                }
            }

            return (linked, removed);
        }

        /// <summary>
        ///     The family's analyzed files that <paramref name="patterns" /> name, in tree order: a
        ///     literal path is looked up, and a wildcard pattern is matched against the files
        ///     under its literal leading directories only.
        /// </summary>
        private static IEnumerable<string> Candidates(Family family, List<string> patterns)
        {
            foreach (var pattern in patterns)
            {
                var wildcard = pattern.AsSpan().IndexOfAny('*', '?');
                if (wildcard < 0)
                {
                    if (family.PathsByComparer.TryGetValue(pattern, out var path))
                    {
                        yield return path;
                    }

                    continue;
                }

                var prefix = pattern[..(pattern.AsSpan(0, wildcard).LastIndexOfAny('/', '\\') + 1)];
                foreach (var path in family.TreesByPath.Keys)
                {
                    if (path.StartsWith(prefix, SafeFileRead.PathComparison) && MatchesLink(pattern, path))
                    {
                        yield return path;
                    }
                }
            }
        }

        /// <summary>
        ///     The compilation with the public key a strong-named <c>InternalsVisibleTo</c> of
        ///     its source or tree references gives its assembly name, so Roslyn grants the friend
        ///     access the way the signed build does. Framework and package references are not
        ///     read: they grant nothing to a project of the tree.
        /// </summary>
        private CSharpCompilation WithFriendKey(CSharpCompilation compilation, IReadOnlyList<MetadataReference> references, string projectFile)
        {
            var friendName = compilation.AssemblyName;
            foreach (var reference in references)
            {
                if (reference is not CompilationReference && !CompilationReferenceSet.IsBuildOutput(reference)
                    || compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly)
                {
                    continue;
                }

                foreach (var attribute in assembly.GetAttributes())
                {
                    if (attribute.AttributeClass?.ToDisplayString() != "System.Runtime.CompilerServices.InternalsVisibleToAttribute"
                        || attribute.ConstructorArguments.IsEmpty
                        || attribute.ConstructorArguments[0].Value is not string declaration
                        || FriendKey(declaration, friendName) is not { } key)
                    {
                        continue;
                    }

                    if (key.IsDefaultOrEmpty)
                    {
                        Report(string.Create(CultureInfo.InvariantCulture,
                            $"An InternalsVisibleTo declaration for '{friendName}' in a project that {Path.GetFileName(projectFile)} references names a public key that could not be read, so the internals that declaration guards stay inaccessible from the project's compilation."));
                        continue;
                    }

                    return compilation.WithOptions(compilation.Options.WithCryptoPublicKey(key));
                }
            }

            return compilation;
        }

        private void Report(string message)
        {
            if (_reported.Add(message))
            {
                diagnostic(message);
            }
        }

        private string AssemblyNameOf(string directory) =>
            partition.AliasPlans.SelectMany(plan => plan.Project.ProjectReferences)
                .FirstOrDefault(reference => SafeFileRead.PathComparer.Equals(reference.ProjectDirectory, directory))?.AssemblyName
            ?? Path.GetFileNameWithoutExtension(_projectFileByDirectory.GetValueOrDefault(directory) ?? directory);

        private static Dictionary<string, string> ProjectFiles(SourceFamilies.PartitionPlan partition)
        {
            var files = new Dictionary<string, string>(SafeFileRead.PathComparer);
            foreach (var plan in partition.AliasPlans)
            {
                files.TryAdd(plan.Project.ProjectDirectory, plan.Project.ProjectFile);
                foreach (var reference in plan.Project.ProjectReferences)
                {
                    files.TryAdd(reference.ProjectDirectory, reference.ProjectFile);
                }
            }

            return files;
        }
    }

    /// <summary>
    ///     The public key a friend declaration (<c>"Name, PublicKey=hex"</c>) gives
    ///     <paramref name="friendName" />: null when the declaration names another assembly or no
    ///     key, an empty array when its key is not an even run of hexadecimal digits within
    ///     <see cref="MaxPublicKeyBytes" />.
    /// </summary>
    internal static ImmutableArray<byte>? FriendKey(string declaration, string? friendName)
    {
        var parts = declaration.Split(',', StringSplitOptions.TrimEntries);
        if (friendName is null || !string.Equals(parts[0], friendName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        const string Prefix = "PublicKey=";
        foreach (var part in parts.Skip(1))
        {
            if (!part.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var hex = part[Prefix.Length..].Trim();
            if (hex.Length == 0 || hex.Length % 2 != 0 || hex.Length > MaxPublicKeyBytes * 2 || !hex.All(char.IsAsciiHexDigit))
            {
                return ImmutableArray<byte>.Empty;
            }

            return ImmutableArray.Create(Convert.FromHexString(hex));
        }

        return null;
    }

    /// <summary>
    ///     The absolute forms of a <c>&lt;Compile&gt;</c> attribute's semicolon-separated paths,
    ///     relative to the project directory; a path that cannot be formed is left out.
    /// </summary>
    private static List<string> FullPatterns(string projectDirectory, string? value)
    {
        List<string> patterns = [];
        if (string.IsNullOrWhiteSpace(value))
        {
            return patterns;
        }

        foreach (var pattern in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                patterns.Add(Path.GetFullPath(Path.Combine(projectDirectory, pattern.Replace('\\', '/'))));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
            }
        }

        return patterns;
    }

    /// <summary>
    ///     Whether an analyzed file is compiled by a
    ///     <c>&lt;Compile Include&gt;</c> pattern: a literal path, or one where <c>**</c>
    ///     matches any number of whole directories and <c>*</c> with <c>?</c> match within one
    ///     segment. Segments compare as the platform's file system does
    ///     (<see cref="SafeFileRead.PathComparison" />).
    /// </summary>
    /// <remarks>
    ///     Consecutive <c>**</c> segments are one, and the match runs over (pattern segment,
    ///     path segment) states, keeping which path prefixes the pattern so far can match, so the
    ///     work is the product of the two segment counts whatever the pattern repeats.
    /// </remarks>
    internal static bool MatchesLink(string pattern, string candidate)
    {
        var patternSegments = CollapseGlobstars(pattern.Replace('\\', '/').Split('/'));
        var candidateSegments = candidate.Replace('\\', '/').Split('/');
        var reachable = new bool[candidateSegments.Length + 1];
        var next = new bool[candidateSegments.Length + 1];
        reachable[0] = true;
        foreach (var segment in patternSegments)
        {
            var any = false;
            if (segment == "**")
            {
                var running = false;
                for (var j = 0; j <= candidateSegments.Length; j++)
                {
                    running |= reachable[j];
                    next[j] = running;
                    any |= running;
                }
            }
            else
            {
                next[0] = false;
                for (var j = 1; j <= candidateSegments.Length; j++)
                {
                    next[j] = reachable[j - 1] && MatchesSegment(segment, candidateSegments[j - 1]);
                    any |= next[j];
                }
            }

            if (!any)
            {
                return false;
            }

            (reachable, next) = (next, reachable);
        }

        return reachable[candidateSegments.Length];
    }

    private static List<string> CollapseGlobstars(string[] segments)
    {
        var collapsed = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment == "**" && collapsed.Count > 0 && collapsed[^1] == "**")
            {
                continue;
            }

            collapsed.Add(segment);
        }

        return collapsed;
    }

    private static bool MatchesSegment(string pattern, string value)
    {
        if (!pattern.Contains('*', StringComparison.Ordinal) && !pattern.Contains('?', StringComparison.Ordinal))
        {
            return string.Equals(pattern, value, SafeFileRead.PathComparison);
        }

        var ignoreCase = SafeFileRead.PathComparison == StringComparison.OrdinalIgnoreCase;
        var p = 0;
        var n = 0;
        var star = -1;
        var mark = 0;
        while (n < value.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || SameChar(pattern[p], value[n], ignoreCase)))
            {
                p++;
                n++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                star = p++;
                mark = n;
            }
            else if (star >= 0)
            {
                p = star + 1;
                n = ++mark;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
        {
            p++;
        }

        return p == pattern.Length;

        static bool SameChar(char left, char right, bool ignoreCase) =>
            left == right || (ignoreCase && char.ToUpperInvariant(left) == char.ToUpperInvariant(right));
    }



    /// <summary>Whether the tree declares any <c>extern alias</c> directive, at the file or namespace level.</summary>
    private static bool DeclaresExternAlias(SyntaxTree tree)
    {
        if (tree.GetRoot() is not CompilationUnitSyntax unit)
        {
            return false;
        }

        if (unit.Externs.Count > 0)
        {
            return true;
        }

        foreach (var namespaceDeclaration in unit.Members.OfType<BaseNamespaceDeclarationSyntax>())
        {
            if (namespaceDeclaration.Externs.Count > 0 || namespaceDeclaration.DescendantNodes().OfType<ExternAliasDirectiveSyntax>().Any())
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     The references of a set with the aliases <paramref name="aliasesByName" /> gives each
    ///     assembly simple name applied; a name the map does not list keeps the global alias.
    /// </summary>
    internal static List<MetadataReference> WithAliases(IEnumerable<(string Name, PortableExecutableReference Reference)> references, IReadOnlyDictionary<string, ImmutableArray<string>> aliasesByName)
    {
        var result = new List<MetadataReference>();
        foreach (var (name, reference) in references)
        {
            result.Add(aliasesByName.TryGetValue(name, out var aliases) && aliases.Length > 0 ? reference.WithAliases(aliases) : reference);
        }

        return result;
    }
}
