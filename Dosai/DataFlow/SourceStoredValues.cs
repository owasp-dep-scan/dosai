using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// Values that the source pass follows into an object and out of it again: a builder, a collection or an array.
public static partial class DataFlowAnalyzer
{
    private static bool KeepsArguments(IInvocationOperation call) =>
        StoringCalls.KeepsArguments(TypeName(call.TargetMethod.ContainingType), call.TargetMethod.Name);

    private static IEnumerable<IArgumentOperation> KeptArguments(IInvocationOperation call) =>
        KeepsArguments(call)
            ? call.Arguments.Where(argument =>
                StoringCalls.KeepsParameter(call.TargetMethod.Name, argument.Parameter?.Name))
            : [];

    private static string TypeName(ITypeSymbol? type) =>
        Normalize(type?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? string.Empty);

    private static bool IsElement(IOperation operation) => operation is IArrayElementReferenceOperation or
        IPropertyReferenceOperation { Property.IsIndexer: true, Instance: not null };

    /// <summary>
    ///     The variable or member that an expression reaches its object through: <c>made</c> in
    ///     <c>made.Append(first).Append(second)</c>, <c>rows</c> in <c>rows[0][1]</c>.
    /// </summary>
    private static IOperation HolderOf(IOperation operation)
    {
        while (true)
        {
            operation = Accessed(operation);
            switch (operation)
            {
                case IConversionOperation conversion:
                    operation = conversion.Operand;
                    break;
                case IArrayElementReferenceOperation element:
                    operation = element.ArrayReference;
                    break;
                case IPropertyReferenceOperation { Property.IsIndexer: true, Instance: { } container }:
                    operation = container;
                    break;
                case IInvocationOperation { Instance: { } receiver, TargetMethod: var method }
                    when StoringCalls.ReturnsReceiver(TypeName(method.ContainingType), TypeName(method.ReturnType)):
                    operation = receiver;
                    break;
                default:
                    return operation;
            }
        }
    }

    private static bool IsByReference(CallArgument argument) =>
        argument.Parameter is { RefKind: RefKind.Out or RefKind.Ref };

    private sealed partial class DataFlowSummaryCollector
    {
        private void RecordStoredArguments(IInvocationOperation call)
        {
            if (call.Instance is not { } receiver)
            {
                return;
            }

            foreach (var argument in KeptArguments(call))
            {
                PutInto(receiver, Derive(argument.Value));
            }
        }

        private void RecordFilledArguments(DataFlowMethodSummary callee, IReadOnlyList<CallArgument> arguments)
        {
            foreach (var filled in arguments.Where(argument => !IsByReference(argument)))
            {
                if (callee.OutParameterInputs.TryGetValue(filled.Index, out var inputs))
                {
                    foreach (var argument in arguments.Where(argument => inputs.Contains(argument.Index)))
                    {
                        PutInto(filled.Value, Derive(argument.Value));
                    }
                }

                if (callee.OutSourceCategories.TryGetValue(filled.Index, out var categories))
                {
                    var value = new Derivation();
                    value.AddSources(categories, callee.OutSourceConfidence.GetValueOrDefault(filled.Index, "Medium"));
                    PutInto(filled.Value, value);
                }
            }
        }

        private void PutInto(IOperation target, Derivation value)
        {
            if (_currentMethod is null || value.IsEmpty)
            {
                return;
            }

            var holder = HolderOf(target);
            if (ReceiverMemberKey(holder, _currentMethod) is { } memberKey)
            {
                // Code that has nothing to do with this method uses a member of the framework, such as Session.
                if (GetReferencedSymbol(holder) is { DeclaringSyntaxReferences.IsEmpty: false } member)
                {
                    RecordMemberWrite(memberKey, member, value);
                }
            }
            else if (holder is ILocalReferenceOperation { Local: var local })
            {
                DeriveLocal(local, value);
            }
            else if (holder is IParameterReferenceOperation parameter)
            {
                DeriveLocal(parameter.Parameter, value);
                // A parameter that the method assigned refers to another object than the caller's.
                if (!Overwrites.IsOverwritten(parameter))
                {
                    RecordFilledParameter(ParameterIndex(_currentMethod, parameter.Parameter), value);
                }
            }
        }

        private void RecordFilledParameter(int index, Derivation value)
        {
            if (index < 0)
            {
                return;
            }

            var inputs = value.Parameters.Where(input => input != index).ToList();
            if (inputs.Count > 0)
            {
                AddOutInputs(GetSummary(_currentMethod!), index, inputs);
            }

            if (value.SourcesLeft.Count > 0)
            {
                AddOutSources(GetSummary(_currentMethod!), index, value.SourcesLeft, value.SourceConfidence);
            }
        }
    }

    private sealed partial class DataFlowOperationWalker
    {
        private void PropagateStoredArguments(IInvocationOperation call)
        {
            if (call.Instance is { } receiver &&
                Combine(KeptArguments(call).Select(argument => GetTaint(argument.Value))) is { } stored)
            {
                PutInto(receiver, stored, call.Syntax);
            }
        }

        private void PropagateElementStore(IOperation target, TaintTrace value, SyntaxNode syntax)
        {
            var holder = HolderOf(target);
            if (TaintKey(holder) is null || GetReferencedSymbol(holder) is not { } symbol)
            {
                return;
            }

            var node = graph.AddNode("Assignment", symbol.Name, syntax, model, basePath, sourceFilePath, _currentMethod,
                isSource: false, isSink: false, matchedPatterns: [], category: null, symbol: symbol.ToDisplayString(),
                typeName: GetSymbolType(symbol), code: SyntaxText(syntax));
            graph.AddEdges(value.LastSteps, node.Id, "ElementStore", syntax, sourceFilePath, symbol.Name);
            PutInto(holder, value.Append(node.Id), syntax);
        }

        private void PropagateFilledArguments(IOperation call, IMethodSymbol? target,
            IReadOnlyList<CallArgument> arguments)
        {
            if (target is null || !TryGetSummary(StaticForm(target), out var summary))
            {
                return;
            }

            foreach (var filled in arguments.Where(argument => !IsByReference(argument)))
            {
                var holder = HolderOf(filled.Value);
                if (TaintKey(holder) is null || GetReferencedSymbol(holder) is not { } symbol)
                {
                    continue;
                }

                if (summary.OutParameterInputs.TryGetValue(filled.Index, out var inputs) &&
                    Combine(arguments.Where(argument => inputs.Contains(argument.Index))
                        .Select(argument => GetTaint(argument.Value))) is { } value)
                {
                    PutInto(filled.Value, PassedOut(value, filled, symbol), call.Syntax);
                }
                else if (PassedOutSource(summary, filled, symbol) is { } source)
                {
                    PutInto(filled.Value, source, call.Syntax);
                }
            }
        }

        /// <summary>The object holds the value from here on, beside what it held.</summary>
        private void PutInto(IOperation target, TaintTrace value, SyntaxNode at)
        {
            if (TaintKey(HolderOf(target)) is { } key)
            {
                _flow.Taint(key, Join([_flow[key], new HeldValue(value, IsClean: false)], at).Taint!);
            }
        }
    }
}
