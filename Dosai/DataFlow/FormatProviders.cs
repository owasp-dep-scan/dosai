using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Depscan.DataFlow;

// A format provider the program wrote can be asked to write a value itself, and can then raise it, so no
// call that is given one is safe (OperandSafeMembers.cs). The parts of an interpolated string are written
// by calls of their own, which use the provider that the string's handler was made with.
public static partial class DataFlowAnalyzer
{
    private const string FormatProvider = "System.IFormatProvider";
    private const string AppendPart = "AppendFormatted";
    private const string AsyncStateMachine = "System.Runtime.CompilerServices.IAsyncStateMachine";

    private static readonly HashSet<string> FrameworkFormatProviders = new(StringComparer.Ordinal)
    {
        "System.Globalization.CultureInfo", "System.Globalization.NumberFormatInfo",
        "System.Globalization.DateTimeFormatInfo"
    };

    private static bool UsesOwnFormatProvider(IOperation call)
    {
        var part = call.Parent as IInterpolatedStringAppendOperation;
        if (part is null && call is IInvocationOperation
                { TargetMethod.Name: AppendPart, Instance.Type: { } receiver } &&
            FrameworkInterpolationHandlers.Contains(Describe(receiver).Name))
        {
            // A handler that the program makes itself is not followed to its constructor.
            return true;
        }

        var given = part is null ? call : CallGivenStringWith(part);
        var arguments = given switch
        {
            IInvocationOperation invocation => invocation.Arguments,
            IObjectCreationOperation creation => creation.Arguments,
            _ => []
        };
        return arguments.Any(argument => argument.Parameter is { } parameter &&
            Describe(parameter.Type).Name == FormatProvider && !IsFrameworkFormatProvider(argument.Value));
    }

    private static IOperation? CallGivenStringWith(IInterpolatedStringAppendOperation part)
    {
        IOperation? holder = part;
        while (holder is not (null or IInterpolatedStringHandlerCreationOperation))
        {
            holder = holder.Parent;
        }

        return holder?.Parent is IArgumentOperation argument ? argument.Parent : null;
    }

    private static bool IsFrameworkFormatProvider(IOperation value)
    {
        while (value.ConstantValue is not { HasValue: true, Value: null } &&
               !(value.Type is { } type && FrameworkFormatProviders.Contains(Describe(type).Name)))
        {
            if (value is not IConversionOperation { OperatorMethod: null } conversion) return false;
            value = conversion.Operand;
        }

        return true;
    }

    private static bool UsesOwnFormatProvider(MetadataReader reader, AssemblyInstruction instruction,
        AssemblyDataFlowContext context, OperandOrigins origins, int instructionIndex)
    {
        CalledMember? CalledBy(AssemblyInstruction call) => IsCall(call.OpCode) && call.Operand is int token
            ? context.CalledMemberOf(reader, token, call.Constrained)
            : null;

        return CalledBy(instruction) is { } called &&
            (!TakesFrameworkHandler(called) && origins.IsGivenOwnFormatProvider(instructionIndex, called) ||
             FrameworkInterpolationHandlers.Contains(called.Type.Name) &&
             origins.WritesPartWithOwnFormatProvider(instructionIndex, CalledBy));
    }

    private static bool IsCall(OpCode opCode) =>
        opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj;

    private sealed partial class OperandOrigins
    {
        /// <summary>A walk back from each load would otherwise cost the square of the method's length.</summary>
        private const int MaxInstructionsBack = 1_000;

        private readonly record struct Variable(bool IsField, int LocalOrToken);

        private HashSet<int>? _partsWithOwnProvider;
        private HashSet<Variable>? _variablesWithATakenAddress;

        public bool IsGivenOwnFormatProvider(int at, CalledMember called) =>
            Enumerable.Range(0, called.Parameters.Count).Any(parameter =>
                called.Parameters[parameter].Name == FormatProvider &&
                !EveryPusher(at, called.Parameters.Count - 1 - parameter,
                    load => LoadsFrameworkFormatProvider(load, []), MaxInstructionsBack));

        public bool WritesPartWithOwnFormatProvider(int at, Func<AssemblyInstruction, CalledMember?> calledBy) =>
            (_partsWithOwnProvider ??= PartsWithOwnFormatProvider(calledBy)).Contains(at);

        /// <summary>
        ///     The compiler keeps the handler of a string in a local, which it may use again for the next one, and
        ///     in a field when a part of the string awaits.
        /// </summary>
        private HashSet<int> PartsWithOwnFormatProvider(Func<AssemblyInstruction, CalledMember?> calledBy)
        {
            var parts = new HashSet<int>();
            var hasOwnProvider = new Dictionary<Variable, bool>();
            for (var index = 0; index < instructions.Count; index++)
            {
                if (calledBy(instructions[index]) is not { } called ||
                    !FrameworkInterpolationHandlers.Contains(called.Type.Name))
                {
                    continue;
                }

                if (called.Name == ".ctor" && VariableMade(index, called) is { } made)
                {
                    hasOwnProvider[made] = IsGivenOwnFormatProvider(index, called);
                }
                else if (called.Name == ".ctor")
                {
                    // This handler may lie in any of the variables, put there through a reference.
                    hasOwnProvider.Clear();
                }
                else if (called.Name == AppendPart &&
                         !EveryPusher(index, called.Parameters.Count, load => VariableAddressed(load) is { } handler &&
                             hasOwnProvider.TryGetValue(handler, out var isOwn) && !isOwn, MaxInstructionsBack))
                {
                    parts.Add(index);
                }
            }

            return parts;
        }

        private Variable? VariableMade(int at, CalledMember constructor)
        {
            if (instructions[at].OpCode == OpCodes.Newobj)
            {
                return at + 1 < instructions.Count ? VariableStored(instructions[at + 1]) : null;
            }

            Variable? variable = null;
            EveryPusher(at, constructor.Parameters.Count, load => (variable = VariableAddressed(load)) is not null,
                MaxInstructionsBack);
            return variable;
        }

        /// <summary>
        ///     The compiler keeps the provider of an interpolated string in a variable of the interface's type, a
        ///     local or a field of an async method's state machine, and may use it again for another provider.
        /// </summary>
        private bool LoadsFrameworkFormatProvider(AssemblyInstruction load, HashSet<(int At, Variable Of)> followed)
        {
            if (load.OpCode == OpCodes.Ldnull ||
                StaticTypeOf(load) is { } type && FrameworkFormatProviders.Contains(type))
            {
                return true;
            }

            _variablesWithATakenAddress ??= instructions.Select(VariableAddressed).OfType<Variable>().ToHashSet();
            return VariableLoaded(load) is { } variable && !_variablesWithATakenAddress.Contains(variable) &&
                instructionIndexByOffset.TryGetValue(load.Offset, out var at) &&
                HoldsFrameworkFormatProvider(variable, at, followed);
        }

        private bool HoldsFrameworkFormatProvider(Variable variable, int at,
            HashSet<(int At, Variable Of)> followed)
        {
            var pending = new Stack<int>([at]);
            while (pending.TryPop(out var index))
            {
                var arrivals = ArrivalsAt(index);
                if (arrivals.Count == 0 && index > 0)
                {
                    // The start of an exception handler: what the variable held there is not followed.
                    return false;
                }

                foreach (var from in arrivals.Where(from => followed.Add((from, variable))))
                {
                    // Control leaves a try through its finally block, whose stores the arrivals do not show.
                    if (instructions[from].OpCode == OpCodes.Leave || instructions[from].OpCode == OpCodes.Leave_S ||
                        followed.Count > MaxInstructionsBack)
                    {
                        return false;
                    }

                    if (VariableStored(instructions[from]) != variable)
                    {
                        pending.Push(from);
                    }
                    else if (!EveryPusher(from, 0, stored => LoadsFrameworkFormatProvider(stored, followed)))
                    {
                        return false;
                    }
                }
            }

            return true;
        }

        private static Variable? VariableAddressed(AssemblyInstruction load) =>
            TryGetLdlocaIndex(load.OpCode, load.Operand, out var local) ? new Variable(IsField: false, local)
            : load.OpCode == OpCodes.Ldflda && load.Operand is int field ? new Variable(IsField: true, field)
            : null;

        private static Variable? VariableStored(AssemblyInstruction store) =>
            TryGetStlocIndex(store.OpCode, store.Operand, out var local) ? new Variable(IsField: false, local)
            : store.OpCode == OpCodes.Stfld && store.Operand is int field ? new Variable(IsField: true, field)
            : null;

        /// <summary>What a load reads, null for a field that may hold what another method or call stored.</summary>
        private Variable? VariableLoaded(AssemblyInstruction load) =>
            TryGetLdlocIndex(load.OpCode, load.Operand, out var local) ? new Variable(IsField: false, local)
            : load.OpCode == OpCodes.Ldfld && load.Operand is int field && IsKeptOverAwait(field)
                ? new Variable(IsField: true, field)
            : null;

        /// <summary>
        ///     Whether the field holds a local of an async method, and not a parameter, which the method's caller
        ///     fills. The stores before an await lead to the code after it as well, when there is nothing to wait
        ///     for, but those before a <c>yield return</c> do not.
        /// </summary>
        private bool IsKeptOverAwait(int field)
        {
            if (MetadataTokens.EntityHandle(field) is not { Kind: HandleKind.FieldDefinition } handle)
            {
                return false;
            }

            var definition = reader.GetFieldDefinition((FieldDefinitionHandle)handle);
            return reader.GetString(definition.Name).StartsWith('<') &&
                reader.GetTypeDefinition(definition.GetDeclaringType()).GetInterfaceImplementations()
                    .Select(implementation => reader.GetInterfaceImplementation(implementation).Interface)
                    .Select(implemented => ResolveMemberParent(reader, implemented))
                    .SequenceEqual([AsyncStateMachine]);
        }
    }
}
