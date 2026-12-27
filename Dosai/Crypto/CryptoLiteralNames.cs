using Depscan.Source;
using Microsoft.CodeAnalysis;
using CSharpSyntax = Microsoft.CodeAnalysis.CSharp.Syntax;
using CSharpKind = Microsoft.CodeAnalysis.CSharp.SyntaxKind;
using VisualBasicSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax;
using VisualBasicKind = Microsoft.CodeAnalysis.VisualBasic.SyntaxKind;

namespace Depscan.Crypto;

/// <summary>
///     The algorithms that the strings of one C# or Visual Basic file name, by line. A string
///     concatenation of constants is read as the one string it makes. In any other concatenation,
///     such as <c>"DES" + "/" + mode</c>, each literal is read by itself.
/// </summary>
internal sealed class CryptoLiteralNames(SemanticModel model, SyntaxTree tree, List<int> lineStarts)
{
    private readonly Dictionary<SyntaxNode, SyntaxNode> _outermost = [];
    private readonly Dictionary<SyntaxNode, string?> _wholes = [];

    public ILookup<int, (string Symbol, int Column)> Read() => tree.GetRoot().DescendantTokens()
        .Where(token => IsStringText(token) && IsWholeString(token))
        .SelectMany(NamesOf)
        .ToLookup(name => name.Line, name => (name.Symbol, name.Column));

    internal static bool IsStringText(SyntaxToken token) => token.RawKind is
        (int)CSharpKind.StringLiteralToken or (int)CSharpKind.Utf8StringLiteralToken
        or (int)CSharpKind.SingleLineRawStringLiteralToken or (int)CSharpKind.MultiLineRawStringLiteralToken
        or (int)CSharpKind.Utf8SingleLineRawStringLiteralToken or (int)CSharpKind.Utf8MultiLineRawStringLiteralToken
        or (int)CSharpKind.InterpolatedStringTextToken
        or (int)VisualBasicKind.StringLiteralToken or (int)VisualBasicKind.InterpolatedStringTextToken;

    private IEnumerable<(string Symbol, int Line, int Column)> NamesOf(SyntaxToken token)
    {
        var operand = token.Parent is CSharpSyntax.InterpolatedStringTextSyntax
            or VisualBasicSyntax.InterpolatedStringTextSyntax
            ? token.Parent.Parent
            : token.Parent;
        if (operand is null || Concatenation(operand) is not { } concatenation)
        {
            return Names(token.ValueText, [token], token.SpanStart);
        }

        var isFirst = !_wholes.TryGetValue(concatenation, out var whole);
        if (isFirst)
        {
            _wholes[concatenation] = whole = WholeOf(concatenation);
        }

        if (whole is null)
        {
            return Names(token.ValueText, [token], token.SpanStart);
        }

        return isFirst
            ? Names(whole, concatenation.DescendantTokens().Where(IsStringText).ToList(), concatenation.SpanStart)
            : [];
    }

    /// <summary>The string a concatenation makes, null when it is known only at run time.</summary>
    private string? WholeOf(SyntaxNode concatenation)
    {
        // Binding recurses with the depth of the chain.
        if (OperationDepthGuard.IsSafe(concatenation)
            && model.GetConstantValue(concatenation) is { HasValue: true, Value: string whole })
        {
            return whole;
        }

        // The compiler joins UTF-8 literals too, but gives them no constant value.
        return concatenation.DescendantNodesAndSelf().All(IsPartOfUtf8Concatenation)
            ? string.Concat(concatenation.DescendantTokens().Where(IsStringText).Select(token => token.ValueText))
            : null;
    }

    private static bool IsPartOfUtf8Concatenation(SyntaxNode node) =>
        node is CSharpSyntax.BinaryExpressionSyntax or CSharpSyntax.ParenthesizedExpressionSyntax
        || node.RawKind == (int)CSharpKind.Utf8StringLiteralExpression;

    // Each name is placed in the first of the literals that holds it as written, else at the start.
    private IEnumerable<(string Symbol, int Line, int Column)> Names(
        string value, IReadOnlyList<SyntaxToken> literals, int start)
    {
        foreach (var part in CryptoTransformationName.Read(value))
        {
            var position = start;
            foreach (var literal in literals)
            {
                var from = Math.Max(0, literal.Text.IndexOf(value, StringComparison.Ordinal))
                           + (literals.Count == 1 ? part.Start : 0);
                var at = literal.Text.IndexOf(part.Spelling, Math.Min(from, literal.Text.Length),
                    StringComparison.Ordinal);
                if (at >= 0)
                {
                    position = literal.SpanStart + at;
                    break;
                }
            }

            var found = lineStarts.BinarySearch(position);
            var line = found >= 0 ? found : ~found - 1;
            yield return (part.Word, line, position - lineStarts[line] + 1);
        }
    }

    /// <summary>The outermost concatenation the node is an operand of, null when it is none.</summary>
    private SyntaxNode? Concatenation(SyntaxNode operand)
    {
        var path = new List<SyntaxNode>();
        var node = operand;
        while (node.Parent is { } parent && !_outermost.ContainsKey(node) && Joins(parent, node))
        {
            path.Add(node);
            node = parent;
        }

        var outermost = _outermost.GetValueOrDefault(node) ?? node;
        path.ForEach(inner => _outermost[inner] = outermost);
        return outermost == operand ? null : outermost;
    }

    private static bool Joins(SyntaxNode parent, SyntaxNode child) => parent switch
    {
        CSharpSyntax.ParenthesizedExpressionSyntax or VisualBasicSyntax.ParenthesizedExpressionSyntax => true,
        CSharpSyntax.BinaryExpressionSyntax binary => binary.RawKind == (int)CSharpKind.AddExpression,
        CSharpSyntax.AssignmentExpressionSyntax assignment =>
            assignment.RawKind == (int)CSharpKind.AddAssignmentExpression && assignment.Right == child,
        VisualBasicSyntax.BinaryExpressionSyntax binary =>
            binary.RawKind is (int)VisualBasicKind.AddExpression or (int)VisualBasicKind.ConcatenateExpression,
        VisualBasicSyntax.AssignmentStatementSyntax assignment => assignment.Right == child
            && assignment.RawKind is (int)VisualBasicKind.AddAssignmentStatement
                or (int)VisualBasicKind.ConcatenateAssignmentStatement,
        _ => false
    };

    /// <summary>
    ///     Whether the token is a string of its own. An interpolated string has a value only
    ///     when its one part is text, and the format of an interpolation, <c>{value:DES}</c>,
    ///     is not a string.
    /// </summary>
    private static bool IsWholeString(SyntaxToken token) => token.Parent switch
    {
        CSharpSyntax.InterpolatedStringTextSyntax text =>
            text.Parent is CSharpSyntax.InterpolatedStringExpressionSyntax { Contents.Count: 1 },
        VisualBasicSyntax.InterpolatedStringTextSyntax text =>
            text.Parent is VisualBasicSyntax.InterpolatedStringExpressionSyntax { Contents.Count: 1 },
        CSharpSyntax.InterpolationFormatClauseSyntax or VisualBasicSyntax.InterpolationFormatClauseSyntax => false,
        _ => true
    };
}
