using Depscan.Infrastructure;
using Depscan.Projects;
using Depscan.References;
using Depscan.Source;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.VisualBasic;

namespace Depscan.Frameworks;

/// <summary>The compilations built during source analysis, handed to framework providers for reuse.</summary>
public sealed class SourceCompilations
{
    /// <summary>The first C# compilation: the only one on a single-family tree, the first family's on a mixed tree.</summary>
    public CSharpCompilation? CSharp { get; init; }

    /// <summary>
    ///     Every C# compilation, one per reference-pack family on a mixed tree (issue #146) and
    ///     exactly one on a single-family tree, where it holds <see cref="CSharp" /> itself.
    /// </summary>
    public IReadOnlyList<CSharpCompilation> CSharpAll { get; init; } = [];

    public VisualBasicCompilation? VisualBasic { get; init; }

    public IReadOnlyList<VisualBasicCompilation> VisualBasicAll { get; init; } = [];

    /// <summary>
    ///     On a mixed tree, the compilation each C# file is analyzed in (its family's). A file a
    ///     second family compiles for call binding alone keeps its home here, so the semantic
    ///     model a provider reads is the one the analysis used. Null on a single-family tree.
    /// </summary>
    internal IReadOnlyDictionary<string, CSharpCompilation>? CSharpHomeByPath { get; init; }

    public static readonly SourceCompilations Empty = new();
}

/// <summary>
///     Shared context handed to every framework provider: the compilations Dosai already built
///     (or freshly built ones for standalone callers), the detected file set, package URLs, and a
///     diagnostics sink. Providers must read state from here instead of re-scanning the tree.
/// </summary>
public sealed class FrameworkContext
{
    private FrameworkContext(string basePath)
    {
        BasePath = basePath;
    }

    public string BasePath { get; }

    /// <summary>The first C# compilation; null when the tree compiled none. Providers gate on this, walk <see cref="CSharpTrees" />.</summary>
    public CSharpCompilation? CSharp => CSharpAll.Count > 0 ? CSharpAll[0] : null;

    /// <summary>
    ///     Every C# compilation of the tree: one per reference-pack family on a mixed tree
    ///     (issue #146), in family order (modern .NET, .NET Framework, netstandard). Bridge
    ///     trees (a netstandard library compiled into two families) appear in the first family
    ///     that holds them, and every tree-facing helper dedupes on that order.
    /// </summary>
    public IReadOnlyList<CSharpCompilation> CSharpAll { get; private set; } = [];

    public VisualBasicCompilation? VisualBasic => VisualBasicAll.Count > 0 ? VisualBasicAll[0] : null;

    public IReadOnlyList<VisualBasicCompilation> VisualBasicAll { get; private set; } = [];

    public PackageUrlResolver PurlResolver { get; private set; } = null!;

    /// <summary>Set once by <see cref="InitializeDetection" />; providers read it from <see cref="Detection" />.</summary>
    private FrameworkDetection? _detection;

    public FrameworkDetection Detection => _detection ??= FrameworkDetection.Detect(this);

    /// <summary>.cs and .vb files below the analysis root (bin/obj excluded).</summary>
    public List<string> SourceFiles { get; } = [];

    /// <summary>.cshtml and .razor template files below the analysis root.</summary>
    public List<string> TemplateFiles { get; } = [];

    /// <summary>.proto IDL files below the analysis root.</summary>
    public List<string> ProtoFiles { get; } = [];

    /// <summary>On-disk model artifacts (.onnx/.gguf/.safetensors/.pt/.pth) below the root.</summary>
    public List<string> ModelArtifacts { get; } = [];

    /// <summary>Config/manifest files providers may consult: host.json, function.json, web.config, app.config, *.csproj, serverless templates.</summary>
    public List<string> ConfigFiles { get; } = [];

    public List<FrameworkDiagnostic> Diagnostics { get; } = [];

    /// <summary>
    ///     Mount points discovered by other providers (MapHub, MapGrpcService, MapGraphQL, MapMcp,
    ///    ...): the route lives at the mount, not the class, so the owning provider reads it from here.
    /// </summary>
    public List<MountPoint> MountPoints { get; } = [];

    /// <summary>
    ///     Type declarations already handled by an earlier provider ("{filePath}:{typeName}").
    ///     Later providers skip these to avoid duplicate endpoints for the same controller.
    /// </summary>
    public HashSet<string> HandledTypeIds { get; } = new(StringComparer.Ordinal);

    /// <summary>
    ///     Proto service contracts parsed from .proto files by the protobuf provider. The gRPC
    ///     provider joins implementation classes against these to build /package.Service/Method paths.
    /// </summary>
    public List<ProtoServiceContract> ProtoServices { get; } = [];

    /// <summary>Server-wide gRPC configuration facts (reflection exposed, JSON transcoding, gRPC-Web).</summary>
    public Dictionary<string, string> GrpcServerProperties { get; } = new(StringComparer.Ordinal);

    public bool ClassifyData { get; internal set; } = true;

    private readonly Dictionary<string, string> _textCache = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _rawUrlsCache = new(StringComparer.Ordinal);

    /// <summary>
    ///     File text for a tree, cached: providers gate on keyword containment and must not
    ///     re-read or re-string a tree each.
    /// </summary>
    public string TextFor(SyntaxTree tree)
    {
        if (_textCache.TryGetValue(tree.FilePath, out var text))
        {
            return text;
        }

        _treeTexts ??= MaterializeTreeTexts();
        text = _treeTexts.TryGetValue(tree, out var materialized) ? materialized : tree.ToString();
        _textCache[tree.FilePath] = text;
        return text;
    }

    /// <summary>
    ///     Every compilation tree's text, rendered once on the worker team (issue #65): the
    ///     providers' keyword gates ask for every tree's text, and rendering a large tree's text
    ///     one tree at a time on the provider thread was a serial pass over the whole source.
    ///     Keyed by tree, not path, so <see cref="TextFor" /> keeps answering by path exactly as
    ///     before (the first tree asked for under a path names its text).
    /// </summary>
    private Dictionary<SyntaxTree, string> MaterializeTreeTexts()
    {
        var trees = CSharpTrees.Concat(VisualBasicAll.SelectMany(compilation => compilation.SyntaxTrees)).Distinct().ToArray();
        var texts = new string[trees.Length];
        DedicatedStack.ForEach("Dosai framework tree text", Math.Max(1, Dosai.MaxSymbolAnalysisWorkers), trees.Length,
            index => texts[index] = trees[index].ToString());
        var byTree = new Dictionary<SyntaxTree, string>(trees.Length, ReferenceEqualityComparer.Instance);
        for (var index = 0; index < trees.Length; index++)
        {
            byTree.TryAdd(trees[index], texts[index]);
        }

        return byTree;
    }

    private Dictionary<SyntaxTree, string>? _treeTexts;

    /// <summary>File-scoped heuristic URLs for a tree (RawUrls), computed once per file.</summary>
    public List<string> RawUrlsFor(SyntaxTree tree)
    {
        if (_rawUrlsCache.TryGetValue(tree.FilePath, out var urls))
        {
            return urls;
        }

        urls = ProviderHelpers.ExtractRawUrls(TextFor(tree));
        _rawUrlsCache[tree.FilePath] = urls;
        return urls;
    }

    /// <summary>True when any keyword appears in the tree's text, the cheap per-file provider gate.</summary>
    public bool TextContainsAny(SyntaxTree tree, params string[] keywords)
    {
        var text = TextFor(tree);
        // A null search is a list holding an empty keyword, which Contains("") matched in every text.
        return KeywordSearch(keywords) is not { } search || text.AsSpan().ContainsAny(search);
    }

    /// <summary>
    ///     One vectorized multi-string search per distinct keyword list (ordinal, like the
    ///     <c>string.Contains</c> loop it replaces): every provider gates every tree on a keyword
    ///     list, and one pass over the text per keyword was the framework phase's serial cost on
    ///     large trees (issue #65). A list holding an empty keyword matches every text, exactly
    ///     as <c>Contains("")</c> did.
    /// </summary>
    private System.Buffers.SearchValues<string>? KeywordSearch(string[] keywords)
    {
        var key = string.Join('\u0000', keywords);
        if (!_keywordSearches.TryGetValue(key, out var search))
        {
            search = keywords.Any(keyword => keyword.Length == 0)
                ? null
                : System.Buffers.SearchValues.Create(keywords, StringComparison.Ordinal);
            _keywordSearches[key] = search;
        }

        return search;
    }

    private readonly Dictionary<string, System.Buffers.SearchValues<string>?> _keywordSearches = new(StringComparer.Ordinal);

    public int MaxConventionalRoutes { get; internal set; } = 500;

    /// <summary>Full prompt text is redacted by default; opted in via --include-prompt-text.</summary>
    public bool IncludePromptText { get; internal set; }

    /// <summary>
    ///     CI-policy allowlist (--mcp-allowlist) of MCP stdio transport commands whose launches are
    ///     approved; null disables allowlist suppression.
    /// </summary>
    public IReadOnlySet<string>? McpAllowlist { get; internal set; }

    /// <summary>
    ///     Builds a context that reuses compilations Dosai already constructed for methods/call-graph
    ///     extraction, avoiding a second parse of every source file.
    /// </summary>
    public static FrameworkContext FromCompilations(string basePath, CSharpCompilation? csharp, VisualBasicCompilation? visualBasic, PackageUrlResolver purlResolver)
    {
        var compilations = new SourceCompilations
        {
            CSharp = csharp,
            CSharpAll = csharp is null ? [] : [csharp],
            VisualBasic = visualBasic,
            VisualBasicAll = visualBasic is null ? [] : [visualBasic]
        };
        return FromCompilations(basePath, compilations, purlResolver);
    }

    /// <summary>
    ///     Builds a context over every compilation of the tree, one per reference-pack family on
    ///     a mixed tree (issue #146): providers see each tree once (family order decides which
    ///     compilation answers a bridged tree's semantic model) and stay family-agnostic.
    /// </summary>
    public static FrameworkContext FromCompilations(string basePath, SourceCompilations compilations, PackageUrlResolver purlResolver)
    {
        var context = new FrameworkContext(basePath)
        {
            CSharpAll = compilations.CSharpAll,
            VisualBasicAll = compilations.VisualBasicAll,
            PurlResolver = purlResolver,
            _csharpHomeByPath = compilations.CSharpHomeByPath
        };
        context.DiscoverFiles();
        return context;
    }

    /// <summary>
    ///     Builds a context with fresh compilations. Used when framework analysis runs standalone
    ///     (e.g. from the dataflows command). Reference resolution mirrors Dosai's source
    ///     pipeline, including the per-family compilations of a mixed tree (issue #146).
    /// </summary>
    public static FrameworkContext Create(string basePath)
    {
        var context = new FrameworkContext(basePath) { PurlResolver = PackageUrlResolver.Create(basePath) };
        context.DiscoverFiles();
        var partition = SourceFamilies.PartitionSources(basePath, context.SourceFiles
            .Where(file => file.EndsWith(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
            .ToArray());
        foreach (var diagnostic in partition.Diagnostics)
        {
            context.Diagnostics.Add(new FrameworkDiagnostic("context", diagnostic));
        }

        var csharpTrees = context.SourceFiles
            .Where(file => file.EndsWith(Constants.CSharpSourceExtension, StringComparison.OrdinalIgnoreCase))
            .Select(context.TryReadFile)
            .Where(read => read.Text is not null)
            .Select(read => CSharpSourceParser.Parse(read.Text!, read.Path, basePath, partition.ParseVersion(read.Path)))
            .ToList();
        var keptByPath = new Dictionary<string, CSharpSyntaxTree>(StringComparer.Ordinal);
        foreach (var tree in csharpTrees)
        {
            keptByPath.TryAdd(tree.FilePath, tree);
        }

        var implicitUsingsTree = CSharpSourceParser.TryCreateImplicitUsingsTree(basePath);
        var csharpCompilations = new List<CSharpCompilation>();
        var csharpHomeByPath = new Dictionary<string, CSharpCompilation>(SafeFileRead.PathComparer);
        var compilationTrees = new SourceFamilies.CompilationTrees(keptByPath, implicitUsingsTree);
        foreach (var (plan, set) in FamilyReferenceSets(basePath, partition, context.Diagnostics))
        {
            // One compilation per (family, language version, issue #149): a bridged file is a
            // second tree of the same path, so the home map says which one a provider walks.
            var trees = compilationTrees.For(plan);
            if (trees.Count == 0)
            {
                continue;
            }

            var compilation = CSharpCompilation.Create(
                "Dosai.FrameworkAnalysis.CSharp",
                syntaxTrees: trees,
                references: set,
                options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            csharpCompilations.Add(compilation);
            foreach (var file in plan.CSharpFiles)
            {
                if (keptByPath.ContainsKey(file))
                {
                    csharpHomeByPath[file] = compilation;
                }
            }
        }

        context.CSharpAll = csharpCompilations;
        if (!partition.IsSingleFamily)
        {
            context._csharpHomeByPath = csharpHomeByPath;
        }

        var vbTrees = context.SourceFiles
            .Where(file => file.EndsWith(Constants.VBSourceExtension, StringComparison.OrdinalIgnoreCase))
            .Select(context.TryReadFile)
            .Where(read => read.Text is not null)
            .Select(read => (VisualBasicSyntaxTree)VisualBasicSyntaxTree.ParseText(read.Text!, path: read.Path))
            .ToList();
        var vbByPath = new Dictionary<string, VisualBasicSyntaxTree>(StringComparer.Ordinal);
        foreach (var tree in vbTrees)
        {
            vbByPath.TryAdd(tree.FilePath, tree);
        }

        var vbCompilations = new List<VisualBasicCompilation>();
        foreach (var (plan, set) in FamilyReferenceSets(basePath, partition, context.Diagnostics))
        {
            var trees = new List<VisualBasicSyntaxTree>();
            foreach (var file in plan.VbFiles.Concat(plan.BridgeVbFiles))
            {
                if (vbByPath.TryGetValue(file, out var tree))
                {
                    trees.Add(tree);
                }
            }

            if (trees.Count == 0)
            {
                continue;
            }

            vbCompilations.Add(VisualBasicCompilation.Create(
                "Dosai.FrameworkAnalysis.VisualBasic",
                syntaxTrees: trees,
                references: set,
                options: new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary)));
        }

        context.VisualBasicAll = vbCompilations;

        return context;
    }

    /// <summary>
    ///     One reference list per family, each built like <see cref="Dosai.GetSourceMethods" />
    ///     builds the single set: the family's framework references with the tree's build output
    ///     and restore-cache offers replayed into it (one reference per assembly name, highest
    ///     version first, issue #81).
    /// </summary>
    private static List<(SourceFamilies.FamilyPlan Plan, List<MetadataReference> References)> FamilyReferenceSets(
        string basePath, SourceFamilies.PartitionPlan partition, List<FrameworkDiagnostic> diagnostics)
    {
        var sets = new List<(SourceFamilies.FamilyPlan Plan, List<MetadataReference> References)>();
        foreach (var plan in partition.Families)
        {
            var references = new CompilationReferenceSet(FrameworkReferences.ForFamily(basePath, plan.Moniker).References, basePath);
            foreach (var assemblyPath in EnumerateFilesSafe(basePath, Constants.AssemblyExtension).Where(assemblyPath => partition.Offers(plan, assemblyPath)))
            {
                references.AddBuildOutput(assemblyPath);
            }

            // Restored-but-unbuilt trees: package DLLs from the NuGet cache, unpinned from bytes so
            // the shared packages folder is never locked.
            foreach (var cacheAssembly in partition.RestoreOffersFor(plan, basePath, references))
            {
                references.AddRestoreCache(cacheAssembly, NuGetRestoreCache.TryCreateUnpinnedReference);
            }

            // C# and Visual Basic each build these sets, so the same line can come twice.
            if (references.UnreadBuildOutputDiagnostic() is { } unread
                && new FrameworkDiagnostic("context", unread) is var diagnostic
                && !diagnostics.Contains(diagnostic))
            {
                diagnostics.Add(diagnostic);
            }

            sets.Add((plan, [.. references.References()]));
        }

        return sets;
    }

    /// <summary>Reads a source file for the standalone compilation, skipping unreadable files with a diagnostic instead of failing the run.</summary>
    private (string Path, string? Text) TryReadFile(string file)
    {
        try
        {
            return (file, SafeFileRead.TryReadAllText(file, out var fileText) ? fileText : string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Diagnostics.Add(new FrameworkDiagnostic("context", $"Could not read source file, skipped: {Path.GetFileName(file)}"));
            return (file, null);
        }
    }

    public SemanticModel? GetSemanticModel(SyntaxTree tree)
    {
        _treeCompilation ??= IndexTreesByCompilation();
        return _treeCompilation.TryGetValue(tree, out var compilation) ? compilation.GetSemanticModel(tree) : null;
    }

    /// <summary>
    ///     Every tree of every compilation, keyed by tree reference: a bridge tree lives in two
    ///     compilations and the family that analyzes it (its analysis home; the first
    ///     family in <see cref="CSharpAll" /> order when none is recorded) answers, so every caller of one tree sees one model. Built once because
    ///     <c>Compilation.ContainsSyntaxTree</c> scans the tree list, which is quadratic when
    ///     every provider asks per tree.
    /// </summary>
    private Dictionary<SyntaxTree, Compilation> IndexTreesByCompilation()
    {
        var byTree = new Dictionary<SyntaxTree, Compilation>(ReferenceEqualityComparer.Instance);
        foreach (var compilation in CSharpAll.Concat<Compilation>(VisualBasicAll))
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                byTree.TryAdd(tree, compilation);
            }
        }

        // A tree compiled into several families answers from the family that analyzes it.
        if (_csharpHomeByPath is { } home)
        {
            foreach (var compilation in CSharpAll)
            {
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (home.TryGetValue(tree.FilePath, out var homeCompilation) && ReferenceEquals(homeCompilation, compilation))
                    {
                        byTree[tree] = compilation;
                    }
                }
            }
        }

        return byTree;
    }

    private Dictionary<SyntaxTree, Compilation>? _treeCompilation;

    private IReadOnlyDictionary<string, CSharpCompilation>? _csharpHomeByPath;

    /// <summary>
    ///     Every C# syntax tree, each exactly once: family order, then tree order within a
    ///     family, with bridge trees kept at their first (home) family so no provider walks a
    ///     tree twice (issue #146).
    /// </summary>
    public IEnumerable<CSharpSyntaxTree> CSharpTrees
    {
        get
        {
            if (_csharpHomeByPath is not { } home)
            {
                var seen = new HashSet<SyntaxTree>(ReferenceEqualityComparer.Instance);
                foreach (var compilation in CSharpAll)
                {
                    foreach (var tree in compilation.SyntaxTrees.OfType<CSharpSyntaxTree>())
                    {
                        if (seen.Add(tree))
                        {
                            yield return tree;
                        }
                    }
                }

                yield break;
            }

            // A bridged file is one tree per compilation that holds it (a compilation holds one
            // language version, so each parses its own copy, issue #149): the path is the
            // identity, and the tree a provider walks is the home compilation's own.
            var homeTrees = new Dictionary<string, CSharpSyntaxTree>(StringComparer.Ordinal);
            foreach (var compilation in CSharpAll)
            {
                foreach (var tree in compilation.SyntaxTrees.OfType<CSharpSyntaxTree>())
                {
                    if (home.TryGetValue(tree.FilePath, out var homeCompilation) && ReferenceEquals(homeCompilation, compilation))
                    {
                        homeTrees[tree.FilePath] = tree;
                    }
                }
            }

            var seenPaths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var compilation in CSharpAll)
            {
                foreach (var tree in compilation.SyntaxTrees.OfType<CSharpSyntaxTree>())
                {
                    if (seenPaths.Add(tree.FilePath))
                    {
                        yield return homeTrees.GetValueOrDefault(tree.FilePath) ?? tree;
                    }
                }
            }
        }
    }

    /// <summary>
    ///     Every Visual Basic syntax tree, each exactly once: family order, then tree order
    ///     within a family, a bridged tree kept at its first family. The pipeline records no
    ///     home map for Visual Basic, so the first family wins, the rule
    ///     <see cref="CSharpTrees" /> applies when no home map is present.
    /// </summary>
    public IEnumerable<VisualBasicSyntaxTree> VisualBasicTrees
    {
        get
        {
            var seen = new HashSet<SyntaxTree>(ReferenceEqualityComparer.Instance);
            foreach (var compilation in VisualBasicAll)
            {
                foreach (var tree in compilation.SyntaxTrees.OfType<VisualBasicSyntaxTree>())
                {
                    if (seen.Add(tree))
                    {
                        yield return tree;
                    }
                }
            }
        }
    }

    // Providers each walked every tree of the compilation for their node kinds - a dozen full
    // walks of the source, one thread, most of the framework phase on a large tree. The two
    // helpers below give the same nodes in the same order without those walks, and without
    // holding any node: a cache of nodes would pin the red trees the walks let the collector
    // reclaim (2.4 GB on dotnet/runtime).

    /// <summary>
    ///     Type, method or using declarations of a tree, in document order: exactly what
    ///     <c>tree.GetRoot().DescendantNodes().OfType&lt;T&gt;()</c> yields. None of them occurs
    ///     inside a statement or an expression (a local function is a statement, a lambda an
    ///     expression), so the walk skips those - method bodies, initializers and arguments, most
    ///     of a tree.
    /// </summary>
    public static IEnumerable<T> Declarations<T>(SyntaxTree tree) where T : CSharpSyntaxNode
    {
        System.Diagnostics.Debug.Assert(typeof(T).IsAssignableTo(typeof(BaseTypeDeclarationSyntax)) || typeof(T).IsAssignableTo(typeof(BaseMethodDeclarationSyntax)) || typeof(T) == typeof(UsingDirectiveSyntax));
        return tree.GetRoot().DescendantNodes(static node => node is not (StatementSyntax or ExpressionSyntax)).OfType<T>();
    }

    /// <summary>
    ///     The Visual Basic counterpart of <see cref="Declarations{T}" />: a type block is a
    ///     statement there, so the walk descends into type and namespace blocks but not into
    ///     method, property, event and operator blocks, executable statements or expressions,
    ///     where none of the declaration kinds providers look for occurs.
    /// </summary>
    public static IEnumerable<T> VisualBasicDeclarations<T>(SyntaxTree tree) where T : Microsoft.CodeAnalysis.VisualBasic.VisualBasicSyntaxNode =>
        tree.GetRoot().DescendantNodes(static node => node is not (Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockBaseSyntax
            or Microsoft.CodeAnalysis.VisualBasic.Syntax.ExecutableStatementSyntax
            or Microsoft.CodeAnalysis.VisualBasic.Syntax.ExpressionSyntax)).OfType<T>();

    /// <summary>
    ///     The tree's invocations, exactly as <c>tree.GetRoot().DescendantNodes().OfType&lt;InvocationExpressionSyntax&gt;()</c>
    ///     yields them, when one of them has a <see cref="ProviderHelpers.InvocationName" /> that
    ///     passes <paramref name="mayMatch" />; none otherwise. For a loop that acts only on
    ///     invocations whose name passes <paramref name="mayMatch" /> (or a narrower test), skipping
    ///     a tree without such a name skips nothing but the walk.
    /// </summary>
    public IEnumerable<InvocationExpressionSyntax> InvocationsNamed(SyntaxTree tree, Func<string, bool> mayMatch)
        => Invokes(tree, mayMatch) ? tree.GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>() : [];

    /// <summary>Whether any invocation in the tree has a <see cref="ProviderHelpers.InvocationName" /> passing <paramref name="mayMatch" />.</summary>
    public bool Invokes(SyntaxTree tree, Func<string, bool> mayMatch)
    {
        _invocationNames ??= IndexInvocationNames();
        if (!_invocationNames.TryGetValue(tree, out var names))
        {
            // Not a tree of this compilation: no index, so it may.
            return true;
        }

        foreach (var name in names)
        {
            if (mayMatch(name))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The distinct invocation names of every C# tree, gathered once, one tree per worker.</summary>
    private Dictionary<SyntaxTree, string[]> IndexInvocationNames()
    {
        var trees = CSharpTrees.ToArray();
        var names = new string[trees.Length][];
        DedicatedStack.ForEach("Dosai framework invocation names", Math.Max(1, Dosai.MaxSymbolAnalysisWorkers), trees.Length, index =>
        {
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (var invocation in trees[index].GetRoot().DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                distinct.Add(ProviderHelpers.InvocationName(invocation));
            }

            names[index] = [.. distinct];
        });

        var byTree = new Dictionary<SyntaxTree, string[]>(trees.Length, ReferenceEqualityComparer.Instance);
        for (var index = 0; index < trees.Length; index++)
        {
            byTree[trees[index]] = names[index];
        }

        return byTree;
    }

    private Dictionary<SyntaxTree, string[]>? _invocationNames;

    /// <summary>All namespaces imported via using/imports directives across the compilation (lower-cased).</summary>
    public IReadOnlySet<string> ImportedNamespaces
    {
        get
        {
            if (_importedNamespaces is null)
            {
                var set = new HashSet<string>(StringComparer.Ordinal);
                foreach (var tree in CSharpTrees)
                {
                    foreach (var usingDirective in Declarations<UsingDirectiveSyntax>(tree))
                    {
                        var name = usingDirective.Name?.ToString();
                        if (!string.IsNullOrWhiteSpace(name)) set.Add(name);
                    }
                }

                foreach (var tree in VisualBasicAll.SelectMany(compilation => compilation.SyntaxTrees))
                {
                    foreach (var imports in ((VisualBasicSyntaxTree)tree).GetCompilationUnitRoot().DescendantNodes().OfType<Microsoft.CodeAnalysis.VisualBasic.Syntax.SimpleImportsClauseSyntax>())
                    {
                        var name = imports.Name?.ToString();
                        if (!string.IsNullOrWhiteSpace(name)) set.Add(name);
                    }
                }

                _importedNamespaces = set;
            }

            return _importedNamespaces;
        }
    }

    private HashSet<string>? _importedNamespaces;

    /// <summary>
    ///     True when the application applies authorization globally rather than per-endpoint, via an
    ///     <c>AuthorizationOptions.FallbackPolicy</c>, a global <c>AuthorizeFilter</c>, or
    ///     <c>RequireAuthorization()</c> on a controller/page mount.
    /// </summary>
    /// <remarks>
    ///     This is the difference between "this endpoint has no <c>[Authorize]</c>, so it is anonymous"
    ///     and "this endpoint has no <c>[Authorize]</c>, and it does not need one". Without the signal,
    ///     an inbound service carrying no authorization metadata cannot honestly be called public, and
    ///     a service that is never called public never gets its trust boundary evaluated. Syntactic
    ///     evidence only, so callers must not raise confidence above <see cref="ConfidenceTiers.Syntactic" />
    ///     on the strength of it.
    /// </remarks>
    public bool HasGlobalAuthorizationFallback
    {
        get
        {
            if (_hasGlobalAuthorizationFallback is null)
            {
                _hasGlobalAuthorizationFallback = false;
                foreach (var tree in CSharpTrees)
                {
                    if (ContainsActiveGlobalAuthorizationMarker(TextFor(tree)))
                    {
                        _hasGlobalAuthorizationFallback = true;
                        break;
                    }
                }
            }

            return _hasGlobalAuthorizationFallback.Value;
        }
    }

    private bool? _hasGlobalAuthorizationFallback;

    /// <summary>
    ///     The global-authorization markers must appear in live code: a commented-out
    ///     <c>FallbackPolicy</c> line still contains the substring, and treating it as active
    ///     silently suppresses the Public trust zone (and with it the boundary-crossing sweep)
    ///     for the whole application.
    /// </summary>
    private static bool ContainsActiveGlobalAuthorizationMarker(string text)
    {
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimStart();
            if (line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("*", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.Contains("FallbackPolicy", StringComparison.Ordinal) ||
                line.Contains("AuthorizeFilter", StringComparison.Ordinal) ||
                line.Contains("MapControllers().RequireAuthorization", StringComparison.Ordinal) ||
                line.Contains("MapRazorPages().RequireAuthorization", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void DiscoverFiles()
    {
        if (File.Exists(BasePath))
        {
            ClassifyFile(BasePath, SourceFiles, TemplateFiles, ProtoFiles, ConfigFiles, ModelArtifacts);
            return;
        }

        if (!Directory.Exists(BasePath))
        {
            return;
        }

        foreach (var file in EnumerateFilesSafe(BasePath, "*.*"))
        {
            ClassifyFile(file, SourceFiles, TemplateFiles, ProtoFiles, ConfigFiles, ModelArtifacts);
        }
    }

    internal static void ClassifyFile(string file, List<string> sources, List<string> templates, List<string> protos, List<string> configs, List<string>? artifacts = null)
    {
        var name = Path.GetFileName(file);
        var extension = Path.GetExtension(file);
        if (name.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".g.vb", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        switch (extension.ToLowerInvariant())
        {
            case ".cs":
            case ".vb":
                sources.Add(file);
                break;
            case ".cshtml":
            case ".razor":
                templates.Add(file);
                break;
            case ".proto":
                protos.Add(file);
                break;
            case ".onnx":
            case ".gguf":
            case ".safetensors":
            case ".pt":
            case ".pth":
                artifacts?.Add(file);
                break;

            case ".prompty":
                configs.Add(file);
                break;

            case ".json":
                if (name.Equals("host.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("function.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("local.settings.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("appsettings.json", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("appsettings.", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("launchSettings.json", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("aws-lambda-tools-defaults.json", StringComparison.OrdinalIgnoreCase))
                {
                    configs.Add(file);
                }

                break;
            case ".csproj":
            case ".fsproj":
            case ".vbproj":
                configs.Add(file);
                break;
            case ".config":
                if (name.Equals("web.config", StringComparison.OrdinalIgnoreCase) || name.Equals("app.config", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".svc", StringComparison.OrdinalIgnoreCase))
                {
                    configs.Add(file);
                }

                break;
            case ".xml":
                if (name.Equals("serverless.template", StringComparison.OrdinalIgnoreCase) || name.Equals("serverless.xml", StringComparison.OrdinalIgnoreCase))
                {
                    configs.Add(file);
                }

                break;
        }
    }

    internal static IEnumerable<string> EnumerateFilesSafe(string path, string extension)
    {
        if (!Directory.Exists(path))
        {
            return [];
        }

        // "Safe" includes hostile trees: unreadable or over-long subtrees are skipped with a
        // console warning and the readable remainder is returned.
        return SafeFileRead.EnumerateTreeFiles(path, extension)
            .Where(file => !IsIgnoredDirectory(path, file));
    }

    internal static bool IsIgnoredDirectory(string root, string fullPath) =>
        PathSegments.HasDirectorySegmentBelowRoot(root, fullPath, "obj") ||
        PathSegments.HasDirectorySegmentBelowRoot(root, fullPath, "bin") ||
        PathSegments.HasDirectorySegmentBelowRoot(root, fullPath, "node_modules");
}
