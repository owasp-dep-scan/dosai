using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Depscan;

/// <summary>
///     The compilations of the projects whose references carry an extern alias (issue #157,
///     <see cref="SourceFamilies.AliasPlan" />), built after the family compilations by the
///     methods, data-flow and crypto pipelines alike.
/// </summary>
/// <remarks>
///     <para>
///         A project's compilation holds its own trees (the same instances as in its family's
///         compilation, and the implicit-usings tree) and references the project's assemblies with
///         the aliases its build gives them. The rest of the family, every other project's trees,
///         is one compilation reference: the family's compilation with the project's trees
///         removed, so no type of the project is declared twice. The family's compilation keeps
///         the project's trees, so calls from other projects into it bind as before; the trees
///         are analyzed only in the project's own compilation (the home map).
///     </para>
///     <para>
///         A <c>&lt;ProjectReference Aliases&gt;</c> needs the referenced project as an assembly of
///         its own to put the alias on. Its trees become one more compilation, named as the
///         project builds, which binds against the family's references and the rest of the
///         family; it is referenced under the aliases, and its trees leave the compilation
///         reference of the rest. It is compiled for binding only and never analyzed.
///     </para>
/// </remarks>
internal static class AliasCompilations
{
    /// <summary>
    ///     Adds one compilation per alias plan to <paramref name="compilations" /> and makes it
    ///     the home of the plan's files in <paramref name="homeByPath" />.
    /// </summary>
    /// <param name="partition">The tree's partition.</param>
    /// <param name="assemblyName">The name the pipeline gives its compilations; the project's compilation has it too, so no output names another.</param>
    /// <param name="compilations">The family compilations, in order; the plans' compilations are appended.</param>
    /// <param name="homeByPath">Each analyzed file's compilation; a plan's files move to the plan's compilation.</param>
    /// <param name="implicitUsingsPath">The path of the implicit-usings tree, or null when there is none.</param>
    /// <param name="ownReferences">The plan's metadata references, aliased by assembly name.</param>
    /// <param name="diagnostic">Receives a note for an aliased project reference that could not be applied.</param>
    internal static void Add(
        SourceFamilies.PartitionPlan partition,
        string assemblyName,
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

            var own = plan.CSharpFiles.Select(file => sharedTrees.GetValueOrDefault(file)).OfType<SyntaxTree>().ToList();
            var removed = new HashSet<SyntaxTree>(own, ReferenceEqualityComparer.Instance);
            var aliasedProjects = new List<(ExternAliases.ProjectReferenceAlias Reference, List<SyntaxTree> Trees)>();
            foreach (var reference in plan.Project.ProjectReferences)
            {
                var trees = partition.AliasReferencedFiles.GetValueOrDefault(reference.ProjectDirectory) is { } files
                    ? files.Select(file => sharedTrees.GetValueOrDefault(file)).OfType<SyntaxTree>().Where(tree => !removed.Contains(tree)).ToList()
                    : [];
                if (trees.Count == 0)
                {
                    diagnostic(string.Create(CultureInfo.InvariantCulture,
                        $"The extern alias(es) {string.Join(", ", reference.Aliases)} that {Path.GetFileName(plan.Project.ProjectFile)} gives its reference to {Path.GetFileName(reference.ProjectFile)} were not applied: no C# file of that project compiles beside it, so calls through those aliases stay unresolved."));
                    continue;
                }

                removed.UnionWith(trees);
                aliasedProjects.Add((reference, trees));
            }

            var implicitTree = implicitUsingsPath is null ? null : sharedTrees.GetValueOrDefault(implicitUsingsPath);
            var references = new List<MetadataReference>(ownReferences(plan));
            var rest = shared.RemoveSyntaxTrees(removed);
            var restReference = rest.ToMetadataReference();
            if (rest.SyntaxTrees.Any(tree => !ReferenceEquals(tree, implicitTree)))
            {
                references.Add(restReference);
            }

            foreach (var (reference, trees) in aliasedProjects)
            {
                var binding = CSharpCompilation.Create(
                    reference.AssemblyName,
                    implicitTree is null ? trees : [implicitTree, .. trees],
                    [.. shared.References, restReference],
                    shared.Options);
                references.Add(binding.ToMetadataReference(reference.Aliases));
            }

            var compilation = CSharpCompilation.Create(
                assemblyName,
                implicitTree is null ? own : [implicitTree, .. own],
                references,
                shared.Options);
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
