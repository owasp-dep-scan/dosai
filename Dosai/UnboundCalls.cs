using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Depscan;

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
    ///     declared in source (the ones in the caller's own project).
    /// </summary>
    public static UnboundCall Classify(SemanticModel model, SyntaxNode syntax, Func<IMethodSymbol, string> render, bool lateBound, Func<IMethodSymbol, bool>? preferred = null)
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
                : IsOnFailedInnerCall(model, syntax) ? UnboundCallKind.OnFailedInnerCall : UnboundCallKind.Missing;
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
        var narrowed = candidates.Where(candidate => Admits(model, candidate, arguments, argumentTypes)).ToList();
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
    ///     every required parameter supplied, and every argument whose type is known convertible
    ///     to its parameter. An argument or parameter type that is an error, <c>dynamic</c>, or
    ///     not yet inferred proves nothing and passes.
    /// </summary>
    private static bool Admits(SemanticModel model, IMethodSymbol method, IReadOnlyList<ArgumentSyntax> arguments, ITypeSymbol?[] argumentTypes)
    {
        var parameters = method.Parameters;
        var supplied = new bool[parameters.Length];
        var mapped = ParametersFor(method, arguments);
        for (var index = 0; index < arguments.Count; index++)
        {
            if (mapped[index] is not { } parameter)
            {
                return false;
            }

            supplied[parameter.Ordinal] = true;
            var argumentType = argumentTypes[index];
            if (argumentType is null || IsUnknown(argumentType) || IsUnknown(parameter.Type))
            {
                continue;
            }

            if (model.ClassifyConversion(arguments[index].Expression, parameter.Type).IsImplicit)
            {
                continue;
            }

            if (parameter.IsParams && parameter.Type is IArrayTypeSymbol { ElementType: var element } && !IsUnknown(element)
                && model.ClassifyConversion(arguments[index].Expression, element).IsImplicit)
            {
                continue;
            }

            return false;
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
    ///     A call whose receiver is itself a call that did not bind but named its candidates
    ///     (<c>ToList</c> in <c>xs.Select(x =&gt; poisoned).ToList()</c>): the receiver's type is an
    ///     error only because of the inner call, which is the one that failed.
    /// </summary>
    private static bool IsOnFailedInnerCall(SemanticModel model, SyntaxNode syntax)
    {
        if (syntax is not InvocationExpressionSyntax invocation)
        {
            return false;
        }

        ExpressionSyntax? receiver = invocation.Expression switch
        {
            MemberAccessExpressionSyntax memberAccess => memberAccess.Expression,
            MemberBindingExpressionSyntax => invocation.FirstAncestorOrSelf<ConditionalAccessExpressionSyntax>()?.Expression,
            _ => null
        };
        while (receiver is ParenthesizedExpressionSyntax parenthesized)
        {
            receiver = parenthesized.Expression;
        }

        if (receiver is not (InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax))
        {
            return false;
        }

        var inner = model.GetSymbolInfo(receiver);
        return inner.Symbol is null && inner.CandidateSymbols.Length > 0;
    }

    /// <summary>The member name the call spells: the invoked name, or the created type's name.</summary>
    private static string SpelledName(SyntaxNode syntax, IMethodSymbol? candidate)
    {
        if (syntax is InvocationExpressionSyntax invocation)
        {
            var name = invocation.Expression switch
            {
                MemberAccessExpressionSyntax memberAccess => memberAccess.Name.Identifier.ValueText,
                MemberBindingExpressionSyntax memberBinding => memberBinding.Name.Identifier.ValueText,
                SimpleNameSyntax simple => simple.Identifier.ValueText,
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
}
