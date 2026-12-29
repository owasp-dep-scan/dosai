using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

/// <summary>Whether a switch statement without a default section takes one of its sections for every value.</summary>
internal static class SwitchCoverage
{
    public static bool CoversAll(ISwitchOperation operation, Compilation compilation)
    {
        var type = operation.Value.Type;
        var isNullable = type is not { IsValueType: true } ||
                         type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        var coversNull = !isNullable;
        var coversRest = false;
        var constants = new HashSet<object>();
        foreach (var clause in operation.Cases.SelectMany(section => section.Clauses))
        {
            if (clause is ISingleValueCaseClauseOperation { Value.ConstantValue: { HasValue: true } constant })
            {
                coversNull |= constant.Value is null;
                if (constant.Value is not null) constants.Add(constant.Value);
            }

            if (clause is not IPatternCaseClauseOperation { Guard: null } unguarded) continue;
            switch (unguarded.Pattern)
            {
                case IDiscardPatternOperation or IDeclarationPatternOperation { MatchesNull: true }:
                    return true;
                case IConstantPatternOperation { Value.ConstantValue: { HasValue: true } value }:
                    coversNull |= value.Value is null;
                    if (value.Value is not null) constants.Add(value.Value);
                    break;
                case IDeclarationPatternOperation { MatchedType: { } matched }:
                    coversRest |= IsAlways(type, matched, compilation);
                    break;
                case ITypePatternOperation { MatchedType: { } matched }:
                    coversRest |= IsAlways(type, matched, compilation);
                    break;
            }
        }

        return coversNull && (coversRest || IsBoolean(type) && constants.Contains(true) && constants.Contains(false));
    }

    private static bool IsBoolean(ITypeSymbol? type) => type is { SpecialType: SpecialType.System_Boolean } or
        INamedTypeSymbol
        {
            OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
            TypeArguments: [{ SpecialType: SpecialType.System_Boolean }]
        };

    private static bool IsAlways(ITypeSymbol? type, ITypeSymbol matched, Compilation compilation) =>
        type is not null && (SymbolEqualityComparer.Default.Equals(type, matched) ||
                             compilation.HasImplicitConversion(type, matched) && matched.IsReferenceType);
}
