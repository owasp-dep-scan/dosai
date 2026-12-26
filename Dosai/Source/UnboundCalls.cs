using Depscan.Infrastructure;
using Depscan.Projects;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Depscan.Source;

/// <summary>What a call site that did not bind cleanly still says about its target (issue #144).</summary>
internal enum UnboundCallKind
{
    /// <summary>Roslyn named the method or methods the call is for (a bound late-bound symbol, or candidates).</summary>
    Candidates,

    /// <summary>No symbol and no candidates: the member or type the call names does not exist in the compilation.</summary>
    Missing,

    /// <summary>A late-bound call on a <c>dynamic</c> receiver: the member is found at run time.</summary>
    DynamicReceiver,

    /// <summary>A call on the result of an inner call that did not bind but named its candidates: the inner call carries the failure.</summary>
    OnFailedInnerCall,

    /// <summary>Candidates for a reason that does not name the called member (wrong arity, not a value, ...).</summary>
    OtherReason
}

/// <summary>One call site that did not bind cleanly, classified from Roslyn's own symbol information.</summary>
internal sealed class UnboundCall
{
    public required UnboundCallKind Kind { get; init; }

    /// <summary>Roslyn's reason, or <see cref="CandidateReason.None" /> when a late-bound call still bound one symbol.</summary>
    public CandidateReason Reason { get; init; }

    /// <summary>The member name the call spells (the type name for a constructor call).</summary>
    public required string MemberName { get; init; }

    public required IReadOnlyList<ArgumentSyntax> Arguments { get; init; }

    /// <summary>Every method candidate, in ordinal order of the rendered signature.</summary>
    public IReadOnlyList<IMethodSymbol> Candidates { get; init; } = [];

    /// <summary>
    ///     The candidates the call's bound arguments admit (count, names, and the implicit
    ///     conversions of every argument whose type is known), in the same order; all of them
    ///     when the arguments admit none.
    /// </summary>
    public IReadOnlyList<IMethodSymbol> Narrowed { get; init; } = [];

    /// <summary>The narrowed candidates live in more than one assembly: no member and no package may be credited.</summary>
    public bool SpansAssemblies { get; init; }

    public bool IsLateBound => Reason == CandidateReason.LateBound;

    /// <summary>The one member a row targets: the first narrowed candidate, unless they span assemblies.</summary>
    public IMethodSymbol? Target => SpansAssemblies || Narrowed.Count == 0 ? null : Narrowed[0];

    /// <summary>
    ///     Whether <see cref="Target" /> is a guess: a call that is not late-bound kept more than
    ///     one candidate, and the first in ordinal order was taken for convenience. A guess is
    ///     never a method edge or a step of an exploit chain, and its methods row scores as a
    ///     virtual candidate.
    /// </summary>
    public bool IsGuess => Kind == UnboundCallKind.Candidates && !IsLateBound && Target is not null && Narrowed.Count > 1;

    /// <summary>
    ///     Whether every narrowed candidate is the same API: one containing type and one member
    ///     name, so a check that depends only on the API (a sink pattern, a crypto rule) holds
    ///     whichever overload the build would choose.
    /// </summary>
    public bool IsOneApi => Narrowed.Count > 0
        && Narrowed.All(candidate => candidate.Name == Narrowed[0].Name
            && candidate.MethodKind == Narrowed[0].MethodKind
            && SymbolEqualityComparer.Default.Equals(candidate.ContainingType?.OriginalDefinition, Narrowed[0].ContainingType?.OriginalDefinition));
}

/// <summary>
///     What the classification of one file's call sites remembers between sites: whether a
///     call carries the failure of the chain it heads, and whether a lambda argument binds.
///     Each walker owns one, so no table is shared across files or threads.
/// </summary>
internal sealed class UnboundCallMemo
{
    /// <summary>Whether a call, by its syntax node, carries a failure (see <c>UnboundCalls.IsFailedCall</c>).</summary>
    internal Dictionary<SyntaxNode, bool> FailedCalls { get; } = new();

    /// <summary>Whether a lambda argument's body has a binding error, by its syntax node.</summary>
    internal Dictionary<SyntaxNode, bool> FailingLambdas { get; } = new();

    /// <summary>How many calls the receiver walks looked up; a memoized answer is not counted again.</summary>
    internal int WalkSteps { get; set; }
}

/// <summary>
///     Call sites whose target Roslyn knows but which do not bind cleanly (issue #144): an
///     argument the compilation cannot type (a member a source generator adds, a package that
///     was not restored), a late-bound <c>dynamic</c> call, an ambiguous or inaccessible target.
///     <c>GetSymbolInfo</c> still names the candidate methods; the methods, data-flow and
///     crypto walkers read them through this one classification, so the three commands agree on
///     what such a call targets. Candidates are sorted by their rendered signature, because the
///     order Roslyn returns them in is not a contract. Pure: reads the semantic model only.
/// </summary>
internal static class UnboundCalls
{
    /// <summary>The syntax kinds that are calls: invocations, object creations (target-typed too), constructor initializers and primary-constructor base calls.</summary>
    public static bool IsCallShape(SyntaxNode syntax) => syntax is InvocationExpressionSyntax
        or BaseObjectCreationExpressionSyntax
        or ConstructorInitializerSyntax
        or PrimaryConstructorBaseTypeSyntax;

    public static IReadOnlyList<ArgumentSyntax> ArgumentsOf(SyntaxNode syntax) => syntax switch
    {
        InvocationExpressionSyntax invocation => invocation.ArgumentList.Arguments,
        BaseObjectCreationExpressionSyntax creation => creation.ArgumentList?.Arguments ?? default(SeparatedSyntaxList<ArgumentSyntax>),
        ConstructorInitializerSyntax initializer => initializer.ArgumentList.Arguments,
        PrimaryConstructorBaseTypeSyntax primaryBase => primaryBase.ArgumentList.Arguments,
        _ => []
    };

    /// <summary>
    ///     Where the calling member is looked up: a primary constructor's base call binds at the
    ///     base type's name, where the enclosing symbol is the type, and a constructor
    ///     initializer before the constructor's body; inside either argument list it is the
    ///     constructor.
    /// </summary>
    public static int CallerPosition(SyntaxNode syntax) => syntax switch
    {
        PrimaryConstructorBaseTypeSyntax primaryBase => primaryBase.ArgumentList.OpenParenToken.Span.End,
        ConstructorInitializerSyntax initializer => initializer.ArgumentList.OpenParenToken.Span.End,
        _ => syntax.SpanStart
    };

    /// <summary>
    ///     Classifies a call site that bound to an invalid or late-bound operation.
    ///     <paramref name="render" /> gives the sort key (the signature the caller renders ids
    ///     with); <paramref name="preferred" />, when given, picks among candidates that are all
    ///     declared in source (the ones in the caller's own project). <paramref name="memo" />
    ///     belongs to one walker of one file and is never shared across files.
    /// </summary>
    public static UnboundCall Classify(SemanticModel model, SyntaxNode syntax, Func<IMethodSymbol, string> render, bool lateBound, UnboundCallMemo memo, Func<IMethodSymbol, bool>? preferred = null)
    {
        var arguments = ArgumentsOf(syntax);
        var info = model.GetSymbolInfo(syntax);
        var reason = info.CandidateReason;
        IEnumerable<ISymbol> found;
        if (info.Symbol is not null)
        {
            found = [info.Symbol];
        }
        else if (info.CandidateSymbols.Length > 0)
        {
            found = info.CandidateSymbols;
        }
        else if (InaccessibleTypeMembers(model, syntax) is { Count: > 0 } inaccessible)
        {
            found = inaccessible;
            reason = CandidateReason.Inaccessible;
        }
        else
        {
            var kind = lateBound
                ? UnboundCallKind.DynamicReceiver
                : IsOnFailedInnerCall(model, syntax, memo) ? UnboundCallKind.OnFailedInnerCall : UnboundCallKind.Missing;
            return new UnboundCall { Kind = kind, Reason = reason, MemberName = SpelledName(syntax, null), Arguments = arguments };
        }

        var candidates = found.OfType<IMethodSymbol>().ToList();
        if (candidates.Count == 0)
        {
            return new UnboundCall { Kind = UnboundCallKind.OtherReason, Reason = reason, MemberName = SpelledName(syntax, null), Arguments = arguments };
        }

        Sort(candidates, render);
        var admitted = reason is CandidateReason.None or CandidateReason.OverloadResolutionFailure or CandidateReason.Ambiguous
            or CandidateReason.Inaccessible or CandidateReason.NotInvocable or CandidateReason.LateBound;
        if (!admitted)
        {
            return new UnboundCall { Kind = UnboundCallKind.OtherReason, Reason = reason, MemberName = SpelledName(syntax, candidates[0]), Arguments = arguments, Candidates = candidates, Narrowed = candidates };
        }

        var argumentTypes = arguments.Select(argument => model.GetTypeInfo(argument.Expression).Type).ToArray();
        var narrowed = candidates.Where(candidate => Admits(model, candidate, arguments, argumentTypes, memo)).ToList();
        if (narrowed.Count == 0)
        {
            narrowed = candidates;
        }

        if (preferred is not null && narrowed.All(candidate => candidate.Locations.Any(location => location.IsInSource)))
        {
            var own = narrowed.Where(preferred).ToList();
            if (own.Count > 0)
            {
                narrowed = own;
            }
        }

        var spans = narrowed.Skip(1).Any(candidate => !SymbolEqualityComparer.Default.Equals(candidate.ContainingAssembly, narrowed[0].ContainingAssembly));
        return new UnboundCall
        {
            Kind = UnboundCallKind.Candidates,
            // A late-bound call keeps its reason when Roslyn still bound one symbol.
            Reason = lateBound ? CandidateReason.LateBound : info.Symbol is not null ? CandidateReason.None : reason,
            MemberName = SpelledName(syntax, candidates[0]),
            Arguments = arguments,
            Candidates = candidates,
            Narrowed = narrowed,
            SpansAssemblies = spans
        };
    }

    /// <summary>
    ///     The <c>preferred</c> filter of <see cref="Classify" /> for the calls of one file: among
    ///     candidates that are all declared in source (two projects of one family that both
    ///     declare <c>Tools.Helpers</c>), the ones whose nearest <c>.csproj</c> directory is the
    ///     calling file's. The caller's project and each candidate file's project are looked up
    ///     once; the filter belongs to one walker of one file and is never shared across files.
    /// </summary>
    public static Func<IMethodSymbol, bool> CallerProjectFilter(string root, string file)
    {
        string? callerProject = null;
        var callerResolved = false;
        var projectByFile = new Dictionary<string, string?>(StringComparer.Ordinal);
        return candidate =>
        {
            if (!callerResolved)
            {
                callerProject = TargetFrameworkDetection.ProjectDirectoryOf(root, file, ".csproj");
                callerResolved = true;
            }

            if (callerProject is null
                || candidate.Locations.FirstOrDefault(location => location.IsInSource)?.SourceTree?.FilePath is not { } candidateFile)
            {
                return false;
            }

            if (!projectByFile.TryGetValue(candidateFile, out var candidateProject))
            {
                candidateProject = TargetFrameworkDetection.ProjectDirectoryOf(root, candidateFile, ".csproj");
                projectByFile[candidateFile] = candidateProject;
            }

            return candidateProject is not null && string.Equals(candidateProject, callerProject, SafeFileRead.PathComparison);
        };
    }

    /// <summary>
    ///     The parameter each argument of the call passes to <paramref name="method" />, by
    ///     position or by name (a trailing <c>params</c> parameter takes the rest); null for an
    ///     argument the method has no parameter for.
    /// </summary>
    public static IReadOnlyList<IParameterSymbol?> ParametersFor(IMethodSymbol method, IReadOnlyList<ArgumentSyntax> arguments)
    {
        var parameters = method.Parameters;
        var mapped = new IParameterSymbol?[arguments.Count];
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument.NameColon is { } nameColon)
            {
                var name = nameColon.Name.Identifier.ValueText;
                mapped[index] = parameters.FirstOrDefault(parameter => parameter.Name == name);
            }
            else if (index < parameters.Length)
            {
                mapped[index] = parameters[index];
            }
            else if (parameters.Length > 0 && parameters[^1].IsParams)
            {
                mapped[index] = parameters[^1];
            }
        }

        return mapped;
    }

    private static void Sort(List<IMethodSymbol> candidates, Func<IMethodSymbol, string> render)
    {
        // Equal signatures are the same member declared twice (two projects' copies of one
        // type): ordered by where they are declared, then by assembly.
        var keyed = candidates.Select(candidate =>
        {
            var location = candidate.Locations.FirstOrDefault();
            return (Candidate: candidate,
                Signature: render(candidate),
                File: location?.SourceTree?.FilePath ?? string.Empty,
                Start: location is { IsInSource: true } ? location.SourceSpan.Start : 0,
                Assembly: candidate.ContainingAssembly?.Identity.GetDisplayName() ?? string.Empty);
        }).ToList();
        keyed.Sort((x, y) =>
        {
            var order = string.CompareOrdinal(x.Signature, y.Signature);
            if (order == 0) order = string.CompareOrdinal(x.File, y.File);
            if (order == 0) order = x.Start.CompareTo(y.Start);
            if (order == 0) order = string.CompareOrdinal(x.Assembly, y.Assembly);
            return order;
        });
        candidates.Clear();
        candidates.AddRange(keyed.Select(entry => entry.Candidate));
    }

    /// <summary>
    ///     Whether the arguments that did bind fit <paramref name="method" />: no more positional
    ///     arguments than parameters (unless the last is <c>params</c>), every name a parameter's,
    ///     every required parameter supplied, and every argument fitting its parameter
    ///     (<see cref="ArgumentFits" />).
    /// </summary>
    private static bool Admits(SemanticModel model, IMethodSymbol method, IReadOnlyList<ArgumentSyntax> arguments, ITypeSymbol?[] argumentTypes, UnboundCallMemo memo)
    {
        var parameters = method.Parameters;
        var supplied = new bool[parameters.Length];
        var mapped = ParametersFor(method, arguments);
        for (var index = 0; index < arguments.Count; index++)
        {
            if (mapped[index] is not { } parameter || !ArgumentFits(model, arguments[index], argumentTypes[index], parameter, memo))
            {
                return false;
            }

            supplied[parameter.Ordinal] = true;
        }

        for (var ordinal = 0; ordinal < parameters.Length; ordinal++)
        {
            if (!supplied[ordinal] && !parameters[ordinal].IsOptional && !parameters[ordinal].IsParams)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    ///     Whether one argument fits its parameter: the ref keyword it spells is the parameter's,
    ///     an argument passed by reference has exactly the parameter's type, and any other
    ///     argument whose type is known converts implicitly to the parameter (or to the element
    ///     of a <c>params</c> array). An argument or parameter type that is an error,
    ///     <c>dynamic</c>, or not yet inferred proves nothing on its own; an argument with no
    ///     type is decided by <see cref="TypelessArgumentFits" />.
    /// </summary>
    private static bool ArgumentFits(SemanticModel model, ArgumentSyntax argument, ITypeSymbol? argumentType, IParameterSymbol parameter, UnboundCallMemo memo)
    {
        var refKind = RefKindOf(argument);
        if (refKind != parameter.RefKind)
        {
            // The ref keyword is explicit syntax: an argument without one never fits a
            // ref-like parameter, and an out argument never fits a plain one.
            return false;
        }

        var conversionSource = argument.Expression;
        if (OutDeclarationType(model, argument.Expression) is { } declared)
        {
            conversionSource = declared.Syntax;
            argumentType = declared.Type;
        }

        if (refKind != RefKind.None)
        {
            // A variable passed by reference is the parameter's own storage, so no conversion
            // applies: an int variable fits ref int, and never ref double or out long.
            return argumentType is null || IsUnknown(argumentType) || IsUnknown(parameter.Type)
                || SymbolEqualityComparer.Default.Equals(argumentType, parameter.Type);
        }

        if (argumentType is null)
        {
            return TypelessArgumentFits(model, conversionSource, parameter, memo);
        }

        return IsUnknown(argumentType) || IsUnknown(parameter.Type) || ConvertsTo(model, conversionSource, parameter);
    }

    /// <summary>
    ///     The type an out declaration spells (<c>out long v</c>) and its syntax, which narrow the
    ///     overloads even when the call's other arguments do not bind: Roslyn's error recovery
    ///     would admit the declaration to anything. Null for any other argument and for a
    ///     discard; the type is null for <c>out var</c>, which takes the chosen overload's type.
    /// </summary>
    private static (ExpressionSyntax Syntax, ITypeSymbol? Type)? OutDeclarationType(SemanticModel model, ExpressionSyntax expression)
    {
        if (expression is not DeclarationExpressionSyntax { Type: var declaredType } declaration
            || declaration.Designation is DiscardDesignationSyntax)
        {
            return null;
        }

        return (declaredType, declaredType.IsVar ? null : model.GetTypeInfo(declaredType).Type);
    }

    /// <summary>
    ///     Whether an argument with no type of its own fits its parameter. A null literal fits a
    ///     type that can hold null (Roslyn classifies it as converting to anything). A method
    ///     group, <c>default</c> or a collection expression fits when Roslyn classifies an
    ///     implicit conversion. A lambda whose body does not bind gets no conversion at all,
    ///     so its shape decides: it fits a delegate, or an expression tree of one, whose
    ///     <c>Invoke</c> takes as many parameters as the lambda declares, a parameter whose type
    ///     is not known yet, and nothing else.
    /// </summary>
    private static bool TypelessArgumentFits(SemanticModel model, ExpressionSyntax argument, IParameterSymbol parameter, UnboundCallMemo memo)
    {
        if (argument is LiteralExpressionSyntax { RawKind: (int)SyntaxKind.NullLiteralExpression })
        {
            return AcceptsNull(parameter.Type);
        }

        if (ConvertsTo(model, argument, parameter))
        {
            return true;
        }

        return argument is AnonymousFunctionExpressionSyntax lambda && BodyFails(model, lambda, memo)
            && (parameter.Type.TypeKind is TypeKind.TypeParameter or TypeKind.Error or TypeKind.Dynamic
                || DelegateTakes(parameter.Type, LambdaArity(lambda)));
    }

    /// <summary>
    ///     Whether a lambda's body has a binding error. Such a lambda converts to no delegate at
    ///     all, so a conversion Roslyn does not classify says nothing about the candidate; a
    ///     lambda that binds and still converts to nothing (<c>x =&gt; x + 1</c> to an
    ///     <c>Action&lt;int&gt;</c>) does. Memoized per lambda: every candidate asks.
    /// </summary>
    private static bool BodyFails(SemanticModel model, AnonymousFunctionExpressionSyntax lambda, UnboundCallMemo memo)
    {
        if (!memo.FailingLambdas.TryGetValue(lambda, out var fails))
        {
            fails = model.GetDiagnostics(lambda.Body.Span).Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            memo.FailingLambdas[lambda] = fails;
        }

        return fails;
    }

    /// <summary>Whether Roslyn classifies an implicit conversion from the argument to the parameter, or to the element of a <c>params</c> array.</summary>
    private static bool ConvertsTo(SemanticModel model, ExpressionSyntax argument, IParameterSymbol parameter) =>
        model.ClassifyConversion(argument, parameter.Type).IsImplicit
        || parameter.IsParams && parameter.Type is IArrayTypeSymbol { ElementType: var element } && !IsUnknown(element)
            && model.ClassifyConversion(argument, element).IsImplicit;

    /// <summary>The parameters a lambda declares; null for an anonymous method without a parameter list, which fits a delegate of any arity.</summary>
    private static int? LambdaArity(AnonymousFunctionExpressionSyntax lambda) => lambda switch
    {
        SimpleLambdaExpressionSyntax => 1,
        ParenthesizedLambdaExpressionSyntax parenthesized => parenthesized.ParameterList.Parameters.Count,
        AnonymousMethodExpressionSyntax { ParameterList: { } parameterList } => parameterList.Parameters.Count,
        _ => null
    };

    /// <summary>Whether a type is a delegate, or <c>Expression&lt;TDelegate&gt;</c> of one, whose <c>Invoke</c> takes <paramref name="arity" /> parameters (any number when null).</summary>
    private static bool DelegateTakes(ITypeSymbol type, int? arity)
    {
        if (type is INamedTypeSymbol { Name: "Expression", Arity: 1, ContainingNamespace: { Name: "Expressions", ContainingNamespace: { Name: "Linq", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } } } expression)
        {
            type = expression.TypeArguments[0];
        }

        return type is INamedTypeSymbol { TypeKind: TypeKind.Delegate, DelegateInvokeMethod: { } invoke }
            && (arity is null || invoke.Parameters.Length == arity);
    }

    /// <summary>Whether a parameter of this type can hold null: a reference type, a pointer, a nullable value type, or a type parameter.</summary>
    private static bool AcceptsNull(ITypeSymbol type) => type.TypeKind switch
    {
        TypeKind.Array or TypeKind.Class or TypeKind.Interface or TypeKind.Delegate or TypeKind.Pointer or TypeKind.TypeParameter => true,
        TypeKind.Struct => type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T,
        _ => type.TypeKind is TypeKind.Dynamic or TypeKind.Error or TypeKind.TypeParameter
    };

    /// <summary>The ref kind the argument spells: its <c>ref</c>, <c>out</c> or <c>in</c> keyword, else none.</summary>
    private static RefKind RefKindOf(ArgumentSyntax argument) => argument.RefKindKeyword.Value switch
    {
        "ref" => RefKind.Ref,
        "out" => RefKind.Out,
        "in" => RefKind.In,
        _ => RefKind.None
    };

    /// <summary>An error type, <c>dynamic</c>, or a type that still holds a type parameter or an error anywhere in it (bounded walk).</summary>
    private static bool IsUnknown(ITypeSymbol type)
    {
        var pending = new Stack<ITypeSymbol>();
        pending.Push(type);
        var visited = 0;
        while (pending.Count > 0)
        {
            if (++visited > 64)
            {
                return true;
            }

            var current = pending.Pop();
            switch (current)
            {
                case { TypeKind: TypeKind.Error or TypeKind.Dynamic or TypeKind.TypeParameter }:
                    return true;
                case IArrayTypeSymbol array:
                    pending.Push(array.ElementType);
                    break;
                case IPointerTypeSymbol pointer:
                    pending.Push(pointer.PointedAtType);
                    break;
                case INamedTypeSymbol named:
                    foreach (var argument in named.TypeArguments)
                    {
                        pending.Push(argument);
                    }

                    break;
            }
        }

        return false;
    }

    /// <summary>
    ///     The methods of an inaccessible type the call names (<c>Vendor.Secret.Run</c> for an
    ///     internal <c>Secret</c>, whose assembly grants <c>InternalsVisibleTo</c> to the
    ///     project): Roslyn reports the type as an Inaccessible candidate and stops there.
    /// </summary>
    private static List<ISymbol>? InaccessibleTypeMembers(SemanticModel model, SyntaxNode syntax)
    {
        switch (syntax)
        {
            case InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax memberAccess }:
            {
                var receiver = model.GetSymbolInfo(memberAccess.Expression);
                if (receiver.Symbol is null && receiver.CandidateReason == CandidateReason.Inaccessible
                    && receiver.CandidateSymbols.OfType<INamedTypeSymbol>().FirstOrDefault() is { } type)
                {
                    var name = memberAccess.Name.Identifier.ValueText;
                    return type.GetMembers(name).OfType<IMethodSymbol>().Where(method => method.MethodKind == MethodKind.Ordinary).Cast<ISymbol>().ToList();
                }

                return null;
            }
            case ObjectCreationExpressionSyntax creation:
            {
                var created = model.GetSymbolInfo(creation.Type);
                if (created.Symbol is null && created.CandidateReason == CandidateReason.Inaccessible
                    && created.CandidateSymbols.OfType<INamedTypeSymbol>().FirstOrDefault() is { } type)
                {
                    return type.InstanceConstructors.Cast<ISymbol>().ToList();
                }

                return null;
            }
            default:
                return null;
        }
    }

    /// <summary>
    ///     A call whose receiver is itself a call that did not bind but carries the failure
    ///     (<c>ToList</c> in <c>xs.Where(x =&gt; poisoned).Select(x =&gt; x).ToList()</c>, where
    ///     <c>Select</c> named no candidates because its own receiver failed): the receiver's
    ///     type is an error only because of that inner call. The receiver is walked through the
    ///     wrappers it may wear (<see cref="ReceiverCalls" />) down to the nearest invocation or
    ///     creation, or to one in each arm of a <c>?:</c>, where either failing is enough.
    /// </summary>
    private static bool IsOnFailedInnerCall(SemanticModel model, SyntaxNode syntax, UnboundCallMemo memo)
    {
        foreach (var receiverCall in ReceiverCalls(syntax))
        {
            if (IsFailedCall(model, receiverCall, memo))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="call" /> carries the failure: it did not bind and either Roslyn
    ///     named its candidates, or it sits on a failed inner call of its own. The chain is walked
    ///     iteratively, call by call, to the first call that has a symbol or candidates, and the
    ///     answer is memoized for every call the walk passed, so the calls of one chain cost one
    ///     walk together instead of one walk each. Each step goes to a call written to the left
    ///     of or inside the one before it, so no call is visited twice. A walk longer than
    ///     <see cref="MaxReceiverWalk" /> calls answers true: a call that deep in a chain gives no
    ///     row rather than a guess.
    /// </summary>
    private static bool IsFailedCall(SemanticModel model, ExpressionSyntax call, UnboundCallMemo memo)
    {
        // The calls whose answer waits on a receiver, the innermost on top.
        var path = new Stack<(ExpressionSyntax Call, IReadOnlyList<ExpressionSyntax> Receivers, int Next)>();
        var passed = 0;
        ExpressionSyntax? current = call;
        var failed = false;
        while (true)
        {
            if (current is not null && !memo.FailedCalls.TryGetValue(current, out failed))
            {
                if (passed >= MaxReceiverWalk)
                {
                    failed = true;
                }
                else
                {
                    passed++;
                    memo.WalkSteps++;
                    var info = model.GetSymbolInfo(current);
                    failed = info.Symbol is null && info.CandidateSymbols.Length > 0;
                    if (info.Symbol is null && !failed)
                    {
                        path.Push((current, ReceiverCalls(current), 0));
                    }
                    else
                    {
                        memo.FailedCalls[current] = failed;
                    }
                }
            }

            if (!path.TryPop(out var waiting))
            {
                return failed;
            }

            if (!failed && waiting.Next < waiting.Receivers.Count)
            {
                current = waiting.Receivers[waiting.Next];
                path.Push((waiting.Call, waiting.Receivers, waiting.Next + 1));
            }
            else
            {
                memo.FailedCalls[waiting.Call] = failed;
                current = null;
            }
        }
    }

    /// <summary>The most calls one receiver walk passes before it stops.</summary>
    private const int MaxReceiverWalk = 1024;

    /// <summary>The most wrappers one receiver is stripped of, over all the arms it has.</summary>
    private const int MaxReceiverWrappers = 64;

    /// <summary>The calls an invocation is made on; none for any other call shape.</summary>
    private static IReadOnlyList<ExpressionSyntax> ReceiverCalls(SyntaxNode syntax)
    {
        if (syntax is not InvocationExpressionSyntax invocation)
        {
            return [];
        }

        var receiver = invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Expression,
            MemberBindingExpressionSyntax binding => ConditionalReceiver(binding),
            _ => null
        };
        return receiver is null ? [] : StripToCalls(receiver);
    }

    /// <summary>
    ///     What a <c>?.</c> member or <c>?[</c> element binding reads from: the expression of the
    ///     conditional access whose <c>WhenNotNull</c> holds it. The nearest conditional access
    ///     above the binding can be a later one of the chain, whose expression holds the binding.
    /// </summary>
    private static ExpressionSyntax? ConditionalReceiver(ExpressionSyntax binding)
    {
        for (SyntaxNode node = binding; node.Parent is { } parent; node = parent)
        {
            if (parent is ConditionalAccessExpressionSyntax conditional && conditional.WhenNotNull == node)
            {
                return conditional.Expression;
            }
        }

        return null;
    }

    /// <summary>
    ///     The nearest invocation or creation under the wrappers an expression may wear: a logical
    ///     not, a null-forgiving <c>!</c>, <c>await</c>, element and member access, conditional
    ///     access and its bindings, parentheses, the left side of <c>??</c>, and both arms of
    ///     <c>?:</c>. A cast and an <c>as</c> end the walk: their type is the one they name, so a
    ///     call on it does not fail because of the operand. The walk is bounded, so a hostile
    ///     chain costs its bound and not the walker.
    /// </summary>
    private static IReadOnlyList<ExpressionSyntax> StripToCalls(ExpressionSyntax expression)
    {
        List<ExpressionSyntax>? calls = null;
        Stack<ExpressionSyntax>? otherArms = null;
        var current = expression;
        for (var steps = 0; steps < MaxReceiverWrappers; steps++)
        {
            ExpressionSyntax? next = null;
            switch (current)
            {
                case InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax:
                    (calls ??= []).Add(current);
                    break;
                case ParenthesizedExpressionSyntax parenthesized:
                    next = parenthesized.Expression;
                    break;
                case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.LogicalNotExpression } logicalNot:
                    next = logicalNot.Operand;
                    break;
                case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } forgiven:
                    next = forgiven.Operand;
                    break;
                case AwaitExpressionSyntax awaited:
                    next = awaited.Expression;
                    break;
                case ElementAccessExpressionSyntax elementAccess:
                    next = elementAccess.Expression;
                    break;
                case MemberAccessExpressionSyntax memberAccess:
                    next = memberAccess.Expression;
                    break;
                case BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } binary:
                    next = binary.Left;
                    break;
                case ConditionalExpressionSyntax choice:
                    (otherArms ??= new Stack<ExpressionSyntax>()).Push(choice.WhenFalse);
                    next = choice.WhenTrue;
                    break;
                case ConditionalAccessExpressionSyntax conditional:
                    next = conditional.WhenNotNull;
                    break;
                case MemberBindingExpressionSyntax or ElementBindingExpressionSyntax:
                    next = ConditionalReceiver(current);
                    break;
            }

            if (next is null && otherArms?.TryPop(out next) != true)
            {
                break;
            }

            current = next!;
        }

        return calls ?? (IReadOnlyList<ExpressionSyntax>)[];
    }

    /// <summary>The member name the call spells: the invoked name, or the created type's name. A dynamic invocation through an element access (<c>handlers[0](value)</c>) names the accessed expression, which no member name spells.</summary>
    private static string SpelledName(SyntaxNode syntax, IMethodSymbol? candidate)
    {
        if (syntax is InvocationExpressionSyntax invocation)
        {
            var name = invocation.Expression switch
            {
                MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.ValueText,
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                ElementAccessExpressionSyntax elementAccess => $"{SpelledReceiver(elementAccess.Expression)}[]",
                _ => null
            };
            if (!string.IsNullOrEmpty(name))
            {
                return name;
            }

            return candidate?.Name ?? string.Empty;
        }

        if (candidate?.ContainingType is { } type && candidate.MethodKind == MethodKind.Constructor)
        {
            return type.Name;
        }

        return syntax switch
        {
            ObjectCreationExpressionSyntax { Type: var created } => created switch
            {
                QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
                SimpleNameSyntax simple => simple.Identifier.ValueText,
                _ => candidate?.Name ?? string.Empty
            },
            PrimaryConstructorBaseTypeSyntax { Type: SimpleNameSyntax simple } => simple.Identifier.ValueText,
            _ => candidate?.Name ?? string.Empty
        };
    }

    /// <summary>
    ///     The receiver an element access reads from: its member name, else a name built from
    ///     its syntax (identifiers, member names, <c>()</c> for a call and <c>[]</c> for an element
    ///     access, so whitespace, comments and arguments never reach it). A receiver whose span
    ///     is longer than <see cref="MaxSpelledReceiverLength" /> or that holds any other kind
    ///     of expression names nothing; the span is checked before anything is rendered.
    /// </summary>
    private static string SpelledReceiver(ExpressionSyntax expression)
    {
        switch (expression)
        {
            case MemberAccessExpressionSyntax memberAccess:
                return memberAccess.Name.Identifier.ValueText;
            case IdentifierNameSyntax identifier:
                return identifier.Identifier.ValueText;
        }

        if (expression.Span.Length > MaxSpelledReceiverLength)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        for (ExpressionSyntax? current = expression; current is not null;)
        {
            switch (current)
            {
                case IdentifierNameSyntax identifier:
                    parts.Add(identifier.Identifier.ValueText);
                    current = null;
                    break;
                case ThisExpressionSyntax:
                    parts.Add("this");
                    current = null;
                    break;
                case MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.SimpleMemberAccessExpression } memberAccess:
                    parts.Add("." + memberAccess.Name.Identifier.ValueText);
                    current = memberAccess.Expression;
                    break;
                case InvocationExpressionSyntax invocation:
                    parts.Add("()");
                    current = invocation.Expression;
                    break;
                case ElementAccessExpressionSyntax elementAccess:
                    parts.Add("[]");
                    current = elementAccess.Expression;
                    break;
                case ParenthesizedExpressionSyntax parenthesized:
                    current = parenthesized.Expression;
                    break;
                default:
                    return string.Empty;
            }
        }

        parts.Reverse();
        return string.Concat(parts);
    }

    /// <summary>The longest receiver span, in characters, a dynamic element invocation is named after.</summary>
    private const int MaxSpelledReceiverLength = 64;
}
