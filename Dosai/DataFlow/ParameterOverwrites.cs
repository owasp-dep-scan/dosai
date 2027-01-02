using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using CSharpSyntax = Microsoft.CodeAnalysis.CSharp.Syntax;
using VisualBasicSyntax = Microsoft.CodeAnalysis.VisualBasic.Syntax;

namespace Depscan.DataFlow;

/// <summary>
///     Which reads of a parameter can still see the value the caller passed. The method summaries
///     of the source pass are not path-sensitive, so they ask here before they count a read as one
///     of the incoming value. The answer comes from the control flow graph: a read is overwritten
///     when every path to it assigns the parameter first. What a call writes is not counted.
///     No read is overwritten of a parameter that a reference is taken to, since it may then stand
///     for another variable or be written through the other name, nor in a body that resumes after
///     an error, where an assignment may not have happened.
/// </summary>
internal sealed class ParameterOverwrites
{
    private static readonly HashSet<SyntaxNode> None = [];
    private readonly Dictionary<(IOperation Root, ISymbol Parameter), HashSet<SyntaxNode>> _overwritten = [];
    private readonly Dictionary<IOperation, HashSet<ISymbol>> _written = [];

    /// <summary>Whether no path brings the incoming value to this read.</summary>
    public bool IsOverwritten(IParameterReferenceOperation read)
    {
        IOperation root = read;
        while (root.Parent is { } parent)
        {
            root = parent;
        }

        var key = (root, (ISymbol)read.Parameter);
        if (!_overwritten.TryGetValue(key, out var reads))
        {
            // A graph costs more than the walk, and most methods write none of their parameters.
            reads = WrittenIn(root).Contains(read.Parameter) && GraphOf(root, read.Parameter) is { } graph
                ? Analyze(graph, read.Parameter)
                : None;
            _overwritten[key] = reads;
        }

        return reads.Contains(read.Syntax);
    }

    /// <summary>The parameters that a body assigns, less those it takes a reference to.</summary>
    private HashSet<ISymbol> WrittenIn(IOperation root)
    {
        if (_written.TryGetValue(root, out var written))
        {
            return written;
        }

        var references = root.DescendantsAndSelf().OfType<IParameterReferenceOperation>().ToList();
        written = references
            .Where(reference => reference.Parent is ISimpleAssignmentOperation write && write.Target == reference)
            .Select(reference => (ISymbol)reference.Parameter)
            .ToHashSet(SymbolEqualityComparer.Default);
        written.ExceptWith(references.Where(IsReferenceTaken).Select(reference => reference.Parameter));
        if (ResumesAfterErrors(root.Syntax))
        {
            written.Clear();
        }

        return _written[root] = written;
    }

    /// <summary>
    ///     Whether a use makes another name for the variable or for the reference: <c>ref x</c> and
    ///     <c>&amp;x</c>, a ref reassignment of <c>x</c>, or <c>x</c> passed by reference to a call
    ///     that can hand the reference back.
    /// </summary>
    private static bool IsReferenceTaken(IParameterReferenceOperation reference)
    {
        var syntax = reference.Syntax;
        while (syntax.Parent is CSharpSyntax.ParenthesizedExpressionSyntax or CSharpSyntax.PostfixUnaryExpressionSyntax)
        {
            syntax = syntax.Parent;
        }

        return syntax.Parent is CSharpSyntax.RefExpressionSyntax || reference.Parent switch
        {
            ISimpleAssignmentOperation { IsRef: true } => true,
            IAddressOfOperation => true,
            IArgumentOperation { Parameter.RefKind: not RefKind.None, Parent: { } call } => ReturnsReference(call),
            IInvocationOperation call => call.Instance == reference && ReturnsReference(call),
            _ => false
        };
    }

    /// <summary>Whether a call returns a reference or a <c>ref struct</c>, which may hold one.</summary>
    private static bool ReturnsReference(IOperation call) =>
        call.Type is { IsRefLikeType: true } ||
        call is IInvocationOperation { TargetMethod: var method } &&
        (method.ReturnsByRef || method.ReturnsByRefReadonly);

    /// <summary>Whether a Visual Basic body goes on after an error, without a statement that jumps.</summary>
    public static bool ResumesAfterErrors(SyntaxNode syntax) => syntax.Language == LanguageNames.VisualBasic &&
        syntax.DescendantNodesAndSelf().Any(node => node is VisualBasicSyntax.OnErrorGoToStatementSyntax or
            VisualBasicSyntax.OnErrorResumeNextStatementSyntax);

    /// <summary>The graph of the body that declares the parameter, a local function's own one included.</summary>
    private static ControlFlowGraph? GraphOf(IOperation root, IParameterSymbol parameter)
    {
        try
        {
            var graph = root switch
            {
                IMethodBodyOperation body => ControlFlowGraph.Create(body),
                IConstructorBodyOperation body => ControlFlowGraph.Create(body),
                IBlockOperation block => ControlFlowGraph.Create(block),
                _ => null
            };
            return graph is null ||
                   parameter.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.LocalFunction } local
                ? graph
                : LocalFunctionGraph(graph, local);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException
                                       or InsufficientExecutionStackException)
        {
            return null;
        }
    }

    private static ControlFlowGraph? LocalFunctionGraph(ControlFlowGraph graph, IMethodSymbol local)
    {
        foreach (var candidate in graph.LocalFunctions)
        {
            var nested = graph.GetLocalFunctionControlFlowGraph(candidate);
            if (SymbolEqualityComparer.Default.Equals(candidate, local.OriginalDefinition))
            {
                return nested;
            }

            if (LocalFunctionGraph(nested, local) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    private static HashSet<SyntaxNode> Analyze(ControlFlowGraph graph, IParameterSymbol parameter)
    {
        var scan = new Scan(parameter);
        var entered = new bool[graph.Blocks.Length];
        var left = new bool[graph.Blocks.Length];
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var block in graph.Blocks)
            {
                var holds = entered[block.Ordinal] = EntryHolds(block, entered, left);
                holds = scan.Run(block, holds, record: false);
                changed |= holds != left[block.Ordinal];
                left[block.Ordinal] = holds;
            }
        }

        foreach (var block in graph.Blocks)
        {
            scan.Run(block, entered[block.Ordinal], record: true);
        }

        scan.Overwritten.ExceptWith(scan.Held);
        return scan.Overwritten;
    }

    /// <summary>
    ///     Whether the incoming value may still be there when a block starts. A handler starts with
    ///     what its try block started with, since it can be entered from anywhere in that block.
    /// </summary>
    private static bool EntryHolds(BasicBlock block, bool[] entered, bool[] left)
    {
        if (block.Predecessors.Length > 0)
        {
            return block.Predecessors.Any(branch => left[branch.Source.Ordinal]);
        }

        for (var region = block.EnclosingRegion; region is not null; region = region.EnclosingRegion)
        {
            if (region.Kind is ControlFlowRegionKind.Catch or ControlFlowRegionKind.Filter or
                    ControlFlowRegionKind.Finally or ControlFlowRegionKind.FilterAndHandler &&
                region.EnclosingRegion is { } statement)
            {
                return entered[statement.FirstBlockOrdinal];
            }
        }

        return true;
    }

    /// <summary>One walk over the operations of a block in the order they run.</summary>
    private sealed class Scan(IParameterSymbol parameter)
    {
        // The captures that stand for the parameter, as the target of `s = flag ? "a" : "b"`.
        private readonly HashSet<CaptureId> _captures = [];

        public HashSet<SyntaxNode> Overwritten { get; } = [];
        public HashSet<SyntaxNode> Held { get; } = [];

        public bool Run(BasicBlock block, bool holds, bool record)
        {
            foreach (var operation in block.Operations)
            {
                holds = Visit(operation, holds, record);
            }

            return block.BranchValue is { } value ? Visit(value, holds, record) : holds;
        }

        private bool Visit(IOperation operation, bool holds, bool record)
        {
            foreach (var child in operation.ChildOperations)
            {
                holds = Visit(child, holds, record);
            }

            switch (operation)
            {
                case IParameterReferenceOperation read when Names(read):
                    Read(read, holds, record);
                    return holds;
                case ISimpleAssignmentOperation { IsRef: false } write when Names(write.Target):
                    return false;
                case IFlowCaptureOperation capture when Names(capture.Value):
                    _captures.Add(capture.Id);
                    return holds;
                default:
                    return holds;
            }
        }

        private bool Names(IOperation operation) => operation switch
        {
            IParameterReferenceOperation reference =>
                SymbolEqualityComparer.Default.Equals(reference.Parameter, parameter),
            IFlowCaptureReferenceOperation capture => _captures.Contains(capture.Id),
            _ => false
        };

        private void Read(IParameterReferenceOperation read, bool holds, bool record)
        {
            var isTarget = read.Parent is ISimpleAssignmentOperation assignment && assignment.Target == read;
            if (record && !isTarget)
            {
                (holds ? Held : Overwritten).Add(read.Syntax);
            }
        }
    }
}
