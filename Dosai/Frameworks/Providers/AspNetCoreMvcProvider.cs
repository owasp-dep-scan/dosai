using Depscan.Infrastructure;
using Depscan.Model;
using Depscan.Projects;
using Depscan.Reports;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Depscan.Frameworks.Providers;

/// <summary>
///     ASP.NET Core MVC / Web API controllers. Semantic-first: controllers are confirmed through
///     their base-type chain (ControllerBase/Controller) when references resolve; the
///     ASP.NET name-suffix rule (types ending in "Controller" without [NonController]) covers
///     stub and unrestored projects at medium confidence.
/// </summary>
public sealed class AspNetCoreMvcProvider : IFrameworkProvider
{
    private static readonly Dictionary<string, string> VerbAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["HttpGet"] = "GET",
        ["HttpPost"] = "POST",
        ["HttpPut"] = "PUT",
        ["HttpDelete"] = "DELETE",
        ["HttpPatch"] = "PATCH",
        ["HttpHead"] = "HEAD",
        ["HttpOptions"] = "OPTIONS"
    };

    // The named-argument names this provider's readers query: a Visual Basic spelling is
    // case-insensitive, so the attribute reader keys a written route:= or ROLES:= under the
    // casing these lookups use (issue #161).
    private static readonly string[] KnownNamedArguments = ["Route", "Name", "Order", "Roles", "Policy", "AuthenticationSchemes"];

    // The attributes a parameter's binding source is decided from, by their normalized names:
    // one of the first group takes the parameter out of model binding altogether, else the
    // first of the second group present names the source, else model binding decides.
    private static readonly string[] UnboundParameterAttributes = ["FromServices", "BindNever"];

    private static readonly (string Attribute, string Source)[] BindingSourceAttributes =
    [
        ("FromRoute", "http-route"), ("FromQuery", "http-query"), ("FromHeader", "http-header"), ("FromForm", "http-form"), ("FromBody", "http-body")
    ];

    public string Id => "aspnetcore-mvc";

    public string DisplayName => "ASP.NET Core MVC";

    public bool AppliesTo(FrameworkContext ctx) => ctx.CSharp is not null || ctx.VisualBasic is not null;

    public void Analyze(FrameworkContext ctx, FrameworkResults results)
    {
        var run = new RunState();
        // Conventional patterns and controllers are scoped by project (issue #173): a pattern
        // reaches the controllers of the project that registers it and of every project that
        // project references, never the controllers of a sibling app in the same tree.
        var scope = new RouteScope(ctx.BasePath);
        var candidates = new Dictionary<(INamedTypeSymbol Symbol, string? Project), CandidateParts>(ControllerKeyComparer.Instance);
        var conventionalPatterns = new List<ConventionalPattern>();

        foreach (var tree in ctx.CSharpTrees)
        {
            var model = ctx.GetSemanticModel(tree)!;
            var rawUrls = ctx.RawUrlsFor(tree);

            foreach (var typeDeclaration in FrameworkContext.Declarations<TypeDeclarationSyntax>(tree))
            {
                if (IsControllerCandidate(typeDeclaration, model, out var confidence))
                {
                    // Claim the type so later providers (legacy-web) do not double-report it.
                    ctx.HandledTypeIds.Add($"{tree.FilePath}:{typeDeclaration.Identifier.Text}");
                    AddCandidate(candidates, scope, model.GetDeclaredSymbol(typeDeclaration)?.OriginalDefinition, tree.FilePath,
                        typeDeclaration.GetLocation().GetLineSpan().StartLinePosition.Line + 1, rawUrls, confidence);
                }
            }

            foreach (var invocation in ctx.InvocationsNamed(tree, static name => name is "MapControllerRoute" or "MapRoute" or "MapDefaultControllerRoute" or "MapAreaControllerRoute"))
            {
                var name = ProviderHelpers.InvocationName(invocation);
                if (name.Equals("MapControllerRoute", StringComparison.Ordinal) || name.Equals("MapRoute", StringComparison.Ordinal))
                {
                    // MapControllerRoute(name, pattern[, defaults]) / MapRoute(name, template[, defaults])
                    var arguments = ArgumentsByParameter(invocation, MapControllerRouteParameters);
                    if (ConstantString(arguments.GetValueOrDefault("pattern") ?? SinglePositional(invocation), model) is { } pattern)
                    {
                        var defaults = arguments.GetValueOrDefault("defaults") is { } defaultsArgument ? DefaultsOf(defaultsArgument, model) : null;
                        AddPattern(conventionalPatterns, scope.ProjectOf(tree.FilePath), arguments.GetValueOrDefault("name")?.ToString() ?? string.Empty, pattern, defaults);
                    }
                }
                else if (name.Equals("MapAreaControllerRoute", StringComparison.Ordinal))
                {
                    // MapAreaControllerRoute(name, areaName, pattern[, defaults]): the area name
                    // becomes a default, so only the controllers of that area expand under the
                    // pattern. Arguments may be named and in any order, and the area name is
                    // often a constant (AreaNames.Admin).
                    var arguments = ArgumentsByParameter(invocation, MapAreaControllerRouteParameters);
                    if (ConstantString(arguments.GetValueOrDefault("pattern"), model) is { } pattern && arguments.GetValueOrDefault("areaName") is { } areaArgument)
                    {
                        var defaults = arguments.GetValueOrDefault("defaults") is { } defaultsArgument ? DefaultsOf(defaultsArgument, model) : null;
                        var withArea = defaults is null
                            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                            : new Dictionary<string, string>(defaults, StringComparer.OrdinalIgnoreCase);
                        withArea["area"] = ConstantString(areaArgument, model) ?? areaArgument.ToString();
                        AddPattern(conventionalPatterns, scope.ProjectOf(tree.FilePath), arguments.GetValueOrDefault("name")?.ToString() ?? string.Empty, pattern, withArea);
                    }
                }
                else if (name.Equals("MapDefaultControllerRoute", StringComparison.Ordinal))
                {
                    // MapDefaultControllerRoute() takes no arguments; its pattern is fixed.
                    AddPattern(conventionalPatterns, scope.ProjectOf(tree.FilePath), "default", "{controller=Home}/{action=Index}/{id?}", null);
                }
            }
        }

        // Visual Basic controllers take the same symbol-driven model (issue #170): the tree's
        // VB compilation binds the ASP.NET reference packs like the C# ones, so the class
        // routes, the inheritance rules and the verb attributes read from symbols exactly as
        // they do for C#. Only the declaration and attribute syntax differs. The conventional
        // route registrations above are still read from C# alone (a best-effort area in
        // docs/frameworks.md): a Visual Basic project that registers them in VB gets its
        // attribute-routed actions and no rows for its conventional ones.
        foreach (var tree in ctx.VisualBasicTrees)
        {
            var model = ctx.GetSemanticModel(tree)!;
            var rawUrls = ctx.RawUrlsFor(tree);

            foreach (var typeBlock in FrameworkContext.VisualBasicDeclarations<Microsoft.CodeAnalysis.VisualBasic.Syntax.ClassBlockSyntax>(tree))
            {
                if (IsVisualBasicControllerCandidate(typeBlock, model, out var confidence))
                {
                    // Claim the type so later providers (legacy-web) do not double-report it.
                    ctx.HandledTypeIds.Add($"{tree.FilePath}:{typeBlock.ClassStatement.Identifier.Text}");
                    AddCandidate(candidates, scope, ClassBlockTypeOf(model, typeBlock)?.OriginalDefinition, tree.FilePath,
                        typeBlock.ClassStatement.GetLocation().GetLineSpan().StartLinePosition.Line + 1, rawUrls, confidence);
                }
            }
        }

        var controllers = new List<ControllerModel>();
        foreach (var ((symbol, project), parts) in candidates)
        {
            if (ControllerModelOf(ctx, symbol, project, parts, scope) is { } controller)
            {
                controllers.Add(controller);
            }
        }

        // ASP.NET gives every action an area route value once any controller declares an area.
        run.AreaIsRequiredValue = controllers.Any(controller => controller.Area is not null);
        foreach (var controller in controllers)
        {
            // Two same-named controllers of different projects share one service id (the id is
            // the controller's full name); they are one service with the routes of both, and
            // each keeps its own endpoints and entry points.
            if (!run.Services.TryGetValue(controller.Service.Id, out var serviceState))
            {
                serviceState = new ServiceEmissionState { Service = controller.Service };
                run.Services.Add(controller.Service.Id, serviceState);
                results.Services.Add(controller.Service);
            }
            else if (serviceState.Service is { } shared)
            {
                controller.Service = shared;
            }

            AnalyzeController(ctx, results, controller, scope.PatternsFor(conventionalPatterns, controller.Project), scope, run);
        }
    }

    /// <summary>One registration, with the project that made it and its ordinal among that project's identical registrations.</summary>
    private static void AddPattern(List<ConventionalPattern> patterns, string? project, string name, string pattern, Dictionary<string, string>? defaults)
    {
        var ordinal = patterns.Count(existing => existing.Project == project && existing.Name == name && existing.Pattern == pattern && DefaultsEqual(existing.Defaults, defaults));
        patterns.Add(new ConventionalPattern(project, ordinal, name, pattern, defaults));
    }

    private static bool DefaultsEqual(Dictionary<string, string>? left, Dictionary<string, string>? right)
    {
        if (left is null || right is null)
        {
            return left is null && right is null;
        }

        return left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && string.Equals(value, pair.Value, StringComparison.Ordinal));
    }

    /// <summary>
    ///     The project directory of a tree file, or null for a file no project of the scan root
    ///     owns. Two same-named controllers in different projects stay apart under this key, and
    ///     a null project (a loose file) keeps the historical project-less behaviour. One scope
    ///     serves one provider run on one thread, so its memo tables need no locking.
    /// </summary>
    private sealed class RouteScope(string? basePath)
    {
        private readonly Dictionary<string, string?> projectByFile = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HashSet<string>> relatedProjects = new(SafeFileRead.PathComparer);
        private Dictionary<string, List<string>>? forwardReferences;
        private Dictionary<string, List<string>>? reverseReferences;

        /// <summary>The project of a file, looked up once per file path: every controller, action and registration of one file asks for it.</summary>
        public string? ProjectOf(string filePath)
        {
            if (basePath is null)
            {
                return null;
            }

            if (!projectByFile.TryGetValue(filePath, out var project))
            {
                project = TargetFrameworkDetection.ProjectDirectoryOf(basePath, filePath,
                    Path.GetExtension(filePath).Equals(".cs", StringComparison.OrdinalIgnoreCase) ? ".csproj" : ".vbproj");
                projectByFile.Add(filePath, project);
            }

            return project;
        }

        /// <summary>
        ///     The projects whose registrations can map one project's controllers, the project
        ///     itself included: every project that reaches it through ProjectReference edges
        ///     (an app registering routes for its own controllers and for those of the
        ///     libraries it loads, transitively) and every project it reaches (a library whose
        ///     extension method registers routes that the referencing app calls). Two sibling
        ///     apps reach neither way, so their registrations stay apart (issue #173).
        /// </summary>
        private HashSet<string> RelatedProjects(string project)
        {
            if (relatedProjects.TryGetValue(project, out var cached))
            {
                return cached;
            }

            if (forwardReferences is null || reverseReferences is null)
            {
                (forwardReferences, reverseReferences) = BuildReferences();
            }

            var related = new HashSet<string>(SafeFileRead.PathComparer) { project };
            Walk(project, reverseReferences, related);
            Walk(project, forwardReferences, related);
            relatedProjects.Add(project, related);
            return related;
        }

        private static void Walk(string start, Dictionary<string, List<string>> edges, HashSet<string> into)
        {
            var seen = new HashSet<string>(SafeFileRead.PathComparer) { start };
            var queue = new Queue<string>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                foreach (var next in edges.GetValueOrDefault(queue.Dequeue()) ?? [])
                {
                    if (seen.Add(next))
                    {
                        into.Add(next);
                        queue.Enqueue(next);
                    }
                }
            }
        }

        private (Dictionary<string, List<string>> Forward, Dictionary<string, List<string>> Reverse) BuildReferences()
        {
            var forward = new Dictionary<string, List<string>>(SafeFileRead.PathComparer);
            var reverse = new Dictionary<string, List<string>>(SafeFileRead.PathComparer);
            foreach (var (projectFile, targets) in ExternAliases.ProjectReferenceTargets(basePath))
            {
                var referencing = Path.GetDirectoryName(projectFile);
                if (referencing is null)
                {
                    continue;
                }

                // The targets are a hash set: sort them so the edge lists do not depend on hash order.
                foreach (var target in targets.Order(StringComparer.Ordinal))
                {
                    var referenced = Path.GetDirectoryName(target);
                    if (referenced is null)
                    {
                        continue;
                    }

                    AddEdge(forward, referencing, referenced);
                    AddEdge(reverse, referenced, referencing);
                }
            }

            return (forward, reverse);

            static void AddEdge(Dictionary<string, List<string>> edges, string from, string to)
            {
                if (!edges.TryGetValue(from, out var list))
                {
                    list = [];
                    edges.Add(from, list);
                }

                if (!list.Contains(to, SafeFileRead.PathComparer))
                {
                    list.Add(to);
                }
            }
        }

        /// <summary>
        ///     The patterns that reach one project's controllers: those registered by the
        ///     project itself, by every project that references it and by every project it
        ///     references. A controller or a registration with no project is scoped to nothing,
        ///     so every pattern applies as before (a file-based app in a bare directory).
        /// </summary>
        public List<ConventionalPattern> PatternsFor(List<ConventionalPattern> patterns, string? project)
        {
            if (project is null || patterns.Count == 0)
            {
                return patterns;
            }

            var related = RelatedProjects(project);
            return patterns.Where(pattern => pattern.Project is null || related.Contains(pattern.Project)).ToList();
        }
    }

    private sealed class ControllerKeyComparer : IEqualityComparer<(INamedTypeSymbol Symbol, string? Project)>
    {
        public static readonly ControllerKeyComparer Instance = new();

        public bool Equals((INamedTypeSymbol Symbol, string? Project) x, (INamedTypeSymbol Symbol, string? Project) y) =>
            SymbolEqualityComparer.Default.Equals(x.Symbol, y.Symbol) && SafeFileRead.PathComparer.Equals(x.Project, y.Project);

        public int GetHashCode((INamedTypeSymbol Symbol, string? Project) obj) =>
            SymbolEqualityComparer.Default.GetHashCode(obj.Symbol) ^ (obj.Project is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Project));
    }

    private sealed record CandidateParts(string FilePath, int Line, List<string> RawUrls, string Confidence);

    /// <summary>
    ///     Claims one controller declaration for its (symbol, project) key: the parts of one
    ///     partial controller are one controller (issue #142), the symbol merges them, and the
    ///     service's location is the first part in path order. Two same-named controllers of
    ///     different projects stay two controllers (issue #173), so the key carries the project
    ///     of the part. Shared by the C# and the Visual Basic walks (issue #170); the raw URLs
    ///     of every part merge in tree order, into a copy so the per-file list FrameworkContext
    ///     caches for every controller of that file is never mutated.
    /// </summary>
    private static void AddCandidate(Dictionary<(INamedTypeSymbol Symbol, string? Project), CandidateParts> candidates, RouteScope scope,
        INamedTypeSymbol? symbol, string filePath, int line, List<string> rawUrls, string confidence)
    {
        if (symbol is null)
        {
            return;
        }

        var project = scope.ProjectOf(filePath);
        var key = (symbol, project);
        var parts = new CandidateParts(filePath, line, rawUrls, confidence);
        if (candidates.TryGetValue(key, out var existing))
        {
            var merged = new List<string>(existing.RawUrls);
            foreach (var url in rawUrls)
            {
                ProviderHelpers.AddDistinct(merged, url);
            }

            if (string.CompareOrdinal(filePath, existing.FilePath) < 0)
            {
                existing = existing with { FilePath = filePath, Line = line, Confidence = confidence };
            }

            candidates[key] = existing with { RawUrls = merged };
        }
        else
        {
            candidates.Add(key, parts);
        }
    }

    /// <summary>A pattern a controller's conventional actions expand under, with the defaults that constrain its parameters (issue #143).</summary>
    private sealed record ConventionalPattern(string? Project, int Ordinal, string Name, string Pattern, Dictionary<string, string>? Defaults);

    private static readonly string[] MapControllerRouteParameters = ["name", "pattern", "defaults", "constraints", "dataTokens"];
    private static readonly string[] MapAreaControllerRouteParameters = ["name", "areaName", "pattern", "defaults", "constraints", "dataTokens"];

    /// <summary>
    ///     The arguments of a route registration by parameter name: a named argument by its
    ///     name (<c>template:</c> and <c>url:</c>, the IRouteBuilder and System.Web spellings,
    ///     read as the pattern), a positional one by its place in the extension method's
    ///     parameter list.
    /// </summary>
    private static Dictionary<string, ExpressionSyntax> ArgumentsByParameter(InvocationExpressionSyntax invocation, string[] parameters)
    {
        var byName = new Dictionary<string, ExpressionSyntax>(StringComparer.Ordinal);
        var arguments = invocation.ArgumentList.Arguments;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            var parameter = argument.NameColon?.Name.Identifier.ValueText ?? (index < parameters.Length ? parameters[index] : null);
            if (parameter is "template" or "url")
            {
                parameter = "pattern";
            }

            if (parameter is not null)
            {
                byName.TryAdd(parameter, argument.Expression);
            }
        }

        return byName;
    }

    /// <summary>The only argument of a one-argument registration, read as its pattern.</summary>
    private static ExpressionSyntax? SinglePositional(InvocationExpressionSyntax invocation) =>
        invocation.ArgumentList.Arguments is [{ NameColon: null } only] ? only.Expression : null;

    /// <summary>A string argument's value: a literal, or a constant the model resolves (<c>AreaNames.Admin</c>).</summary>
    private static string? ConstantString(ExpressionSyntax? expression, SemanticModel model) =>
        expression switch
        {
            null => null,
            LiteralExpressionSyntax literal when literal.Token.Value is string text => text,
            _ => model.GetConstantValue(expression) is { HasValue: true, Value: string value } ? value : null
        };

    /// <summary>One (name, value) member of a <c>defaults:</c> initializer, of either initializer shape.</summary>
    private static IEnumerable<(string Name, ExpressionSyntax? Value)> InitializerMembers(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case ObjectCreationExpressionSyntax { Initializer: { } created }:
                foreach (var member in created.Expressions)
                {
                    if (member is AssignmentExpressionSyntax assignment &&
                        assignment.Left is IdentifierNameSyntax assigned)
                    {
                        yield return (assigned.Identifier.Text, assignment.Right);
                    }
                }

                break;
            case ImplicitObjectCreationExpressionSyntax { Initializer: { } created }:
                foreach (var member in created.Expressions)
                {
                    if (member is AssignmentExpressionSyntax assignment &&
                        assignment.Left is IdentifierNameSyntax assigned)
                    {
                        yield return (assigned.Identifier.Text, assignment.Right);
                    }
                }

                break;
            case AnonymousObjectCreationExpressionSyntax anonymous:
                foreach (var declarator in anonymous.Initializers)
                {
                    if (declarator.NameEquals is { } named)
                    {
                        yield return (named.Name.Identifier.Text, declarator.Expression);
                    }
                }

                break;
        }
    }

    /// <summary>The <c>controller</c>/<c>action</c> values a <c>defaults:</c> object initializer fixes (issue #143's M16).</summary>
    private static Dictionary<string, string>? DefaultsOf(ExpressionSyntax expression, SemanticModel model)
    {
        var defaults = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var member in InitializerMembers(expression))
        {
            var name = member.Name;
            var value = member.Value;
            if (name.Length > 0 && value is not null &&
                model.GetConstantValue(value) is { HasValue: true } resolved && resolved.Value is string literal)
            {
                defaults[name] = literal;
            }
        }

        return defaults.Count > 0 ? defaults : null;
    }


    private static bool IsControllerCandidate(TypeDeclarationSyntax typeDeclaration, SemanticModel model, out string confidence)
    {
        confidence = ConfidenceTiers.Syntactic;
        var attributes = ProviderHelpers.AttributesOf(typeDeclaration.AttributeLists).ToList();
        if (attributes.Any(attribute => ProviderHelpers.IsNamed(attribute, "NonController")))
        {
            return false;
        }

        var symbol = model.GetDeclaredSymbol(typeDeclaration);
        if (symbol is not null && ProviderHelpers.DerivesFromAny(symbol, "ApiController"))
        {
            // Web API 2 (System.Web.Http.ApiController): owned by the legacy-web provider.
            return false;
        }

        var typeName = typeDeclaration.Identifier.Text;

        // Follow DefaultControllerTypeProvider: a non-abstract, non-static, non-generic class without
        // [NonController] that EITHER is named *Controller OR derives from ControllerBase. Matching on
        // the name alone both invented controllers (abstract shared bases, FooController<T>) and missed
        // real ones (`class Things : ControllerBase`).
        //
        // MVC additionally requires the type to be public. That is deliberately NOT enforced: an
        // omitted `public` is far more likely to be terse code than a genuine intent to hide the type,
        // and dropping a controller from an attack-surface inventory is a worse failure than listing
        // one that will not bind. Abstract/static/generic carry no such ambiguity, those types can
        // never be routed, and their actions surface through the derived types instead.
        var derivesFromControllerBase = symbol is not null &&
                                        ProviderHelpers.DerivesFromAny(symbol, "ControllerBase", "Controller");
        var namedController = typeName.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) &&
                              !typeName.Equals("ControllerBase", StringComparison.Ordinal) &&
                              !typeName.EndsWith("ControllerBase", StringComparison.Ordinal);
        // A [Controller] on the type or any base makes it a controller without the name or the
        // ControllerBase base (issue #142's M11, the POCO case); a base [NonController] wins in
        // the model build below.
        var carriesControllerAttribute = CarriesControllerAttribute(symbol);
        if (!namedController && !derivesFromControllerBase && !carriesControllerAttribute)
        {
            return false;
        }

        if (typeDeclaration is not ClassDeclarationSyntax ||
            typeDeclaration.Modifiers.Any(SyntaxKind.AbstractKeyword) ||
            typeDeclaration.Modifiers.Any(SyntaxKind.StaticKeyword) ||
            typeDeclaration.TypeParameterList is not null)
        {
            return false;
        }

        // [RoutePrefix] is the Web API 2 convention; attribute names in System.Web.* mark
        // legacy projects even when references are missing. Those belong to the legacy provider.
        if (attributes.Any(attribute => ProviderHelpers.IsNamed(attribute, "RoutePrefix") ||
                                        attribute.Name.ToString().Contains("System.Web.", StringComparison.Ordinal)))
        {
            return false;
        }

        // A resolved ControllerBase base is symbol evidence; a bare name match is not.
        confidence = derivesFromControllerBase ? ConfidenceTiers.Semantic : ConfidenceTiers.Syntactic;

        return true;
    }

    /// <summary>
    ///     The type a Visual Basic class block declares, read through the Visual Basic overloads
    ///     of <c>GetDeclaredSymbol</c>; null when the model binds none. The C# reads go through
    ///     the C# overloads of the same call, which the provider's usings bring into scope.
    ///     Named for the block it reads, unlike <c>Dosai.DeclaringTypeOf</c>, which reads a
    ///     declaring type out of a method id.
    /// </summary>
    private static INamedTypeSymbol? ClassBlockTypeOf(SemanticModel model, Microsoft.CodeAnalysis.VisualBasic.Syntax.ClassBlockSyntax typeBlock) =>
        Microsoft.CodeAnalysis.VisualBasic.VisualBasicExtensions.GetDeclaredSymbol(model, typeBlock);

    /// <summary>
    ///     The Visual Basic counterpart of <see cref="IsControllerCandidate" /> (issue #170):
    ///     the same ASP.NET controller decision, read from a VB class block. Only classes are
    ///     walked, the counterpart of the C# class-only check: a structure can never derive
    ///     from ControllerBase and a module can never be instantiated.
    /// </summary>
    private static bool IsVisualBasicControllerCandidate(Microsoft.CodeAnalysis.VisualBasic.Syntax.ClassBlockSyntax typeBlock, SemanticModel model, out string confidence)
    {
        confidence = ConfidenceTiers.Syntactic;
        var statement = typeBlock.ClassStatement;
        var attributes = statement.AttributeLists.SelectMany(list => list.Attributes).ToList();
        if (attributes.Any(attribute => ProviderHelpers.IsVisualBasicNamed(attribute, "NonController")))
        {
            return false;
        }

        var symbol = ClassBlockTypeOf(model, typeBlock);
        if (symbol is not null && ProviderHelpers.DerivesFromAny(symbol, "ApiController"))
        {
            // Web API 2 (System.Web.Http.ApiController): owned by the legacy-web provider.
            return false;
        }

        var typeName = statement.Identifier.Text;

        // The same rules IsControllerCandidate applies: a non-abstract, non-static, non-generic
        // class without [NonController] that is named *Controller, derives from
        // ControllerBase/Controller, or carries an inherited [Controller]. MVC's public-only
        // rule is likewise not enforced: an omitted Public is more likely terse code than a
        // type meant to stay out of the surface.
        var derivesFromControllerBase = symbol is not null &&
                                        ProviderHelpers.DerivesFromAny(symbol, "ControllerBase", "Controller");
        var namedController = typeName.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) &&
                              !typeName.Equals("ControllerBase", StringComparison.Ordinal) &&
                              !typeName.EndsWith("ControllerBase", StringComparison.Ordinal);
        var carriesControllerAttribute = CarriesControllerAttribute(symbol);
        if (!namedController && !derivesFromControllerBase && !carriesControllerAttribute)
        {
            return false;
        }

        if (statement.Modifiers.Any(Microsoft.CodeAnalysis.VisualBasic.SyntaxKind.MustInheritKeyword) ||
            statement.Modifiers.Any(Microsoft.CodeAnalysis.VisualBasic.SyntaxKind.SharedKeyword) ||
            statement.TypeParameterList is not null)
        {
            return false;
        }

        // [RoutePrefix] is the Web API 2 convention; attribute names in System.Web.* mark
        // legacy projects even when references are missing. Those belong to the legacy provider.
        if (attributes.Any(attribute => ProviderHelpers.IsVisualBasicNamed(attribute, "RoutePrefix") ||
                                        attribute.Name.ToString().Contains("System.Web.", StringComparison.Ordinal)))
        {
            return false;
        }

        // A resolved ControllerBase base is symbol evidence; a bare name match is not.
        confidence = derivesFromControllerBase ? ConfidenceTiers.Semantic : ConfidenceTiers.Syntactic;

        return true;
    }

    /// <summary>Whether the type or any of its bases declares [Controller] (bounded like every chain walk here).</summary>
    private static bool CarriesControllerAttribute(INamedTypeSymbol? symbol)
    {
        for (var type = symbol; type is not null && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
        {
            if (type.GetAttributes().Any(attribute => ProviderHelpers.NormalizeAttributeName(attribute.AttributeClass?.Name ?? string.Empty).Equals("Controller", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     One controller as ASP.NET sees it: its attributes read from the symbol, which merges
    ///     the parts of a partial declaration and sees the attributes of bases that live in a
    ///     package or another compilation (issue #142). The action list holds every action the
    ///     controller exposes, inherited ones included, and both routing passes read it.
    /// </summary>
    private sealed class ControllerModel
    {
        public required INamedTypeSymbol Symbol { get; init; }

        /// <summary>The project whose declaration this model was built from: two same-named controllers of different projects are two models (issue #173).</summary>
        public required string? Project { get; init; }

        public required string FilePath { get; init; }
        public required List<string> RawUrls { get; init; }
        public required string Confidence { get; init; }
        public required bool ApiModelAttribute { get; init; }
        public required List<string> ClassRoutes { get; init; }
        public required string? Area { get; init; }
        public required string? Namespace { get; init; }
        public required List<MvcAttribute> Attributes { get; init; }
        public required List<MvcAttribute> AuthorizationAttributes { get; init; }
        public required string ControllerName { get; init; }
        public List<ActionModel> Actions { get; set; } = [];

        /// <summary>Settable because two same-named controllers share one service id and reuse the first service (issue #173).</summary>
        public required ServiceComponent Service { get; set; }
    }

    private sealed class ActionModel
    {
        /// <summary>The method that runs: the most derived member of the chain on this controller.</summary>
        public required IMethodSymbol Symbol { get; init; }

        /// <summary>The type that declares the running method; the endpoint names the derived controller beside it.</summary>
        public required INamedTypeSymbol DeclaringType { get; init; }

        public required string DeclaringTypeName { get; init; }
        public required string ActionName { get; init; }
        public required List<ActionRouteData> Routes { get; init; }
        public required List<MvcAttribute> Attributes { get; init; }
        public required List<MvcAttribute> AuthorizationAttributes { get; init; }
        public required List<ParameterBinding> Parameters { get; init; }

        /// <summary>Location and binding of the running method: (file, line, column) from the method's own syntax tree, never the controller's.</summary>
        public required (string FilePath, int Line, int Column) Location { get; init; }

        public required bool IsConventional { get; init; }
        public required List<string> ConventionalVerbs { get; init; }
    }

    private sealed record ActionRouteData(string HttpMethod, string? Template, bool Resolvable);

    private sealed record ParameterBinding(string Name, string? ExplicitBinding, string? TypeFullName, bool IsSimple, int Line, int Column);

    /// <summary>One attribute of a controller or action, read from the symbol: constants resolved once, syntax kept for what only a model can say.</summary>
    private sealed record MvcAttribute(string Name, List<string> Positional, Dictionary<string, string> Named, AttributeData Data, AttributeSyntax? Syntax, SemanticModel? Model)
    {
        public string? FirstPositional => Positional.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    /// <summary>
    ///     Builds the controller model, or returns null when the type is not a controller: a
    ///     base's [NonController] wins over every other signal (issue #142's M11), and a
    ///     controller is public, non-abstract, non-static, non-generic, named *Controller or
    ///     carrying an inherited [Controller] or deriving from ControllerBase/Controller.
    /// </summary>
    private ControllerModel? ControllerModelOf(FrameworkContext ctx, INamedTypeSymbol symbol, string? project, CandidateParts parts, RouteScope scope)
    {
        var chain = new List<INamedTypeSymbol>();
        for (var type = symbol; type is not null && type.SpecialType != SpecialType.System_Object && chain.Count < 16; type = type.BaseType)
        {
            chain.Add(type);
        }

        // The controller's own attributes are those written in this project: two same-named
        // controllers of different projects are one symbol to Roslyn, and the symbol's
        // attributes would give each the other's [Route], [Area], [ApiController],
        // [NonController], [Authorize] and [AllowAnonymous] (issue #173). Every part of one
        // partial controller in one project counts (issue #142), including a part that is no
        // candidate itself, such as the one carrying [NonController]. An attribute without
        // syntax (from metadata) belongs to every project. Bases keep their symbol's attributes.
        var ownAttributes = symbol.GetAttributes()
            .Where(attribute => attribute.ApplicationSyntaxReference is not { } reference ||
                                SafeFileRead.PathComparer.Equals(scope.ProjectOf(reference.SyntaxTree.FilePath), project))
            .Select(attribute => ReadAttribute(attribute, ctx))
            .ToList();
        var chainAttributes = ownAttributes
            .Concat(chain.Skip(1).SelectMany(type => type.GetAttributes()).Select(attribute => ReadAttribute(attribute, ctx)))
            .ToList();
        if (chainAttributes.Any(attribute => attribute.Name.Equals("NonController", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var hasControllerAttribute = chainAttributes.Any(attribute => attribute.Name.Equals("Controller", StringComparison.OrdinalIgnoreCase));
        var derivesFromControllerBase = ProviderHelpers.DerivesFromAny(symbol, "ControllerBase", "Controller");
        var typeName = symbol.Name;
        var namedController = typeName.EndsWith("Controller", StringComparison.OrdinalIgnoreCase) &&
                              !typeName.Equals("ControllerBase", StringComparison.Ordinal) &&
                              !typeName.EndsWith("ControllerBase", StringComparison.Ordinal);
        if (!namedController && !derivesFromControllerBase && !hasControllerAttribute)
        {
            return null;
        }

        if (symbol.TypeKind != TypeKind.Class || symbol.IsAbstract || symbol.IsStatic || symbol.Arity > 0)
        {
            return null;
        }

        var confidence = derivesFromControllerBase ? ConfidenceTiers.Semantic : parts.Confidence;

        // The nearest type of the chain that declares routes gives the class route, at any
        // depth (issue #142's matrix); [controller] still names the derived controller. An
        // empty template is a route to the root, not no route, so it is kept verbatim and
        // only an attribute with no template argument is skipped. The controller's own
        // routes come from the attributes of this project's parts (issue #173), positional or
        // named (`template:`), and through an alias of RouteAttribute.
        var ownRoutes = ownAttributes
            .Where(attribute => attribute.Name.Equals("Route", StringComparison.OrdinalIgnoreCase))
            .Select(attribute => attribute.Positional.FirstOrDefault() ?? UnboundRouteTemplate(ctx, attribute))
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var classRoutes = ownRoutes.Count > 0
            ? ownRoutes
            : chain.Skip(1)
                .Select(type => type.GetAttributes().Select(attribute => ReadAttribute(attribute, ctx)).Where(attribute => attribute.Name.Equals("Route", StringComparison.OrdinalIgnoreCase))
                    .Select(attribute => attribute.Positional.FirstOrDefault()).OfType<string>().ToList())
                .FirstOrDefault(routes => routes.Count > 0) ?? [];

        // Only [Area] (own or inherited) confers an area: a namespace shaped
        // MyApp.Areas.Admin.Controllers without the attribute gives none, as the fixture's
        // ground truth shows (issue #143's M16).
        var area = chainAttributes.Where(attribute => attribute.Name.Equals("Area", StringComparison.OrdinalIgnoreCase))
                      .Select(attribute => attribute.FirstPositional).OfType<string>().FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

        var controllerName = RouteTemplateResolver.ControllerName(typeName);
        // The global namespace renders alike for both languages (C# spells it
        // `<global namespace>` and Visual Basic `Global`), so a controller's service and
        // operation ids do not depend on its language.
        var containingNamespace = symbol.ContainingNamespace;
        var namespaceName = containingNamespace is { IsGlobalNamespace: true } ? "<global namespace>" : containingNamespace?.ToDisplayString();
        var serviceId = FrameworkIds.Service("aspnetcore-mvc", namespaceName, controllerName);
        var service = new ServiceComponent
        {
            Id = serviceId,
            Name = controllerName,
            Group = namespaceName,
            ServiceKind = ServiceKinds.Http,
            Direction = ServiceDirections.Inbound,
            Framework = "aspnetcore-mvc",
            FrameworkVersion = ctx.Detection["aspnetcore-mvc"]?.Version,
            Purl = ctx.Detection["aspnetcore-mvc"]?.Purl,
            Confidence = confidence,
            Location = CodeLocation.From(ctx.BasePath, parts.FilePath, parts.Line),
            Evidence = new AnalysisEvidence
            {
                Kind = AnalysisEvidenceKind.FrameworkModel,
                Description = confidence == ConfidenceTiers.Semantic
                    ? "Type derives from ControllerBase/Controller (symbol resolved)."
                    : hasControllerAttribute || chainAttributes.Any(attribute => attribute.Name.Equals("Controller", StringComparison.OrdinalIgnoreCase))
                        ? "Type carries [Controller] on itself or a base."
                        : "Type name ends in Controller (ASP.NET name-suffix rule; base type unresolved).",
                Confidence = confidence,
                FileName = Path.GetFileName(parts.FilePath),
                LineNumber = parts.Line
            }
        };

        var authorizationAttributes = chainAttributes
            .Where(attribute => InheritedAuthorizationAttributes.Any(name => attribute.Name.Contains(name, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        return new ControllerModel
        {
            Symbol = symbol,
            Project = project,
            FilePath = parts.FilePath,
            RawUrls = parts.RawUrls,
            Confidence = confidence,
            ApiModelAttribute = chainAttributes.Any(attribute => attribute.Name.Equals("ApiController", StringComparison.OrdinalIgnoreCase)),
            ClassRoutes = classRoutes,
            Area = area,
            Namespace = namespaceName,
            ControllerName = controllerName,
            Attributes = chainAttributes,
            AuthorizationAttributes = authorizationAttributes,
            Actions = [],
            Service = service
        };
    }

    /// <summary>
    ///     The template of a [Route] whose attribute class did not bind (an unrestored project):
    ///     Roslyn then gives no constructor arguments, so the first positional or the
    ///     <c>template:</c> argument is read from the syntax.
    /// </summary>
    private static string? UnboundRouteTemplate(FrameworkContext ctx, MvcAttribute attribute)
    {
        if (attribute.Data.AttributeClass is not { TypeKind: TypeKind.Error } ||
            attribute.Data.ApplicationSyntaxReference?.GetSyntax() is not AttributeSyntax syntax ||
            syntax.ArgumentList is not { } arguments)
        {
            return null;
        }

        var template = arguments.Arguments.FirstOrDefault(argument => argument.NameEquals is null &&
                                                                      (argument.NameColon is null || argument.NameColon.Name.Identifier.ValueText == "template"))?.Expression;
        return template is not null && ctx.GetSemanticModel(syntax.SyntaxTree) is { } model ? ConstantString(template, model) : null;
    }

    /// <summary>
    ///     Every action the controller exposes: the members of the type and of every base up to
    ///     ControllerBase, Controller or object, an override replacing its base and both members
    ///     of a `new` pair staying (issue #142's M1). Routing attributes come from the action
    ///     itself or from the root of its override chain, never from a middle override;
    ///     [NonAction], [ActionName], [Authorize] and [AllowAnonymous] are inherited from the
    ///     chain like ASP.NET reads them. The table is memoized per controller symbol for the
    ///     provider run (issue #142's M20): a flat equivalent of a deep chain re-reads the same
    ///     bases once per controller.
    /// </summary>
    private List<ActionModel> ActionsOf(FrameworkContext ctx, INamedTypeSymbol controller)
    {
        var table = _actionsByRun.GetValue(ctx, static _ => new System.Collections.Concurrent.ConcurrentDictionary<INamedTypeSymbol, List<ActionModel>>(SymbolEqualityComparer.Default));
        return table.TryGetValue(controller, out var actions)
            ? actions
            : table.GetOrAdd(controller, static (key, args) => args.self.BuildActions(args.ctx, key), (self: this, ctx));
    }

    // One table per run, held by the run's FrameworkContext: the provider instance is the
    // registry's process-wide singleton, so a table on the instance kept every scanned
    // compilation alive through its symbols (the MCP server scans many trees in one process,
    // and a methods run must release its compilations before the IL phase). Concurrent because
    // parallel scans of different trees share the provider instance.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<FrameworkContext, System.Collections.Concurrent.ConcurrentDictionary<INamedTypeSymbol, List<ActionModel>>> _actionsByRun = new();

    private List<ActionModel> BuildActions(FrameworkContext ctx, INamedTypeSymbol controller)
    {
        var actions = new List<ActionModel>();
        // An override replaces the base member it overrides (both members of a `new` pair stay:
        // hiding never enters an OverriddenMethod chain). The walk is most-derived first, so
        // marking each override's chain as replaced costs one pass (issue #142's M20).
        var replaced = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        for (var type = controller; type is not null && !IsFrameworkControllerBase(type) && type.SpecialType != SpecialType.System_Object; type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is not IMethodSymbol method || method.MethodKind != MethodKind.Ordinary || method.Name.StartsWith('<') || method.Name == ".ctor")
                {
                    continue;
                }

                if (replaced.Contains(method))
                {
                    continue;
                }

                if (BuildAction(ctx, controller, method) is { } action)
                {
                    actions.Add(action);
                }

                // Reflection lists only the most derived member of an override chain, so an
                // override replaces its bases whether or not it is an action itself: a
                // [NonAction] override hides the base action too.
                for (var overridden = method.OverriddenMethod; overridden is not null; overridden = overridden.OverriddenMethod)
                {
                    replaced.Add(overridden);
                }
            }
        }

        return actions;
    }

    /// <summary>ControllerBase, Controller and object: the walk stops there, their members are not actions.</summary>
    private static bool IsFrameworkControllerBase(INamedTypeSymbol type) =>
        type.SpecialType == SpecialType.System_Object ||
        (type.Name is "ControllerBase" or "Controller" && type.ContainingNamespace?.ToDisplayString() is "Microsoft.AspNetCore.Mvc" or "System.Web.Mvc" or "System.Web.Http");

    private ActionModel? BuildAction(FrameworkContext ctx, INamedTypeSymbol controller, IMethodSymbol method)
    {
        // DefaultApplicationModelProvider.IsAction: public instance non-generic methods, with
        // static helpers and generic methods rejected (issue #143's M9).
        if (method.DeclaredAccessibility != Accessibility.Public || method.IsStatic || method.Arity > 0)
        {
            return null;
        }

        var chain = new List<IMethodSymbol> { method };
        while (chain[^1].OverriddenMethod is { } overridden)
        {
            chain.Add(overridden);
            if (chain.Count > 16)
            {
                return null;
            }
        }

        // An override whose root is declared on System.Object (ToString, Equals,
        // GetHashCode) is not an action (issue #143's M15).
        if (chain[^1].ContainingType.SpecialType == SpecialType.System_Object)
        {
            return null;
        }

        // ASP.NET skips only the implementation of IDisposable.Dispose; a `new Dispose()` is
        // an action (issue #142's M13).
        if (IsDisposableDispose(controller, chain[^1], method))
        {
            return null;
        }

        var chainAttributes = chain.SelectMany(member => member.GetAttributes()).Select(attribute => ReadAttribute(attribute, ctx)).ToList();
        if (chainAttributes.Any(attribute => attribute.Name.Equals("NonAction", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        // ASP.NET reads route attributes from the action itself or from the root of its
        // override chain (GetBaseDefinition), never from a middle override: an override's own
        // routes replace the base-most declaration's, and an override without any inherits
        // the base-most declaration's.
        var ownRoutingAttributes = chain[0].GetAttributes().Select(attribute => ReadAttribute(attribute, ctx)).Where(IsRoutingAttribute).ToList();
        var routingAttributes = ownRoutingAttributes.Count > 0
            ? ownRoutingAttributes
            : chain[^1].GetAttributes().Select(attribute => ReadAttribute(attribute, ctx)).Where(IsRoutingAttribute).ToList();

        var actionName = chainAttributes.Where(attribute => attribute.Name.Equals("ActionName", StringComparison.OrdinalIgnoreCase))
            .Select(attribute => attribute.FirstPositional).OfType<string>().FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?? RouteTemplateResolver.ActionName(method.Name);

        // The running method is the most derived member; an inherited action is the base
        // method itself. Location and id follow the running method, so taint seeds and slices
        // stay on the code that runs (issue #142's M5).
        var running = chain[0];
        var location = LocationOf(ctx, running);
        // The metadata name keeps the arity marker: CrudController`1 for a generic base, the
        // way the ground truth's DeclaringType reads.
        var declaring = running.OriginalDefinition.ContainingType;

        var verbs = ActionVerbsData(routingAttributes);

        return new ActionModel
        {
            Symbol = running,
            DeclaringType = declaring,
            DeclaringTypeName = declaring.MetadataName,
            ActionName = actionName,
            Routes = verbs,
            Attributes = chainAttributes,
            AuthorizationAttributes = chainAttributes.Where(attribute => InheritedAuthorizationAttributes.Any(name => attribute.Name.Contains(name, StringComparison.OrdinalIgnoreCase))).ToList(),
            Parameters = ParametersOf(ctx, running),
            Location = location,
            IsConventional = verbs.All(route => route.Template is null),
            ConventionalVerbs = verbs.Where(route => route.Template is null).Select(route => route.HttpMethod).Distinct(StringComparer.Ordinal).ToList()
        };
    }

    /// <summary>Whether the parameterless Dispose of IDisposable is implemented on this controller's chain by this method.</summary>
    private static bool IsDisposableDispose(INamedTypeSymbol controller, IMethodSymbol root, IMethodSymbol method)
    {
        if (!method.Name.Equals("Dispose", StringComparison.Ordinal) || method.Parameters.Length != 0)
        {
            return false;
        }

        var disposable = controller.AllInterfaces.FirstOrDefault(interfaceType => interfaceType.SpecialType == SpecialType.System_IDisposable);
        if (disposable is null)
        {
            return false;
        }

        var disposeMember = disposable.GetMembers("Dispose").OfType<IMethodSymbol>().FirstOrDefault(member => member.Parameters.Length == 0);
        if (disposeMember is null)
        {
            return false;
        }

        // The method, or a method it overrides, implements the interface member.
        for (var candidate = method; candidate is not null; candidate = candidate.OverriddenMethod)
        {
            if (SymbolEqualityComparer.Default.Equals(candidate, controller.FindImplementationForInterfaceMember(disposeMember)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The attribute a symbol carries, with its constants resolved once and its syntax kept for the rare non-constant value.</summary>
    private MvcAttribute ReadAttribute(AttributeData data, FrameworkContext ctx)
    {
        var name = ProviderHelpers.NormalizeAttributeName(data.AttributeClass?.Name ?? string.Empty);
        var positional = new List<string>();
        var named = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var argument in data.ConstructorArguments)
        {
            CollectValue(argument, positional);
        }

        foreach (var pair in data.NamedArguments)
        {
            var values = new List<string>();
            CollectValue(pair.Value, values);
            if (values.Any(value => value is not null))
            {
                named[pair.Key] = string.Join(",", values.Where(value => value is not null));
            }
        }

        AttributeSyntax? syntax = null;
        SemanticModel? model = null;
        if (positional.Any(value => value is null) || named.Values.Any(value => value is null))
        {
            // A non-constant argument (a field reference, an interpolated string): read it from
            // its own syntax tree, wherever the attribute is written (issue #142's M4 hazard).
            var reference = data.ApplicationSyntaxReference;
            if (reference?.GetSyntax() is AttributeSyntax attributeSyntax)
            {
                syntax = attributeSyntax;
                var tree = attributeSyntax.SyntaxTree;
                model = tree is Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree
                    ? ctx.GetSemanticModel(tree)
                    : null;
                if (model is not null)
                {
                    var resolved = ProviderHelpers.AttributeArgumentText(attributeSyntax, model);
                    if (resolved is not null && positional.Any(value => value is null))
                    {
                        positional = positional.Select(value => value ?? resolved).Where(value => value is not null).ToList()!;
                    }
                }
            }
            else if (reference?.GetSyntax() is Microsoft.CodeAnalysis.VisualBasic.Syntax.AttributeSyntax vbAttribute &&
                     ctx.GetSemanticModel(vbAttribute.SyntaxTree) is { } vbModel)
            {
                // The Visual Basic counterpart (issue #170): the same first-positional fallback,
                // read from VB's attribute syntax.
                var resolved = ProviderHelpers.VisualBasicAttributeArgumentText(vbAttribute, vbModel);
                if (resolved is not null && positional.Any(value => value is null))
                {
                    positional = positional.Select(value => value ?? resolved).Where(value => value is not null).ToList()!;
                }
            }
        }

        // The named arguments an attribute's data does not carry: an attribute class that did
        // not bind reports none at all, because a named argument needs the property the
        // compilation never resolved, while Visual Basic still evaluates its constants (the
        // constructor arguments arrive, the Route:=/Name:= assignments do not). The report's
        // AcceptVerbs("GET", "POST", Route:="accept") then loses its template (issue #161).
        // Read the Name:= assignments of the attribute's own syntax when no value arrived,
        // on Visual Basic attributes only, the syntax the read can make sense of.
        if (named.Count == 0 &&
            data.ApplicationSyntaxReference?.SyntaxTree is Microsoft.CodeAnalysis.VisualBasic.VisualBasicSyntaxTree &&
            data.ApplicationSyntaxReference.GetSyntax() is Microsoft.CodeAnalysis.VisualBasic.Syntax.AttributeSyntax unboundAttribute &&
            ctx.GetSemanticModel(unboundAttribute.SyntaxTree) is { } unboundModel)
        {
            foreach (var candidate in unboundAttribute.ArgumentList?.Arguments ?? default)
            {
                if (candidate is not Microsoft.CodeAnalysis.VisualBasic.Syntax.SimpleArgumentSyntax argument ||
                    argument.NameColonEquals?.Name.Identifier.ValueText is not { } writtenName ||
                    // A Nothing literal is a null value, no value at all, the way CollectValue
                    // drops nulls on the data path; ASP.NET reads the argument as unset.
                    argument.Expression.RawKind == (int)Microsoft.CodeAnalysis.VisualBasic.SyntaxKind.NothingLiteralExpression)
                {
                    continue;
                }

                // Visual Basic spellings are case-insensitive and the readers look up exact
                // casings: key the entry as the property every consumer queries, and keep the
                // text as written when it names nothing known (issue #161).
                var argumentName = KnownNamedArguments.FirstOrDefault(known => known.Equals(writtenName, StringComparison.OrdinalIgnoreCase)) ?? writtenName;
                if (ProviderHelpers.VisualBasicArgumentText(argument.Expression, unboundModel) is { } text)
                {
                    named[argumentName] = text;
                }
            }
        }

        return new MvcAttribute(name, positional.Where(value => value is not null).ToList()!, named, data, syntax, model);

        static void CollectValue(TypedConstant constant, List<string> into)
        {
            switch (constant.Kind)
            {
                case TypedConstantKind.Array:
                    foreach (var element in constant.Values)
                    {
                        CollectValue(element, into);
                    }

                    break;
                case TypedConstantKind.Primitive when constant.Value is string value:
                    into.Add(value);
                    break;
                case TypedConstantKind.Primitive when constant.Value is not null:
                    into.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{constant.Value}"));
                    break;
                case TypedConstantKind.Enum when constant.Value is not null:
                    into.Add(constant.Value.ToString() ?? string.Empty);
                    break;
                default:
                    into.Add(null!);
                    break;
            }
        }
    }

    private static bool IsRoutingAttribute(MvcAttribute attribute) =>
        attribute.Name.Equals("Route", StringComparison.OrdinalIgnoreCase) ||
        VerbAttributes.ContainsKey(attribute.Name) ||
        attribute.Name.Equals("AcceptVerbs", StringComparison.OrdinalIgnoreCase);

    /// <summary>The routing attributes of one action, grouped the way DefaultApplicationModelProvider groups them.</summary>
    private static List<ActionRouteData> ActionVerbsData(List<MvcAttribute> attributes)
    {
        var routingAttributes = attributes
            .Select(RoutingAttributeDataOf)
            .OfType<RoutingAttributeData>()
            .ToList();
        // The grouping DefaultApplicationModelProvider's CreateSelectors makes: a bare
        // templateless verb constrains a templated [Route] on the same action (which is ANY
        // without one) and is absorbed by it; beside a templated verb attribute, or carrying a
        // Name or an Order, it is its own selector under the class or conventional route.
        var hasTemplatedRoute = routingAttributes.Any(routing => !routing.IsTemplateless && routing.Kind == RoutingAttributeKind.Route);
        var constraining = routingAttributes
            .Where(routing => routing.IsTemplateless)
            .SelectMany(routing => routing.HttpMethods)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var verbs = new List<ActionRouteData>();
        foreach (var routing in routingAttributes)
        {
            if (routing.IsTemplateless)
            {
                if (!hasTemplatedRoute && routing.Kind == RoutingAttributeKind.HttpMethod)
                {
                    verbs.AddRange(routing.HttpMethods.DefaultIfEmpty("ANY").Select(verb => new ActionRouteData(verb, null, routing.Resolvable)));
                }
            }
            else
            {
                var routeVerbs = routing.Kind == RoutingAttributeKind.HttpMethod ? routing.HttpMethods : constraining;
                verbs.AddRange(routeVerbs.DefaultIfEmpty("ANY").Select(verb => new ActionRouteData(verb, routing.Template, routing.Resolvable)));
            }
        }

        return verbs;
    }

    private static RoutingAttributeData? RoutingAttributeDataOf(MvcAttribute attribute)
    {
        if (VerbAttributes.TryGetValue(attribute.Name, out var verb))
        {
            var template = TemplateDataOf(attribute, 0);
            // A bare verb attribute without a template constrains the accompanying [Route]'s
            // template; one carrying a Name or an Order stands apart, as its own selector under
            // the class route (ASP.NET groups them that way, and the pinned tests agree).
            return new RoutingAttributeData(RoutingAttributeKind.HttpMethod, [verb], template.Text, template.Resolvable,
                template.Text is null && !attribute.Named.ContainsKey("Name") && !attribute.Named.ContainsKey("Order"));
        }

        if (attribute.Name.Equals("AcceptVerbs", StringComparison.OrdinalIgnoreCase))
        {
            var acceptedVerbs = attribute.Positional.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.ToUpperInvariant()).ToList();
            var route = attribute.Named.TryGetValue("Route", out var routeText) && routeText.Length > 0 ? routeText : null;
            return new RoutingAttributeData(RoutingAttributeKind.HttpMethod, acceptedVerbs, route, route is not null, route is null);
        }

        if (attribute.Name.Equals("Route", StringComparison.OrdinalIgnoreCase))
        {
            var template = TemplateDataOf(attribute, 0);
            return new RoutingAttributeData(RoutingAttributeKind.Route, [], template.Text, template.Resolvable, false);
        }

        return null;
    }

    private enum RoutingAttributeKind
    {
        HttpMethod,
        Route
    }

    private sealed record RoutingAttributeData(RoutingAttributeKind Kind, IReadOnlyList<string> HttpMethods, string? Template, bool Resolvable, bool IsTemplateless);

    private static (string? Text, bool Resolvable) TemplateDataOf(MvcAttribute attribute, int argumentIndex)
    {
        if (attribute.Positional.Count > argumentIndex)
        {
            return (attribute.Positional[argumentIndex], true);
        }

        if (attribute.Syntax is { } syntax && attribute.Model is { } model)
        {
            var text = ProviderHelpers.AttributeArgumentText(syntax, model, argumentIndex);
            return text is null ? (syntax.ArgumentList?.Arguments.Where(candidate => candidate.NameEquals is null).ElementAtOrDefault(argumentIndex)?.Expression.ToString(), false) : (text, true);
        }

        return (null, true);
    }

    /// <summary>The parameters of a method with their binding source inputs, read once per action.</summary>
    private List<ParameterBinding> ParametersOf(FrameworkContext ctx, IMethodSymbol method)
    {
        var bindings = new List<ParameterBinding>();
        var header = DeclaredHeaderOf(method.DeclaringSyntaxReferences.FirstOrDefault());
        var parameters = header is MethodDeclarationSyntax declaration ? (SeparatedSyntaxList<ParameterSyntax>?)declaration.ParameterList.Parameters : null;
        var model = parameters is not null && parameters.Value.Any() ? ctx.GetSemanticModel(parameters.Value.First().SyntaxTree) : null;
        var parameterList = parameters ?? default;
        // A Visual Basic method declares its parameters on the Sub/Function statement of its
        // block, its header; the read mirrors the C# one, the attributes on each parameter
        // included (issue #170).
        var vbParameters = header switch
        {
            Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodStatementSyntax vbStatement =>
                (Microsoft.CodeAnalysis.SeparatedSyntaxList<Microsoft.CodeAnalysis.VisualBasic.Syntax.ParameterSyntax>?)vbStatement.ParameterList.Parameters,
            _ => null
        };
        var vbParameterList = vbParameters ?? default;
        foreach (var parameter in method.Parameters)
        {
            var syntax = parameterList.FirstOrDefault(candidate => candidate.Identifier.Text == parameter.Name);
            var vbSyntax = vbParameterList.FirstOrDefault(candidate => candidate.Identifier.Identifier.Text == parameter.Name);
            // The parameter's attributes by their normalized names, in the syntax its method
            // declares them; the binding source is decided from the names alone.
            var attributeNames = syntax is not null
                ? ProviderHelpers.AttributesOf(syntax.AttributeLists).Select(ProviderHelpers.NormalizeAttributeName).ToList()
                : vbSyntax is not null
                    ? vbSyntax.AttributeLists.SelectMany(list => list.Attributes).Select(attribute => ProviderHelpers.NormalizeAttributeName(attribute.Name.ToString())).ToList()
                    : null;
            var typeName = parameter.Type.ToDisplayString();
            var lineSpan = ((SyntaxNode?)syntax ?? vbSyntax)?.GetLocation().GetLineSpan().StartLinePosition;
            bindings.Add(new ParameterBinding(
                parameter.Name,
                attributeNames is null ? null : ExplicitBindingSourceOf(attributeNames),
                typeName,
                IsSimpleType(TrimNullable(typeName)),
                (lineSpan?.Line ?? 0) + 1,
                (lineSpan?.Character ?? 0) + 1));
        }

        return bindings;
    }

    /// <summary>
    ///     The binding source a parameter's attributes name explicitly, decided from their
    ///     normalized names (<see cref="ProviderHelpers.NormalizeAttributeName(string)" />), so a
    ///     C# and a Visual Basic parameter go through one decision. Null leaves the source to
    ///     <see cref="BindingSourceOf(ParameterBinding, IReadOnlyList{string})" />.
    /// </summary>
    private static string? ExplicitBindingSourceOf(List<string> attributeNames)
    {
        if (attributeNames.Any(name => UnboundParameterAttributes.Contains(name, StringComparer.OrdinalIgnoreCase)))
        {
            return "none";
        }

        foreach (var (attributeName, source) in BindingSourceAttributes)
        {
            if (attributeNames.Contains(attributeName, StringComparer.OrdinalIgnoreCase))
            {
                return source;
            }
        }

        return null;
    }

    /// <summary>
    ///     The syntax node a method's declaration is read from: the C# method declaration, or
    ///     for Visual Basic the Sub/Function statement that opens its block and carries its
    ///     parameters and its location (issue #170). Null for a method the tree declares in
    ///     neither language.
    /// </summary>
    private static SyntaxNode? DeclaredHeaderOf(SyntaxReference? reference) => reference?.GetSyntax() switch
    {
        MethodDeclarationSyntax declaration => declaration,
        Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodBlockSyntax vbBlock => vbBlock.SubOrFunctionStatement,
        Microsoft.CodeAnalysis.VisualBasic.Syntax.MethodStatementSyntax vbStatement => vbStatement,
        _ => null
    };

    private (string FilePath, int Line, int Column) LocationOf(FrameworkContext ctx, IMethodSymbol method)
    {
        if (DeclaredHeaderOf(method.DeclaringSyntaxReferences.FirstOrDefault()) is not { } node)
        {
            return (string.Empty, 0, 0);
        }

        var lineSpan = node.GetLocation().GetLineSpan().StartLinePosition;
        return (node.SyntaxTree.FilePath, lineSpan.Line + 1, lineSpan.Character + 1);
    }

    private void AnalyzeController(FrameworkContext ctx, FrameworkResults results, ControllerModel controller, List<ConventionalPattern> conventionalPatterns, RouteScope scope, RunState run)
    {
        var service = controller.Service;
        foreach (var action in ActionsOf(ctx, controller.Symbol))
        {
            // A member the controller symbol declares belongs to the project whose parts this
            // model holds; two same-named controllers of different projects keep their own
            // actions apart (issue #173). A member inherited from a base type belongs to every
            // controller of the symbol.
            if (controller.Project is not null &&
                SymbolEqualityComparer.Default.Equals(action.Symbol.ContainingType, controller.Symbol) &&
                !action.Symbol.DeclaringSyntaxReferences.Any(reference => SafeFileRead.PathComparer.Equals(scope.ProjectOf(reference.SyntaxTree.FilePath), controller.Project)))
            {
                continue;
            }

            // Per-action routing, the way DefaultApplicationModelProvider decides it (issue
            // #143's M7): an action is attribute-routed when the controller carries a class
            // [Route] or any of its routing attributes carries a template, and conventional
            // otherwise. [ApiController] excludes its controller from conventional routing.
            var hasTemplates = action.Routes.Any(route => route.Template is not null);
            if (controller.ClassRoutes.Count > 0 || hasTemplates)
            {
                EmitAttributeEndpoints(ctx, results, controller, action, service, run);
            }
            else if (!controller.ApiModelAttribute)
            {
                EmitConventionalEndpoints(ctx, results, controller, action, service, conventionalPatterns, run);
            }
        }
    }

    /// <summary>
    ///     The attribute endpoints of one action: one per (class route prefix, action template)
    ///     pair, and one per class route alone when the action carries no template of its own,
    ///     with the action's verbs (issue #142's M1, M12). A template that starts with a slash is
    ///     absolute and ignores the class route, the way ASP.NET composes them.
    /// </summary>
    private void EmitAttributeEndpoints(FrameworkContext ctx, FrameworkResults results, ControllerModel controller, ActionModel action, ServiceComponent service, RunState run)
    {
        foreach (var routeGroup in action.Routes.Where(route => route.Template is not null).GroupBy(route => route.Template))
        {
            var template = routeGroup.Key!;
            var verbs = routeGroup.Select(route => route.HttpMethod).Distinct(StringComparer.Ordinal).ToList();
            var prefixes = template.StartsWith("/", StringComparison.Ordinal) || template.StartsWith("~/", StringComparison.Ordinal)
                ? [string.Empty]
                : controller.ClassRoutes.Count > 0 ? controller.ClassRoutes : [string.Empty];
            foreach (var prefix in prefixes)
            {
                foreach (var verb in verbs)
                {
                    EmitEndpoint(ctx, results, controller, action, service, verb, prefix, template, "Attribute", run);
                }
            }
        }

        // The templateless selectors stand beside the templated ones under the class route,
        // with the verbs of the templateless group, or ANY when the action carries no verb
        // attribute at all. Without a class route there is no prefix to carry them: the action
        // is attribute-routed through its templated selectors alone, and a templateless one
        // would invent a route ASP.NET never maps.
        if (controller.ClassRoutes.Count == 0)
        {
            return;
        }

        var templateless = action.Routes.Where(route => route.Template is null).Select(route => route.HttpMethod).Distinct(StringComparer.Ordinal).ToList();
        // No routing attribute at all means every verb; some templateless selectors mean
        // exactly their verbs.
        if (action.Routes.Count == 0)
        {
            templateless = ["ANY"];
        }

        foreach (var prefix in controller.ClassRoutes)
        {
            foreach (var verb in templateless)
            {
                EmitEndpoint(ctx, results, controller, action, service, verb, prefix, string.Empty, "Attribute", run);
            }
        }
    }

    /// <summary>
    ///     The conventional endpoints of one action: one per mapped pattern the action's route
    ///     values satisfy (issue #143's M16), decided by
    ///     <see cref="RouteTemplateResolver.ConventionalRouteAccepts" />, the rule the
    ///     assembly-only pass applies too.
    /// </summary>
    private void EmitConventionalEndpoints(FrameworkContext ctx, FrameworkResults results, ControllerModel controller, ActionModel action, ServiceComponent service, List<ConventionalPattern> conventionalPatterns, RunState run)
    {
        if (conventionalPatterns.Count == 0)
        {
            return;
        }

        foreach (var pattern in conventionalPatterns)
        {
            if (run.ConventionalEmitted >= ctx.MaxConventionalRoutes)
            {
                if (!run.ConventionalCapReported)
                {
                    run.ConventionalCapReported = true;
                    ctx.Diagnostics.Add(new FrameworkDiagnostic("aspnetcore-mvc", $"Conventional route expansion was capped at {ctx.MaxConventionalRoutes} endpoints (configure with --max-conventional-routes)."));
                }

                return;
            }

            if (!RouteTemplateResolver.ConventionalRouteAccepts(pattern.Pattern, pattern.Defaults, controller.ControllerName, action.ActionName, controller.Area, run.AreaIsRequiredValue))
            {
                continue;
            }

            var resolved = RouteTemplateResolver.ExpandConventional(pattern.Pattern, controller.ControllerName, action.ActionName, controller.Area);
            if (resolved?.Path is null)
            {
                continue;
            }

            foreach (var verb in action.ConventionalVerbs.DefaultIfEmpty("ANY").Distinct(StringComparer.Ordinal))
            {
                if (run.ConventionalEmitted >= ctx.MaxConventionalRoutes)
                {
                    if (!run.ConventionalCapReported)
                    {
                        run.ConventionalCapReported = true;
                        ctx.Diagnostics.Add(new FrameworkDiagnostic("aspnetcore-mvc", $"Conventional route expansion was capped at {ctx.MaxConventionalRoutes} endpoints (configure with --max-conventional-routes)."));
                    }

                    return;
                }

                run.ConventionalEmitted++;
                EmitEndpoint(ctx, results, controller, action, service, verb, null, null, "Conventional", run, resolved, pattern.Pattern, pattern.Ordinal);
            }
        }
    }

    /// <summary>What one emission routes: the controller, the action, the verb, and the routing kind and conventional pattern it came from.</summary>
    private sealed record Emission(ControllerModel Controller, ActionModel Action, ServiceComponent Service, string HttpMethod, string RoutingKind, ResolvedRouteTemplate? Conventional, string? ConventionalPattern)
    {
        /// <summary>The template the row names: the conventional pattern, or the combined attribute template.</summary>
        public string? RouteTemplate(string verbatim) => Conventional is null ? verbatim : ConventionalPattern;

        /// <summary>The file of the running method, or the controller's when the method has no syntax.</summary>
        public string File => Action.Location.FilePath is { Length: > 0 } path ? path : Controller.FilePath;
    }

    /// <summary>
    ///     One endpoint row, its operation, its entry point and its taint seeds, shared by the
    ///     attribute and conventional emissions. Location and the method id follow the running
    ///     method (the base's member for an inherited action), so slices and seeds stay on the
    ///     code that runs (issue #142's M5, M4).
    /// </summary>
    private void EmitEndpoint(
        FrameworkContext ctx,
        FrameworkResults results,
        ControllerModel controller,
        ActionModel action,
        ServiceComponent service,
        string httpMethod,
        string? classRoute,
        string? actionTemplate,
        string routingKind,
        RunState run,
        ResolvedRouteTemplate? conventional = null,
        string? conventionalPattern = null,
        int registrationOrdinal = 0)
    {
        var emission = new Emission(controller, action, service, httpMethod, routingKind, conventional, conventionalPattern);
        var (resolved, verbatim) = ResolveRoute(emission, classRoute, actionTemplate);
        var methodId = Depscan.Dosai.FormatMethodSignature(action.Symbol.OriginalDefinition);
        var apiVersions = EffectiveApiVersions(controller.Attributes, action.Attributes);
        var versionParameter = resolved.Parameters.FirstOrDefault(parameter => parameter.Constraints.Any(constraint => constraint.Equals("apiVersion", StringComparison.OrdinalIgnoreCase)));

        foreach (var (apiVersion, expanded) in ApiVersionExpansions(resolved, versionParameter, apiVersions))
        {
            var declaredVersion = apiVersion ?? (apiVersions.Count == 1 ? apiVersions[0] : null);
            var operationId = FrameworkIds.Operation(service.Id, httpMethod, expanded.Path, action.ActionName);
            // Two conventional patterns can expand one method to the same verb and path; that
            // is one row. The same registration made twice by one app is two endpoints, the
            // way ASP.NET maps it, so the row carries the registration's ordinal among its
            // project's identical registrations, and two same-named controllers of two apps
            // are each mapped by their own app, so the row carries the controller's project
            // too (issue #173). Overloads on one path are
            // separate methods and keep their own rows and entry points, as ASP.NET maps one
            // endpoint per method, so a later one takes its parameter list into the id.
            if (conventional is not null && !run.ConventionalRows.Add((operationId, methodId, controller.Project ?? string.Empty, registrationOrdinal)))
            {
                continue;
            }

            operationId = FrameworkIds.UniqueOperation(run.OperationIds, operationId, ":" + action.Symbol.Name, methodId);
            var endpoint = BuildEndpoint(ctx, emission, expanded, verbatim, operationId, apiVersion, declaredVersion);
            results.ApiEndpoints.Add(endpoint);

            var operation = BuildOperation(ctx, emission, endpoint, expanded, verbatim, operationId, methodId, declaredVersion);
            service.Operations.Add(operation);
            AddEndpointPath(service, expanded.Path, run);
            // ASP.NET parses a missing minor as 0, so [ApiVersion("1.0")] matches both the "1.0"
            // and "1" URL segments: capture both spellings in the endpoints array.
            if (apiVersion is not null && versionParameter is not null && CompactApiVersion(apiVersion) is { } aliasVersion)
            {
                AddEndpointPath(service, RouteTemplateResolver.SubstituteParameter(resolved, versionParameter.Name, aliasVersion).Path, run);
            }

            AggregateAuthorization(service, operation, endpoint, methodId, run);
            results.EntryPoints.Add(EntryPointOf(emission, endpoint, expanded, verbatim, operationId, methodId));
            AddTaintSeeds(results, endpoint, action, controller);
        }
    }

    /// <summary>The resolved route of one emission and the verbatim template it came from.</summary>
    private static (ResolvedRouteTemplate Resolved, string Verbatim) ResolveRoute(Emission emission, string? classRoute, string? actionTemplate)
    {
        if (emission.Conventional is { } conventional)
        {
            // One path form for both routing kinds: the expansion's template re-resolves
            // through the shared parser, so a conventional path carries bare parameter names
            // like an attribute path does while RouteParameters keeps the constraints.
            return (RouteTemplateResolver.Resolve(conventional.NormalizedTemplate), emission.ConventionalPattern ?? string.Empty);
        }

        var tokens = new RouteTokenValues
        {
            Controller = emission.Controller.ControllerName,
            Action = emission.Action.ActionName,
            Area = emission.Controller.Area
        };
        var verbatim = RouteTemplateResolver.Combine(classRoute, actionTemplate);
        var route = emission.Action.Routes.FirstOrDefault(candidate => candidate.Template == actionTemplate);
        var resolved = route is null || route.Resolvable
            ? RouteTemplateResolver.Resolve(verbatim, tokens)
            : new ResolvedRouteTemplate { NormalizedTemplate = verbatim };
        return (resolved, verbatim);
    }

    /// <summary>
    ///     "{version:apiVersion}" has a statically known value domain: one concrete route per
    ///     declared API version instead of the constraint inside the path, or the route alone.
    /// </summary>
    private static List<(string? ApiVersion, ResolvedRouteTemplate Template)> ApiVersionExpansions(ResolvedRouteTemplate resolved, RouteParameter? versionParameter, List<string> apiVersions) =>
        versionParameter is not null && apiVersions.Count > 0
            ? apiVersions.Select(version => ((string?)version, RouteTemplateResolver.SubstituteParameter(resolved, versionParameter.Name, version))).ToList()
            : [((string?)null, resolved)];

    /// <summary>The endpoint row of one emission, with its authorization, route parameters and content types applied.</summary>
    private static ApiEndpoint BuildEndpoint(FrameworkContext ctx, Emission emission, ResolvedRouteTemplate expanded, string verbatim, string operationId, string? apiVersion, string? declaredVersion)
    {
        var (controller, action) = (emission.Controller, emission.Action);
        var endpointConfidence = expanded.Path is null ? "low" : emission.Conventional is not null ? ConfidenceTiers.Syntactic : controller.Confidence;
        var file = emission.File;
        var endpoint = new ApiEndpoint
        {
            Path = expanded.Path,
            FilePath = CodeLocation.From(ctx.BasePath, file).Path,
            FileName = Path.GetFileName(file),
            Namespace = controller.Namespace,
            ClassName = controller.Symbol.Name,
            DeclaringType = action.DeclaringTypeName,
            MethodName = action.Symbol.Name,
            HttpMethod = emission.HttpMethod,
            Route = emission.RouteTemplate(verbatim),
            EndpointKind = emission.RoutingKind,
            RoutingKind = emission.RoutingKind,
            Framework = "aspnetcore-mvc",
            ServiceId = emission.Service.Id,
            OperationId = operationId,
            ApiVersion = declaredVersion,
            Confidence = endpointConfidence,
            LineNumber = action.Location.Line,
            ColumnNumber = action.Location.Column,
            RawUrls = controller.RawUrls,
            Evidence = new AnalysisEvidence
            {
                Kind = AnalysisEvidenceKind.FrameworkModel,
                Source = "aspnetcore-mvc",
                Description = emission.Conventional is not null
                    ? $"Expanded conventional route pattern '{emission.ConventionalPattern}'."
                    : expanded.Path is null
                        ? "Route template could not be resolved to a path."
                        : apiVersion is null ? $"Attribute-routed controller action (declared by {action.DeclaringTypeName})." : $"Attribute-routed controller action (API version {apiVersion}).",
                Confidence = endpointConfidence,
                FileName = Path.GetFileName(file),
                LineNumber = action.Location.Line,
                ColumnNumber = action.Location.Column
            }
        };
        ApplyAuthorization(controller, action, endpoint);
        if (emission.Conventional is null)
        {
            BindRouteParameters(endpoint, expanded.Parameters, action);
        }
        else
        {
            endpoint.RouteParameters = expanded.Parameters;
        }

        ApplyContentTypesAndVersion(endpoint, controller.Attributes, action.Attributes);
        return endpoint;
    }

    /// <summary>The service operation of one endpoint row, with the request and response data classified onto the service when asked for.</summary>
    private static ServiceOperation BuildOperation(FrameworkContext ctx, Emission emission, ApiEndpoint endpoint, ResolvedRouteTemplate expanded, string verbatim, string operationId, string methodId, string? declaredVersion)
    {
        var (action, service) = (emission.Action, emission.Service);
        var methodSymbol = action.Symbol;
        var operation = new ServiceOperation
        {
            Id = operationId,
            Name = action.ActionName,
            HttpMethod = emission.HttpMethod,
            Path = expanded.Path,
            RouteTemplate = emission.RouteTemplate(verbatim),
            RouteParameters = endpoint.RouteParameters,
            RequestType = RequestTypeOf(methodSymbol),
            ResponseType = methodSymbol.ReturnType?.ToDisplayString(),
            ContentTypes = endpoint.ContentTypes,
            MethodId = methodId,
            Authenticated = endpoint.AllowAnonymous ? false : endpoint.AuthorizationRequired,
            Confidence = endpoint.Confidence,
            Location = CodeLocation.From(ctx.BasePath, emission.File, action.Location.Line, action.Location.Column)
        };
        if (!string.IsNullOrWhiteSpace(declaredVersion))
        {
            operation.Properties["apiVersion"] = declaredVersion;
        }

        if (ctx.ClassifyData)
        {
            // Classify request/response DTOs from their members; every non-unknown
            // classification names the triggering member (auditable).
            var requestSymbol = methodSymbol.Parameters.FirstOrDefault(parameter => parameter.Type is { SpecialType: SpecialType.None, TypeKind: not TypeKind.Error } && !parameter.Type.Name.Contains("CancellationToken", StringComparison.Ordinal))?.Type;
            if (requestSymbol is not null)
            {
                service.Data.AddRange(DataClassifier.Describe(requestSymbol, ServiceDirections.Inbound, service.Id, "inbound"));
            }

            if (methodSymbol.ReturnType is { SpecialType: SpecialType.None, TypeKind: not TypeKind.Error })
            {
                service.Data.AddRange(DataClassifier.Describe(methodSymbol.ReturnType, ServiceDirections.Outbound, service.Id, "outbound"));
            }
        }

        return operation;
    }

    /// <summary>
    ///     Authorization is aggregated across the controller's actions, never assigned from
    ///     whichever action happened to be visited last. A single [AllowAnonymous] action on an
    ///     [Authorize]d controller makes the controller anonymously reachable, that is the fact
    ///     a reviewer needs, while "authenticated" may only be claimed when every action
    ///     requires authorization. The aggregates are kept beside the service (issue #142's
    ///     M20): an Any/All over the operation list per endpoint made one controller with
    ///     24,000 actions quadratic.
    /// </summary>
    private static void AggregateAuthorization(ServiceComponent service, ServiceOperation operation, ApiEndpoint endpoint, string methodId, RunState run)
    {
        foreach (var scheme in endpoint.AuthenticationSchemes) ProviderHelpers.AddDistinct(service.AuthenticationSchemes, scheme);
        foreach (var policy in endpoint.AuthorizationPolicies) ProviderHelpers.AddDistinct(service.AuthorizationPolicies, policy);
        foreach (var role in endpoint.Roles) ProviderHelpers.AddDistinct(service.Roles, role);

        var state = run.Services[service.Id];
        state.MethodIds.Add(methodId);
        service.MethodIds.Add(methodId);
        state.Count++;
        if (operation.Authenticated == true)
        {
            state.AuthenticatedCount++;
        }
        else if (operation.Authenticated == false)
        {
            state.AnyAnonymous = true;
        }

        service.AllowAnonymous = state.AnyAnonymous ? true : null;
        service.Authenticated = state.AnyAnonymous
            ? false
            : state.AuthenticatedCount == state.Count ? true : null;
        service.TrustZone = state.AnyAnonymous
            ? TrustZones.Public
            : service.Authenticated == true ? TrustZones.Authenticated : TrustZones.Unknown;
    }

    /// <summary>The entry point of one endpoint row, named by its operation id.</summary>
    private static EntryPoint EntryPointOf(Emission emission, ApiEndpoint endpoint, ResolvedRouteTemplate expanded, string verbatim, string operationId, string methodId) =>
        new()
        {
            Id = $"ep:{operationId}",
            Kind = "HttpController",
            MethodId = methodId,
            MethodName = emission.Action.Symbol.Name,
            ClassName = emission.Controller.Symbol.Name,
            Namespace = emission.Controller.Namespace,
            FileName = endpoint.FileName,
            Path = endpoint.FilePath,
            LineNumber = endpoint.LineNumber,
            ColumnNumber = endpoint.ColumnNumber,
            HttpMethod = emission.HttpMethod,
            Route = expanded.Path ?? verbatim,
            AuthorizationRequired = endpoint.AuthorizationRequired,
            AuthorizationPolicies = endpoint.AuthorizationPolicies,
            Roles = endpoint.Roles,
            AllowAnonymous = endpoint.AllowAnonymous,
            AuthenticationSchemes = endpoint.AuthenticationSchemes,
            RequiredClaims = endpoint.RequiredClaims,
            RequiredScopes = endpoint.RequiredScopes,
            CorsPolicies = endpoint.CorsPolicies,
            AntiForgeryRequired = endpoint.AntiForgeryRequired,
            RawUrls = endpoint.RawUrls
        };

    /// <summary>
    ///     One taint seed per action parameter and per route the action is exposed at: the seed
    ///     names the running method's own file and signature, so an inherited action's body in
    ///     the base's file is found where it lives, and one method exposed at several routes
    ///     gives one seed per route (issue #142's M5).
    /// </summary>
    private void AddTaintSeeds(FrameworkResults results, ApiEndpoint endpoint, ActionModel action, ControllerModel controller)
    {
        var file = action.Location.FilePath is { Length: > 0 } path ? path : controller.FilePath;
        var methodId = Depscan.Dosai.FormatMethodSignature(action.Symbol.OriginalDefinition);
        var routeParameterNames = endpoint.RouteParameters.Select(parameter => parameter.Name).ToList();
        foreach (var parameter in action.Parameters)
        {
            var binding = BindingSourceOf(parameter, routeParameterNames);
            if (binding is null)
            {
                continue; // DI-injected services are not attacker-controlled
            }

            results.TaintSeeds.Add(new FrameworkTaintSeed
            {
                MethodName = action.Symbol.Name,
                ParameterName = parameter.Name,
                ClassName = controller.Symbol.Name,
                Namespace = controller.Namespace,
                FileName = Path.GetFileName(file),
                MethodSignature = methodId,
                LineNumber = parameter.Line > 0 ? parameter.Line : action.Location.Line,
                BindingSource = binding,
                TaintKind = binding == "http-body" ? "deserialization" : "http",
                FrameworkId = "aspnetcore-mvc",
                EndpointPath = endpoint.Path ?? endpoint.Route ?? string.Empty,
                Confidence = action.Location.FilePath is { Length: > 0 } ? ConfidenceTiers.Semantic : ConfidenceTiers.Syntactic
            });
        }
    }

    /// <summary>Binding source per ASP.NET rules: explicit attribute, route-template match, or body for complex types.</summary>
    private static string? BindingSourceOf(ParameterBinding parameter, IReadOnlyList<string> routeParameterNames)
    {
        if (parameter.ExplicitBinding is { } explicitBinding)
        {
            return explicitBinding == "none" ? null : explicitBinding;
        }

        if (routeParameterNames.Any(name => name.Equals(parameter.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return "http-route";
        }

        return parameter.IsSimple ? "http-query" : "http-body";
    }

    private static void BindRouteParameters(ApiEndpoint endpoint, List<RouteParameter> templateParameters, ActionModel action)
    {
        var routeParameterNames = templateParameters.Select(parameter => parameter.Name).ToList();
        endpoint.RouteParameters = templateParameters.Select(templateParameter =>
        {
            var binding = action.Parameters.FirstOrDefault(parameter => parameter.Name.Equals(templateParameter.Name, StringComparison.OrdinalIgnoreCase));
            var source = binding is null ? "Route" : BindingSourceOf(binding, routeParameterNames) is { } value && value.StartsWith("http-", StringComparison.Ordinal) ? value["http-".Length..] : "Route";
            return new RouteParameter
            {
                Name = templateParameter.Name,
                Constraints = templateParameter.Constraints,
                Optional = templateParameter.Optional,
                DefaultValue = templateParameter.DefaultValue,
                CatchAll = templateParameter.CatchAll,
                BindingSource = source is "route" ? "Route" : source is "query" ? "Query" : source is "body" ? "Body" : source is "form" ? "Form" : source is "header" ? "Header" : "Route",
                ClrType = binding?.TypeFullName
            };
        }).ToList();
    }

    /// <summary>Authorization from the controller's and the action's symbol-read attributes (issue #142's M6).</summary>
    private static void ApplyAuthorization(ControllerModel controller, ActionModel action, ApiEndpoint endpoint)
    {
        var names = controller.AuthorizationAttributes.Concat(action.AuthorizationAttributes)
            .Select(attribute => attribute.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (names.Any(name => name.Contains("AllowAnonymous", StringComparison.Ordinal)))
        {
            endpoint.AllowAnonymous = true;
        }

        if (names.Any(name => name.Equals("Authorize", StringComparison.Ordinal)))
        {
            endpoint.AuthorizationRequired = true;
        }

        foreach (var attribute in controller.AuthorizationAttributes.Concat(action.AuthorizationAttributes))
        {
            switch (attribute.Name)
            {
                case var name when name.StartsWith("Authorize", StringComparison.Ordinal):
                    if (attribute.Named.TryGetValue("Roles", out var roles) && roles.Length > 0)
                    {
                        foreach (var role in roles.Split(',')) ProviderHelpers.AddDistinct(endpoint.Roles, role.Trim());
                    }

                    // [Authorize("policy")] names it positionally; the named argument wins when
                    // both shapes appear.
                    var policy = attribute.Named.TryGetValue("Policy", out var namedPolicy) && namedPolicy.Length > 0
                        ? namedPolicy
                        : attribute.FirstPositional;
                    if (policy is { Length: > 0 })
                    {
                        ProviderHelpers.AddDistinct(endpoint.AuthorizationPolicies, policy);
                    }

                    if (attribute.Named.TryGetValue("AuthenticationSchemes", out var schemes) && schemes.Length > 0)
                    {
                        foreach (var scheme in schemes.Split(',')) ProviderHelpers.AddDistinct(endpoint.AuthenticationSchemes, scheme.Trim());
                    }

                    break;
                case var name when name.StartsWith("RequiredScope", StringComparison.Ordinal):
                    foreach (var scope in attribute.Positional) ProviderHelpers.AddDistinct(endpoint.RequiredScopes, scope);
                    break;
                case var name when name.StartsWith("RequireClaim", StringComparison.Ordinal):
                    foreach (var claim in attribute.Positional) ProviderHelpers.AddDistinct(endpoint.RequiredClaims, claim);
                    break;
                case var name when name.Contains("Antiforgery", StringComparison.OrdinalIgnoreCase) && !name.Contains("Ignore", StringComparison.Ordinal):
                    endpoint.AntiForgeryRequired = true;
                    break;
                case var name when name.Contains("IgnoreAntiforgery", StringComparison.OrdinalIgnoreCase):
                    endpoint.AntiForgeryRequired = false;
                    break;
                case var name when name.StartsWith("EnableCors", StringComparison.Ordinal):
                    foreach (var cors in attribute.Positional) ProviderHelpers.AddDistinct(endpoint.CorsPolicies, cors);
                    break;
            }
        }
    }

    private static void ApplyContentTypesAndVersion(ApiEndpoint endpoint, List<MvcAttribute> controllerAttributes, List<MvcAttribute> actionAttributes)
    {
        foreach (var attribute in actionAttributes.Concat(controllerAttributes))
        {
            if (attribute.Name.Equals("Consumes", StringComparison.OrdinalIgnoreCase) || attribute.Name.Equals("Produces", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var value in attribute.Positional) ProviderHelpers.AddDistinct(endpoint.ContentTypes, value);
            }
        }
    }

    /// <summary>
    ///     API versions an action serves: [MapToApiVersion] pins an action to specific versions;
    ///     otherwise every controller-level (plus any action-level) [ApiVersion] applies.
    /// </summary>
    private static List<string> EffectiveApiVersions(List<MvcAttribute> controllerAttributes, List<MvcAttribute> actionAttributes)
    {
        var mapped = VersionArguments(actionAttributes, "MapToApiVersion");
        if (mapped.Count > 0)
        {
            return mapped;
        }

        var versions = VersionArguments(controllerAttributes, "ApiVersion");
        foreach (var version in VersionArguments(actionAttributes, "ApiVersion"))
        {
            ProviderHelpers.AddDistinct(versions, version);
        }

        return versions;
    }

    private static List<string> VersionArguments(List<MvcAttribute> attributes, string name)
    {
        var versions = new List<string>();
        foreach (var attribute in attributes.Where(attribute => attribute.Name.Equals(name, StringComparison.Ordinal)))
        {
            foreach (var version in attribute.Positional)
            {
                ProviderHelpers.AddDistinct(versions, version);
            }
        }

        return versions;
    }

    /// <summary>
    ///     ASP.NET parses a missing minor version as 0, so [ApiVersion("1.0")] matches both the
    ///     "1.0" and "1" URL segments. Returns the shorter equivalent segment ("1" for "1.0"),
    ///     or null when the declared version has no such alias (e.g. "1.1", "1.0-beta").
    /// </summary>
    private static string? CompactApiVersion(string version)
    {
        if (!version.EndsWith(".0", StringComparison.Ordinal))
        {
            return null;
        }

        var major = version[..^2];
        return major.Length > 0 && major.All(character => character is >= '0' and <= '9') ? major : null;
    }

    private static void AddEndpointPath(ServiceComponent service, string? path, RunState run)
    {
        if (path is null || !run.Services.TryGetValue(service.Id, out var state))
        {
            return;
        }

        if (state.Paths.Add(path))
        {
            service.Endpoints.Add(path);
        }
    }

    /// <summary>Per-service aggregates kept beside the service so no endpoint pass rescans its operation list (issue #142's M20).</summary>
    private sealed class ServiceEmissionState
    {
        /// <summary>The service the aggregates describe, so a second controller of the same full name reuses the first service (issue #173).</summary>
        public ServiceComponent? Service { get; set; }

        public HashSet<string> MethodIds { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Paths { get; } = new(StringComparer.Ordinal);
        public bool AnyAnonymous { get; set; }
        public int Count { get; set; }
        public int AuthenticatedCount { get; set; }
    }

    /// <summary>
    ///     One Analyze run's scratch: the provider instance is shared by every scan of the
    ///     process (parallel test runs included), so nothing run-shaped may live in a field.
    /// </summary>
    private sealed class RunState
    {
        public Dictionary<string, ServiceEmissionState> Services { get; } = new(StringComparer.Ordinal);

        /// <summary>
        ///     Every (operation id, method id, controller project, registration ordinal) the
        ///     conventional expansion emitted: one method under two patterns that expand alike
        ///     is one row, while one registration made twice by one app keeps its two rows and
        ///     the same-named controllers of two projects keep one row each (issue #173).
        /// </summary>
        public HashSet<(string OperationId, string MethodId, string Project, int Ordinal)> ConventionalRows { get; } = [];

        /// <summary>Every operation id emitted this run, so a later method on the same verb and path gets an id of its own.</summary>
        public HashSet<string> OperationIds { get; } = new(StringComparer.Ordinal);

        /// <summary>Whether any controller declares an area, which makes the area a required route value of every action.</summary>
        public bool AreaIsRequiredValue { get; set; }

        public int ConventionalEmitted { get; set; }
        public bool ConventionalCapReported { get; set; }
    }

    private static readonly string[] InheritedAuthorizationAttributes =
        ["Authorize", "AllowAnonymous", "RequiredScope", "RequireClaim", "EnableCors", "ValidateAntiForgeryToken", "AutoValidateAntiforgeryToken", "IgnoreAntiforgeryToken"];

    private static bool IsSimpleType(string typeName) => SimpleTypes.Contains(typeName);

    private static string TrimNullable(string typeName) => typeName.EndsWith("?", StringComparison.Ordinal) ? typeName[..^1] : typeName;

    private static readonly HashSet<string> SimpleTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "string", "int", "long", "short", "byte", "bool", "decimal", "double", "float", "DateTime", "DateTimeOffset", "Guid", "TimeSpan", "char",
        "System.String", "System.Int32", "System.Int64", "System.Int16", "System.Byte", "System.Boolean", "System.Decimal", "System.Double", "System.Single", "System.DateTime", "System.DateTimeOffset", "System.Guid", "System.TimeSpan", "System.Char",
        "IFormFile", "CancellationToken", "Stream"
    };

    private static string? RequestTypeOf(IMethodSymbol? methodSymbol) =>
        methodSymbol?.Parameters.FirstOrDefault(parameter => parameter.Type is { TypeKind: not TypeKind.Error, SpecialType: SpecialType.None } && !parameter.Type.Name.Contains("CancellationToken", StringComparison.Ordinal))?.Type.ToDisplayString();

}
