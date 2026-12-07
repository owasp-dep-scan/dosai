using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Depscan;

/// <summary>
///     The compilations of the projects whose references carry an extern alias (issue #157,
///     <see cref="SourceFamilies.AliasPlan" />), built after the family compilations by the
///     methods, data-flow and crypto pipelines alike.
/// </summary>
/// <remarks>
///     <para>
///         A plan's compilation holds its own trees (the same instances as in its family's
///         compilation, and the implicit-usings tree, plus the files outside every project its
///         own <c>&lt;Compile Include&gt;</c> items link) and references the project's
///         assemblies with the aliases its build gives them. The rest of the family, every
///         other project's trees, is one compilation reference: the family's compilation with
///         the plan's trees removed, so no type is declared twice. The family's compilation
///         keeps the project's trees, so calls from other projects into it bind as before; the
///         trees are analyzed only in the project's own compilation (the home map).
///     </para>
///     <para>
///         A <c>&lt;ProjectReference Aliases&gt;</c> needs the referenced project as an assembly of
///         its own to put the alias on. Its trees become one more compilation, named as the
///         project builds, which binds against its own references (the aliased project may
///         itself carry an alias plan), the rest of the family, and its linked files; it is
///         referenced under the aliases, and its trees leave the compilation reference of the
///         rest. It is compiled for binding only and never analyzed. A third project of the
///         family that references the aliased project without an alias binds against it the way
///         the build's transitive reference does: the rest compilation takes the binding with
///         the global alias, and the plan's own reference unions <c>global</c> into the
///         aliases.
///     </para>
///     <para>
///         The plan compilation carries the project's assembly name, so an
///         <c>[assembly: InternalsVisibleTo]</c> naming the project keeps granting it access to
///         the internals of the projects it references. Every output field renders the
///         compilation under its family's shared name (<see cref="SourceAssemblyDisplays" />),
///         as every compilation of the tree does. A strong-named friend needs the project's
///         public key, read from its build output; when no build supplies one, a diagnostic
///         names the declaration instead of failing the access silently.
///     </para>
/// </remarks>
internal static class AliasCompilations
{
    /// <summary>
    ///     Adds one compilation per alias plan to <paramref name="compilations" /> and makes it
    ///     the home of the plan's files in <paramref name="homeByPath" />.
    /// </summary>
    /// <param name="partition">The tree's partition.</param>
    /// <param name="root">The scan root, which bounds the MSBuild import lookups of the plan's linked files.</param>
    /// <param name="compilations">The family compilations, in order; the plans' compilations are appended.</param>
    /// <param name="homeByPath">Each analyzed file's compilation; a plan's files move to the plan's compilation.</param>
    /// <param name="implicitUsingsPath">The path of the implicit-usings tree, or null when there is none.</param>
    /// <param name="ownReferences">The plan's metadata references, aliased by assembly name.</param>
    /// <param name="diagnostic">Receives a note for an aliased project reference that could not be applied.</param>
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

        var treesOf = new Dictionary<CSharpCompilation, Dictionary<string, SyntaxTree>>(ReferenceEqualityComparer.Instance);
        foreach (var plan in partition.AliasPlans)
        {
            var first = plan.CSharpFiles.FirstOrDefault(homeByPath.ContainsKey);
            if (first is null)
            {
                continue;
            }

            var shared = homeByPath[first];
            if (!treesOf.TryGetValue(shared, out var sharedTrees))
            {
                sharedTrees = new Dictionary<string, SyntaxTree>(StringComparer.Ordinal);
                foreach (var tree in shared.SyntaxTrees)
                {
                    sharedTrees.TryAdd(tree.FilePath, tree);
                }

                treesOf[shared] = sharedTrees;
            }

            var implicitTree = implicitUsingsPath is null ? null : sharedTrees.GetValueOrDefault(implicitUsingsPath);
            var removed = new HashSet<SyntaxTree>(ReferenceEqualityComparer.Instance);
            var own = TreesOf(plan.CSharpFiles, sharedTrees, removed);
            own.AddRange(LinkedTrees(partition, root, plan.Project, sharedTrees, removed));
            var aliasedProjects = new List<(ExternAliases.ProjectReferenceAlias Reference, List<SyntaxTree> Trees)>();
            foreach (var reference in plan.Project.ProjectReferences)
            {
                var trees = partition.AliasReferencedFiles.GetValueOrDefault(reference.ProjectDirectory) is { } files
                    ? TreesOf(files, sharedTrees, removed)
                    : [];
                trees.AddRange(LinkedTrees(partition, root, ReferencedProjectAliases(partition, reference.ProjectDirectory), sharedTrees, removed));
                if (trees.Count == 0)
                {
                    diagnostic(string.Create(CultureInfo.InvariantCulture,
                        $"The extern alias(es) {string.Join(", ", reference.Aliases)} that {Path.GetFileName(plan.Project.ProjectFile)} gives its reference to {Path.GetFileName(reference.ProjectFile)} were not applied: no C# file of that project compiles beside it, so calls through those aliases stay unresolved."));
                    continue;
                }

                aliasedProjects.Add((reference, trees));
            }

            // The trees of the family's other alias plans leave the rest compilation when a
            // project of the family references them and they declare extern aliases: a project's
            // own aliases bind only in its own compilation, so the referencing project binds
            // against the binding compilation, the way it binds against the built assembly.
            var siblingTrees = new List<(SourceFamilies.AliasPlan Plan, List<SyntaxTree> Trees)>();
            foreach (var other in partition.AliasPlans)
            {
                if (ReferenceEquals(other, plan)
                    || !partition.AliasDirectoriesReferencedByFamily.Contains(other.Project.ProjectDirectory)
                    || aliasedProjects.Any(applied => SafeFileRead.PathComparer.Equals(applied.Reference.ProjectDirectory, other.Project.ProjectDirectory))
                    || !other.CSharpFiles.Any(file => sharedTrees.GetValueOrDefault(file) is { } tree && !removed.Contains(tree) && DeclaresExternAlias(tree)))
                {
                    continue;
                }

                var trees = TreesOf(other.CSharpFiles, sharedTrees, removed);
                trees.AddRange(LinkedTrees(partition, root, other.Project, sharedTrees, removed));
                if (trees.Count > 0)
                {
                    siblingTrees.Add((other, trees));
                }
            }

            var restBase = shared.RemoveSyntaxTrees(removed);
            var references = new List<MetadataReference>(ownReferences(plan));
            var bindings = aliasedProjects.Select(aliased => (aliased.Reference, Binding: CreateBinding(partition, shared, restBase, aliased.Reference.AssemblyName, aliased.Reference.ProjectDirectory, aliased.Trees, implicitTree, ownReferences))).ToList();
            var siblingBindings = siblingTrees.Select(sibling => (sibling.Plan, Binding: CreateBinding(partition, shared, restBase, sibling.Plan.Project.AssemblyName, sibling.Plan.Project.ProjectDirectory, sibling.Trees, implicitTree, ownReferences))).ToList();
            if (restBase.SyntaxTrees.Any(tree => !ReferenceEquals(tree, implicitTree)))
            {
                // The rest compilation takes the bindings another project of the family
                // references, with the global alias the build's transitive reference gives, so
                // that project's signatures resolve and its calls into the aliased project keep
                // binding.
                var globalBindings = bindings.Where(binding => plan.FamilySharedReferences.Contains(binding.Reference.ProjectDirectory)).Select(binding => binding.Binding)
                    .Concat(siblingBindings.Select(sibling => sibling.Binding))
                    .ToList();
                var restReference = restBase.ToMetadataReference();
                if (globalBindings.Count > 0)
                {
                    var rest = restBase.WithReferences([.. restBase.References, .. globalBindings.Select(binding => binding.ToMetadataReference(ImmutableArray.Create(ExternAliases.GlobalAlias)))]);
                    restReference = rest.ToMetadataReference();
                }

                references.Add(restReference);
            }

            foreach (var (reference, binding) in bindings)
            {
                var aliases = plan.FamilySharedReferences.Contains(reference.ProjectDirectory) && !reference.Aliases.Contains(ExternAliases.GlobalAlias, StringComparer.Ordinal)
                    ? reference.Aliases.Add(ExternAliases.GlobalAlias)
                    : reference.Aliases;
                references.Add(binding.ToMetadataReference(aliases));
            }

            foreach (var (_, binding) in siblingBindings)
            {
                references.Add(binding.ToMetadataReference(ImmutableArray.Create(ExternAliases.GlobalAlias)));
            }

            var compilation = CSharpCompilation.Create(
                plan.Project.AssemblyName,
                implicitTree is null ? own : [implicitTree, .. own],
                references,
                shared.Options);
            if (StrongNamedFriend(compilation, references, plan) is { } friend)
            {
                // Roslyn grants a strong-named friend only when the compilation carries the key
                // the declaration names; the project's build output supplies it when one exists.
                if (TryClaimFriendKey(plan, friend, shared.Options, out var options))
                {
                    compilation = (CSharpCompilation)compilation.WithOptions(options);
                }
                else
                {
                    diagnostic(string.Create(CultureInfo.InvariantCulture,
                        $"An InternalsVisibleTo declaration for '{friend}' in a project that {Path.GetFileName(plan.Project.ProjectFile)} references is strong-named, and the public key of {Path.GetFileName(plan.Project.ProjectFile)} could not be read from its build output, so the internals that declaration guards stay inaccessible from the project's compilation."));
                }
            }

            SourceAssemblyDisplays.RenameToShared(compilation, shared, own);
            compilations.Add(compilation);
            foreach (var file in plan.CSharpFiles)
            {
                if (homeByPath.ContainsKey(file))
                {
                    homeByPath[file] = compilation;
                }
            }
        }
    }

    /// <summary>The trees of <paramref name="files" /> that still compile beside the plan, marking them removed.</summary>
    private static List<SyntaxTree> TreesOf(IEnumerable<string> files, Dictionary<string, SyntaxTree> sharedTrees, HashSet<SyntaxTree> removed)
    {
        List<SyntaxTree> trees = [];
        foreach (var file in files)
        {
            if (sharedTrees.GetValueOrDefault(file) is { } tree && !removed.Contains(tree))
            {
                removed.Add(tree);
                trees.Add(tree);
            }
        }

        return trees;
    }

    /// <summary>
    ///     The files outside every project that <paramref name="project" /> links with a
    ///     <c>&lt;Compile Include&gt;</c> item, as trees: their <c>global using</c>s and
    ///     internal members belong to the project's compilation, where the project's build puts
    ///     them.
    /// </summary>
    private static List<SyntaxTree> LinkedTrees(SourceFamilies.PartitionPlan partition, string? root, ExternAliases.ProjectAliases? project, Dictionary<string, SyntaxTree> sharedTrees, HashSet<SyntaxTree> removed)
    {
        List<SyntaxTree> trees = [];
        if (project is null
            || partition.LooseCSharpFiles.Count == 0
            || root is null
            || !SafeFileRead.TryReadAllText(project.ProjectFile, out var content))
        {
            return trees;
        }

        var segments = MsBuildImports.ExpandProject(root, project.ProjectDirectory, project.ProjectFile, content);
        if (!segments.Any(segment => segment.Content.Contains("Compile", StringComparison.OrdinalIgnoreCase)))
        {
            return trees;
        }

        var linked = new HashSet<string>(SafeFileRead.PathComparer);
        foreach (var (file, match, _) in MsBuildImports.Items(segments, "Compile"))
        {
            var include = MsBuildImports.Attributes(match).GetValueOrDefault("Include");
            if (string.IsNullOrWhiteSpace(include) || include.Contains("$(", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var pattern in include.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string full;
                try
                {
                    full = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, pattern.Replace('\\', '/')));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    continue;
                }

                foreach (var candidate in partition.LooseCSharpFiles)
                {
                    if (!linked.Contains(candidate) && MatchesLink(full, candidate))
                    {
                        linked.Add(candidate);
                    }
                }
            }
        }

        foreach (var file in linked)
        {
            if (sharedTrees.GetValueOrDefault(file) is { } tree && !removed.Contains(tree))
            {
                removed.Add(tree);
                trees.Add(tree);
            }
        }

        return trees;
    }

    /// <summary>The alias-shaped facts of a referenced project, when it carries an alias plan of its own.</summary>
    private static ExternAliases.ProjectAliases? ReferencedProjectAliases(SourceFamilies.PartitionPlan partition, string projectDirectory) =>
        partition.AliasPlans.FirstOrDefault(plan => SafeFileRead.PathComparer.Equals(plan.Project.ProjectDirectory, projectDirectory))?.Project;

    /// <summary>
    ///     Whether an analyzed file outside every project is compiled by a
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

    /// <summary>
    ///     The compilation of a project referenced through an alias, or of a sibling alias plan
    ///     another project references: named as the project builds, binding against its own
    ///     aliased references when it carries an alias plan of its own, and against the rest of
    ///     the family.
    /// </summary>
    private static CSharpCompilation CreateBinding(
        SourceFamilies.PartitionPlan partition,
        CSharpCompilation shared,
        CSharpCompilation restBase,
        string assemblyName,
        string? referencedProjectDirectory,
        List<SyntaxTree> trees,
        SyntaxTree? implicitTree,
        Func<SourceFamilies.AliasPlan, IReadOnlyList<MetadataReference>> ownReferences)
    {
        var references = partition.AliasPlans.FirstOrDefault(plan => SafeFileRead.PathComparer.Equals(plan.Project.ProjectDirectory, referencedProjectDirectory)) is { } referencedPlan
            ? ownReferences(referencedPlan)
            : shared.References;
        var binding = CSharpCompilation.Create(
            assemblyName,
            implicitTree is null ? trees : [implicitTree, .. trees],
            [.. references, restBase.ToMetadataReference()],
            shared.Options);
        SourceAssemblyDisplays.RenameToShared(binding, shared, trees);
        return binding;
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
    ///     The name of a strong-named friend that an <c>InternalsVisibleTo</c> declaration of
    ///     the plan's references gives the project's assembly, or null when no declaration
    ///     strong-names the compilation.
    /// </summary>
    private static string? StrongNamedFriend(CSharpCompilation compilation, List<MetadataReference> references, SourceFamilies.AliasPlan plan)
    {
        var friendName = plan.Project.AssemblyName;
        foreach (var reference in references)
        {
            if (compilation.GetAssemblyOrModuleSymbol(reference) is not IAssemblySymbol assembly)
            {
                continue;
            }

            foreach (var attribute in assembly.GetAttributes())
            {
                if (attribute.AttributeClass is not { } attributeClass
                    || attributeClass.ToDisplayString() != "System.Runtime.CompilerServices.InternalsVisibleToAttribute"
                    || attribute.ConstructorArguments.IsEmpty
                    || attribute.ConstructorArguments[0].Value is not string named)
                {
                    continue;
                }

                // The friend declaration is one string: the name, optionally followed by the
                // public key that makes it strong-named.
                var comma = named.IndexOf(',', StringComparison.Ordinal);
                var friend = (comma < 0 ? named : named[..comma]).Trim();
                var rest = comma < 0 ? string.Empty : named[(comma + 1)..];
                if (!string.Equals(friend, friendName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (rest.Contains("PublicKey=", StringComparison.OrdinalIgnoreCase)
                    || attribute.NamedArguments.Any(pair => pair.Key == "PublicKey" && pair.Value.Value is string key && key.Length > 0))
                {
                    return friendName;
                }
            }
        }

        return null;
    }

    /// <summary>
    ///     Claims the project's public key for the friend check, read from its build output
    ///     (a strong-named assembly carries it in its assembly definition). Returns false when
    ///     no build supplies a key, which the caller reports as a diagnostic.
    /// </summary>
    private static bool TryClaimFriendKey(SourceFamilies.AliasPlan plan, string friend, CompilationOptions sharedOptions, out CompilationOptions options)
    {
        options = sharedOptions;
        var binDirectory = Path.Combine(plan.Project.ProjectDirectory, "bin");
        foreach (var configuration in new[] { "Release", "Debug" })
        {
            var directory = Path.Combine(binDirectory, configuration);
            if (!Directory.Exists(directory))
            {
                continue;
            }

            foreach (var candidate in SafeFileRead.EnumerateAllFilesSafe(directory, $"{friend}.dll"))
            {
                if (TryReadPublicKey(candidate, out var publicKey))
                {
                    options = WithCryptoPublicKey((CSharpCompilationOptions)options, publicKey);
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Whether the file carries the assembly definition's public key blob.</summary>
    private static bool TryReadPublicKey(string path, out ImmutableArray<byte> publicKey)
    {
        publicKey = [];
        if (SafeFileRead.TryReadAllBytes(path) is not { } bytes)
        {
            return false;
        }

        try
        {
            using var pe = new PEReader(bytes.ToImmutableArray());
            if (!pe.HasMetadata)
            {
                return false;
            }

            var reader = pe.GetMetadataReader();
            var definition = reader.GetAssemblyDefinition();
            if ((definition.Flags & AssemblyFlags.PublicKey) == 0)
            {
                return false;
            }

            var blob = reader.GetBlobBytes(definition.PublicKey);
            if (blob is null || blob.Length == 0)
            {
                return false;
            }

            publicKey = blob.ToImmutableArray();
            return true;
        }
        catch (Exception ex) when (ex is BadImageFormatException or IOException)
        {
            return false;
        }
    }

    /// <summary>The plan's options with the project's public key claimed for the friend check.</summary>
    private static CSharpCompilationOptions WithCryptoPublicKey(CSharpCompilationOptions options, ImmutableArray<byte> publicKey) => new(
        options.OutputKind,
        options.ReportSuppressedDiagnostics,
        options.ModuleName,
        options.MainTypeName,
        options.ScriptClassName,
        options.Usings,
        options.OptimizationLevel,
        options.CheckOverflow,
        options.AllowUnsafe,
        null,
        null,
        publicKey,
        options.DelaySign,
        options.Platform,
        options.GeneralDiagnosticOption,
        options.WarningLevel,
        options.SpecificDiagnosticOptions,
        options.ConcurrentBuild,
        options.Deterministic,
        options.XmlReferenceResolver,
        options.SourceReferenceResolver,
        options.MetadataReferenceResolver,
        options.AssemblyIdentityComparer,
        options.StrongNameProvider,
        options.PublicSign,
        options.MetadataImportOptions,
        options.NullableContextOptions);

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
