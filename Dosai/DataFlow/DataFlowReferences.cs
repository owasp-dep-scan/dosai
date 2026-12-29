using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Depscan.DataFlow;

// Managed references in the two interpreters of the IL data-flow pass. A by-reference parameter
// holds the taint of what it points at. Loading it gives that value, with an origin that says which
// slot it refers to, so a write through the reference replaces the slot's taint on this path (see
// RetainsReferences for when it only adds to it). A callee that takes the reference may write the
// same slot, which keeps what it held.
public static partial class DataFlowAnalyzer
{
    /// <summary>An interpreter state whose locals and arguments a reference can point at.</summary>
    private interface IReferenceState<TTaint> where TTaint : class
    {
        Dictionary<int, TTaint?> Locals { get; }
        Dictionary<int, TTaint?> Arguments { get; }
        (TTaint? Taint, int? Origin) PopWithOrigin();
    }

    /// <summary>
    ///     A local or argument slot that a reference points at. As the origin of a stack value it is
    ///     negative, which keeps it apart from the IL offsets that name constructed objects.
    /// </summary>
    private readonly record struct ByRefSlot(bool IsArgument, int Index)
    {
        /// <summary>The origin of a value whose paths disagree on where it came from.</summary>
        public const int Conflicting = int.MinValue;

        public int Origin => (IsArgument ? -1 : -2) - 2 * Index;

        public static ByRefSlot? FromOrigin(int? origin) => origin is { } value && value < 0 && value != Conflicting
            ? new ByRefSlot(value % 2 != 0, (-value - 1) / 2)
            : null;

        public TTaint? Read<TTaint>(IReferenceState<TTaint> state) where TTaint : class =>
            (IsArgument ? state.Arguments : state.Locals).GetValueOrDefault(Index);

        public void Write<TTaint>(IReferenceState<TTaint> state, TTaint? taint) where TTaint : class =>
            (IsArgument ? state.Arguments : state.Locals)[Index] = taint;
    }

    /// <summary>The origin when it names a constructed object, which a reference does not.</summary>
    private static int? ObjectOrigin(int? origin) => origin is >= 0 ? origin : null;

    /// <summary>
    ///     The IL argument indexes of a method that hold references: its <c>ref</c>, <c>out</c> and
    ///     <c>in</c> parameters, and <c>this</c> in a value type.
    /// </summary>
    private static HashSet<int> ByRefArguments(MetadataReader reader, MethodDefinition method)
    {
        var signature = ReadSignatureInfo(reader, method.Signature, method.Attributes);
        var first = signature.HasThis ? 1 : 0;
        var arguments = signature.ParameterTypes
            .Select((type, index) => (type, index))
            .Where(parameter => parameter.type.EndsWith('&'))
            .Select(parameter => parameter.index + first)
            .ToHashSet();
        if ((method.Attributes & MethodAttributes.Static) == 0 && IsValueType(reader, method.GetDeclaringType()))
        {
            arguments.Add(0);
        }

        return arguments;
    }

    private static bool IsValueType(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var baseType = reader.GetTypeDefinition(handle).BaseType;
        return baseType.Kind == HandleKind.TypeReference &&
               reader.GetTypeReference((TypeReferenceHandle)baseType) is var reference &&
               reader.GetString(reference.Namespace) == "System" &&
               reader.GetString(reference.Name) is "ValueType" or "Enum";
    }

    /// <summary>
    ///     Applies a write through a reference: <c>stind</c>, <c>stobj</c>, <c>cpobj</c> or
    ///     <c>initobj</c>. An address that names no slot (a field, an array element) writes
    ///     nothing. A write to an argument slot replaces its value, unless <paramref name="keep" />
    ///     joins the two. False for every other instruction.
    /// </summary>
    private static bool TryWriteThroughReference<TTaint>(OpCode opCode, IReferenceState<TTaint> state,
        Func<TTaint?, int?, ByRefSlot?> targetOf, Func<TTaint?, TTaint?, TTaint?>? keep)
        where TTaint : class
    {
        TTaint? value;
        if (opCode == OpCodes.Initobj)
        {
            value = null;
        }
        else if (opCode == OpCodes.Cpobj)
        {
            var (source, sourceOrigin) = state.PopWithOrigin();
            value = targetOf(source, sourceOrigin) is { } from ? from.Read(state) : source;
        }
        else if (IsIndirectStore(opCode))
        {
            value = state.PopWithOrigin().Taint;
        }
        else
        {
            return false;
        }

        var (address, addressOrigin) = state.PopWithOrigin();
        if (targetOf(address, addressOrigin) is { } target)
        {
            target.Write(state, target.IsArgument && keep is not null ? keep(target.Read(state), value) : value);
        }

        return true;
    }

    /// <summary>The slot an operand of the body interpreter refers to, by its address marker or its origin.</summary>
    private static ByRefSlot? TargetOf(AssemblyTaint? taint, int? origin) => taint switch
    {
        { LocalSlot: { } local } => new ByRefSlot(false, local),
        { ArgumentSlot: { } argument } => new ByRefSlot(true, argument),
        _ => ByRefSlot.FromOrigin(origin)
    };

    private static ByRefSlot? SummaryTargetOf(AssemblySummaryTaint? taint, int? origin) =>
        ByRefSlot.FromOrigin(origin);

    /// <summary>
    ///     Writes what a call leaves in the slots it takes by reference. A local takes the value; an
    ///     argument keeps what it held beside it, since the callee need not write what it is given.
    /// </summary>
    private static void WriteCallTargets<TTaint>(IReferenceState<TTaint> state, List<ByRefSlot?> targets,
        TTaint? written, Func<TTaint?, TTaint?, TTaint?> join)
        where TTaint : class
    {
        foreach (var target in targets)
        {
            target?.Write(state, target.Value.IsArgument ? join(target.Value.Read(state), written) : written);
        }
    }

    /// <summary>
    ///     Pops a call's operand as a value. A reference gives the value its slot holds now, and the
    ///     slot is returned as <c>Target</c>, which is what the callee may write.
    /// </summary>
    private static (TTaint? Taint, int? Origin, ByRefSlot? Target) PopOperand<TTaint>(IReferenceState<TTaint> state,
        Func<TTaint?, int?, ByRefSlot?> targetOf)
        where TTaint : class
    {
        var (taint, origin) = state.PopWithOrigin();
        var target = targetOf(taint, origin);
        return ByRefSlot.FromOrigin(origin) is { } slot ? (slot.Read(state), null, target) : (taint, origin, target);
    }

    /// <summary>What an operand gives in the summary interpreter: a reference gives what its slot holds now.</summary>
    private static AssemblySummaryTaint? ReadHeld(AssemblySummaryState state, AssemblySummaryTaint? taint,
        int? origin) =>
        ByRefSlot.FromOrigin(origin) is { } slot ? slot.Read(state) : taint;

    /// <summary>The stack of the summary interpreter, with the value of its slot for each reference on it.</summary>
    private static List<AssemblySummaryTaint?> ReferredValues(AssemblySummaryState state) =>
        state.Stack.Select((taint, index) =>
            ByRefSlot.FromOrigin(state.Origins[index]) is { } slot ? slot.Read(state) : taint).ToList();

    /// <summary>The origins a method starts with: each by-reference argument refers to its own slot.</summary>
    private static void SeedByRefOrigins(Dictionary<int, int> origins, HashSet<int> byRefArguments)
    {
        foreach (var argument in byRefArguments)
        {
            origins[argument] = new ByRefSlot(true, argument).Origin;
        }
    }

    /// <summary>The sources and fields a return leaves in the by-reference parameters, for the summary.</summary>
    private static void RecordRefWrites(AssemblySummaryState state, AssemblyMethodSummary summary,
        HashSet<int> byRefArguments, bool hasThis)
    {
        foreach (var argument in byRefArguments)
        {
            var parameter = hasThis ? argument - 1 : argument;
            var written = state.Arguments.GetValueOrDefault(argument);
            foreach (var source in written?.Sources ?? [])
            {
                summary.AddRefSource(parameter, source);
            }

            foreach (var field in written?.Fields ?? [])
            {
                summary.AddRefField(parameter, field);
            }
        }
    }

    /// <summary>
    ///     Leaves the fields a callee writes through its by-reference parameters in the slots the call
    ///     passed. A field of the callee's receiver is one of the caller's own receiver only when the two
    ///     are the same object.
    /// </summary>
    private static void WriteRefFields(AssemblyMethodSummary callee, List<ByRefSlot?> targets,
        AssemblySummaryState state, bool isOwnReceiver)
    {
        foreach (var (parameter, field) in callee.RefFields)
        {
            if (targets.ElementAtOrDefault(parameter) is { } slot)
            {
                var read = field with { OnReceiver = field.OnReceiver && isOwnReceiver };
                slot.Write(state, JoinTaint(slot.Read(state), new AssemblySummaryTaint([], [read])));
            }
        }
    }

    /// <summary>
    ///     What a field that a callee read holds at the call: the value in the object this method created,
    ///     else the last one this method stored, else, with <paramref name="readsStoredTaint" />, what any
    ///     method stored.
    /// </summary>
    private static AssemblyTaint? CalleeFieldTaint(AssemblyFieldRef field, int? receiverOrigin,
        AssemblyMethodState state, AssemblyDataFlowContext context, bool readsStoredTaint)
    {
        if (field.OnReceiver && receiverOrigin is { } owner &&
            state.InstanceFields.TryGetValue((owner, field.Symbol), out var instance))
        {
            return instance.Taint;
        }

        if (state.Fields.TryGetValue(field.Symbol, out var local)) return local;
        return readsStoredTaint && context.TryGetFieldTaint(field.Key, out var stored) ? stored : null;
    }

    /// <summary>
    ///     Whether a method may keep a reference it was given where the interpreters do not follow
    ///     it: a pointer, a call that returns a reference or may return a <c>ref struct</c> that
    ///     holds one, or a <c>ref</c> field. A write through a by-reference parameter of such a
    ///     method joins the value it had, since that value may come back through the other name.
    /// </summary>
    private static bool RetainsReferences(MetadataReader reader, IReadOnlyList<AssemblyInstruction> instructions)
    {
        foreach (var instruction in instructions)
        {
            var opCode = instruction.OpCode;
            if (opCode == OpCodes.Conv_U || opCode == OpCodes.Conv_I || opCode == OpCodes.Calli)
            {
                return true;
            }

            if (instruction.Operand is not int token)
            {
                continue;
            }

            if ((opCode == OpCodes.Call || opCode == OpCodes.Callvirt || opCode == OpCodes.Newobj) &&
                ResolveMember(reader, token) is { } member && MayKeepReference(member, opCode == OpCodes.Newobj) ||
                opCode == OpCodes.Stfld && IsRefField(reader, token))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MayKeepReference(AssemblyMemberInfo member, bool constructs) =>
        member.ReturnType.EndsWith('&') ||
        member.ParameterTypes?.Any(type => type.EndsWith('&')) == true &&
        (constructs || member.ReturnType is not ("void" or "bool" or "int" or "long" or "string" or "object"));

    private static bool IsRefField(MetadataReader reader, int token)
    {
        try
        {
            var handle = MetadataTokens.EntityHandle(token);
            var signature = handle.Kind switch
            {
                HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)handle).Signature,
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)handle).Signature,
                _ => default
            };
            if (signature.IsNil)
            {
                return false;
            }

            var blob = reader.GetBlobReader(signature);
            blob.ReadSignatureHeader();
            return blob.ReadCompressedInteger() == (int)SignatureTypeCode.ByReference;
        }
        catch (Exception ex) when (ex is BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }
}
