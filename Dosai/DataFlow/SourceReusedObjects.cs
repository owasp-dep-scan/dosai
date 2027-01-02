using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// Objects that a method goes on with after the variable that referred to them ended or was assigned. The walk follows
// no object into a collection or to another name, so what a member holds stays under the name of the variable: two
// loops over the same rows mostly give their variables one name.
public static partial class DataFlowAnalyzer
{
    // What went into a list, an array or a builder of an object outlives an assignment of the variable as well: a
    // method comes by the same object again in more ways than the walk can tell from another object.
    private static string ListsOf(string key) => $"{key} lists";

    private sealed partial class DataFlowOperationWalker
    {
        private bool _hasLists;

        /// <summary>What a member holds on its receiver, or what went into its list before that changed.</summary>
        private TaintTrace? MemberTaint(string? key)
        {
            if (key is null || _flow[key].IsClean)
            {
                return null;
            }

            return _flow.TaintOf(key) ?? (_hasLists ? _flow.TaintOf(ListsOf(key)) : null);
        }

        private void KeepList(string key, TaintTrace taint, SyntaxNode at)
        {
            if (!key.Contains('@', StringComparison.Ordinal))
            {
                return;
            }

            _hasLists = true;
            var (held, others) = (new HeldValue(taint, IsClean: false), _flow[ListsOf(key)]);
            _flow.Taint(ListsOf(key), IsMore(held, others) ? Join([others, held], at).Taint! : taint);
        }

        private void ReplaceList(string key, TaintTrace taint, SyntaxNode at)
        {
            if (_flow.TaintOf(ListsOf(key)) is null)
            {
                return;
            }

            _flow.Forget(ListsOf(key));
            KeepList(key, taint, at);
        }

        private void CleanMember(string key)
        {
            _flow.Clean(key);
            _flow.Forget(ListsOf(key));
        }

        private void ForgetMember(string key)
        {
            _flow.Forget(key);
            _flow.Forget(ListsOf(key));
        }

        /// <summary>Another row does not hold what the rounds before gave theirs.</summary>
        private void BeginNextRow(string variable, FlowPath before)
        {
            var (member, list) = ($"@{variable}", $"@{ListsOf(variable)}");
            foreach (var (key, change) in before.Changes)
            {
                if (key.EndsWith(member, StringComparison.Ordinal) || key.EndsWith(list, StringComparison.Ordinal))
                {
                    _flow.Restore(key, change.Before);
                }
            }

            _flow.CleanMembersOf(variable).ForEach(_flow.Forget);
        }

        private void ReplaceObject(ISymbol variable, IOperation value)
        {
            if (!IsVariable(variable) || !IsOwnObject(value, variable))
            {
                _flow.ForgetMembersOf(SymbolKey(variable));
            }
        }

        private static bool IsVariable(ISymbol symbol) => symbol is ILocalSymbol or IParameterSymbol;

        private static bool IsOwnObject(IOperation value, ISymbol variable) => Strip(value) switch
        {
            IWithOperation copy => IsOwnObject(copy.Operand, variable),
            var single => RefersTo(single, variable)
        };

        private static bool RefersTo(IOperation operation, ISymbol variable) =>
            SymbolEqualityComparer.Default.Equals(GetReferencedSymbol(operation), variable);
    }
}
