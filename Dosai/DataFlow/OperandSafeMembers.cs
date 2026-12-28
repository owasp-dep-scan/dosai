using System.Text.RegularExpressions;

namespace Depscan.DataFlow;

// The calls that hand nothing to a catch clause: no exception they raise holds their operands.
// Both passes ask. Most are calls the compiler writes by itself (Roslyn's WellKnownMember and
// SpecialMember tables), where the source shows no call at all.
public static partial class DataFlowAnalyzer
{
    /// <summary>
    ///     The type of a parameter or receiver, as far as the table asks: its namespace and name
    ///     without arity, whether it is a value whose text the framework writes without an
    ///     exception that holds it, and the type argument of a <c>Nullable</c> or a span.
    /// </summary>
    private sealed record OperandShape(string Name, bool IsPlainValue, OperandShape? Argument = null)
    {
        public bool IsPlainValueOrText => IsPlainValue || Name is "System.String";

        /// <summary>A named type with at most one type argument that matters here.</summary>
        public static OperandShape Of(string name, OperandShape? argument = null, bool isEnum = false) =>
            new(name, isEnum || PlainValueTypes.Contains(name)
                || name == "System.Nullable" && argument is { IsPlainValue: true }, argument);
    }

    /// <summary>A called member: its declaring type, its name without type arguments and its parameter types.</summary>
    private sealed record CalledMember(OperandShape Type, string Name, IReadOnlyList<OperandShape> Parameters);

    /// <summary>
    ///     The value types, and <see cref="Enum" />, whose <c>ToString</c> puts no value into an
    ///     exception, whatever its format. An enum, and a <c>Nullable</c> of any of these, count the same.
    /// </summary>
    private static readonly HashSet<string> PlainValueTypes = new(StringComparer.Ordinal)
    {
        "System.Boolean", "System.Char", "System.SByte", "System.Byte", "System.Int16", "System.UInt16",
        "System.Int32", "System.UInt32", "System.Int64", "System.UInt64", "System.IntPtr", "System.UIntPtr",
        "System.Int128", "System.UInt128", "System.Half", "System.Single", "System.Double", "System.Decimal",
        "System.Numerics.BigInteger", "System.Text.Rune", "System.Guid", "System.DateTime",
        "System.DateTimeOffset", "System.DateOnly", "System.TimeOnly", "System.TimeSpan", "System.Enum"
    };

    private const string DefaultInterpolationHandler =
        "System.Runtime.CompilerServices.DefaultInterpolatedStringHandler";

    /// <summary>
    ///     The framework's handlers of interpolated strings. A handler the program wrote is its own
    ///     code, so its calls hand over what they are given.
    /// </summary>
    private static readonly HashSet<string> FrameworkInterpolationHandlers = new(StringComparer.Ordinal)
    {
        DefaultInterpolationHandler,
        "System.Text.StringBuilder.AppendInterpolatedStringHandler",
        "System.MemoryExtensions.TryWriteInterpolatedStringHandler",
        "System.Text.Unicode.Utf8.TryWriteInterpolatedStringHandler"
    };

    /// <summary>How the C# compiler names an anonymous type; Visual Basic writes <c>VB$AnonymousType_</c>.</summary>
    private const string AnonymousTypeName = "<>f__AnonymousType";

    /// <summary>The safe members by declaring type; <see cref="NeverRaisesItsOperands" /> adds the rest.</summary>
    private static readonly Dictionary<string, Func<CalledMember, bool>> SafeMembers = new(StringComparer.Ordinal)
    {
        ["System.String"] = member => member.Name is "op_Equality" or "op_Inequality" or "Equals" or "IsNullOrEmpty"
            or "IsNullOrWhiteSpace" or "get_Chars"
            || member.Name == "Concat" && member.Parameters.All(IsText)
            || TakesFrameworkHandler(member, "Create"),
        ["System.MemoryExtensions"] = member => member.Name == "AsSpan" || ComparesPlainSpans(member)
            || TakesFrameworkHandler(member, "TryWrite"),
        ["System.Text.Unicode.Utf8"] = member => TakesFrameworkHandler(member, "TryWrite"),
        ["System.Text.StringBuilder"] = member => TakesFrameworkHandler(member, "Append")
            || TakesFrameworkHandler(member, "AppendLine"),
        ["System.ReadOnlySpan"] = IsSpanMember,
        ["System.Span"] = IsSpanMember,
        ["System.Index"] = member => member.Name is ".ctor" or "GetOffset" or "FromStart" or "FromEnd",
        ["System.Range"] = member => member.Name is ".ctor" or "StartAt" or "EndAt" or "GetOffsetAndLength",
        ["System.ValueTuple"] = member => member.Name == ".ctor",
        ["System.Nullable"] = member => member.Name is ".ctor" or "GetValueOrDefault",
        // A time-out that TryEnter refuses is in the message.
        ["System.Threading.Monitor"] = member => member.Name is "Enter" or "Exit"
            || member.Name == "TryEnter" && !member.Parameters.Any(IsTimeOut),
        // Only formatting the string later calls the arguments.
        ["System.Runtime.CompilerServices.FormattableStringFactory"] = member => member.Name == "Create",
        ["System.Runtime.CompilerServices.RuntimeHelpers"] = member => member.Name == "GetObjectValue",
        ["System.Runtime.CompilerServices.Unsafe"] = member => member.Name is "Add" or "As" or "AsRef",
        ["System.Runtime.InteropServices.MemoryMarshal"] = member =>
            member.Name is "CreateSpan" or "CreateReadOnlySpan",
        ["System.Runtime.InteropServices.CollectionsMarshal"] = member => member.Name is "AsSpan" or "SetCount",
        ["System.Decimal"] = member => IsOperator(member) || member.Name is ".ctor" or "Add" or "Subtract"
            or "Multiply" or "Divide" or "Remainder" or "Negate" or "Compare",
        ["System.DateTime"] = member => IsOperator(member) || member.Name == "Compare",
        ["System.DateTimeOffset"] = IsOperator,
        ["System.TimeSpan"] = IsOperator,
        ["System.DateOnly"] = IsOperator,
        ["System.TimeOnly"] = IsOperator,
        ["System.Guid"] = IsOperator,
        ["System.Int128"] = IsOperator,
        ["System.UInt128"] = IsOperator,
        ["System.Half"] = IsOperator,
        // Dividing by zero or converting an infinity is refused without naming the value.
        ["System.Numerics.BigInteger"] = IsOperator,
        ["System.Text.Rune"] = IsOperator,
        ["System.Type"] = IsOperator,
        ["System.Delegate"] = IsOperator,
        // Converting a number or a date overflows or is refused without naming the value; text is named.
        ["System.Convert"] = IsConversionOfPlainValue,
        ["System.Math"] = member => member.Name is "Pow" or "Round" or "Floor" or "Ceiling" or "Truncate",
        // Taking the characters of a text raises nothing.
        ["Microsoft.VisualBasic.CompilerServices.Conversions"] = member => IsConversionOfPlainValue(member)
            || member is { Name: "ToChar" or "ToCharArrayRankOne", Parameters: [{ Name: "System.String" }] },
        ["Microsoft.VisualBasic.Conversion"] = member => member.Name is "Int" or "Fix" && TakesPlainValues(member),
        ["Microsoft.VisualBasic.CompilerServices.Operators"] = member => member.Name == "CompareString",
        // A bad pattern is refused by the name of the parameter, not its text.
        ["Microsoft.VisualBasic.CompilerServices.LikeOperator"] = member => member.Name == "LikeString",
        ["Microsoft.VisualBasic.CompilerServices.ObjectFlowControl"] = member =>
            member.Name == "CheckForSyncLockOnValueType",
        ["Microsoft.VisualBasic.CompilerServices.ProjectData"] = member =>
            member.Name == "SetProjectError",
        ["Microsoft.VisualBasic.CompilerServices.StringType"] = member => member.Name == "MidStmtStr",
        ["Microsoft.VisualBasic.CompilerServices.Utils"] = member => member.Name == "CopyArray"
    };

    /// <summary>
    ///     Whether no exception the member raises holds its operands: a member of
    ///     <see cref="SafeMembers" />, a call of a framework interpolation handler that formats no
    ///     object, <c>ToString</c> of a plain value, what the compiler generates for itself, or a
    ///     delegate's constructor.
    /// </summary>
    private static bool NeverRaisesItsOperands(CalledMember member)
    {
        var type = member.Type.Name;
        if (SafeMembers.TryGetValue(type, out var isSafe) && isSafe(member))
        {
            return true;
        }

        if (FrameworkInterpolationHandlers.Contains(type))
        {
            return !member.Name.StartsWith("AppendFormatted", StringComparison.Ordinal)
                || member.Parameters is [var first, ..] &&
                (first.IsPlainValueOrText || first.Name == "System.ReadOnlySpan");
        }

        return member.Name == "ToString" && member.Type.IsPlainValueOrText
            || IsCompilerGenerated(type, member.Name)
            || member.Name == ".ctor" && member.Parameters is [{ Name: "System.Object" }, { Name: "System.IntPtr" }];
    }

    /// <summary>
    ///     The members the compiler writes into the assembly itself: the constructor and setters of
    ///     an anonymous type, the hash of a <c>switch</c> on text and the access to an inline array.
    /// </summary>
    private static bool IsCompilerGenerated(string type, string member)
    {
        if (type.StartsWith(AnonymousTypeName, StringComparison.Ordinal)
            || type.StartsWith("VB$AnonymousType_", StringComparison.Ordinal))
        {
            return member == ".ctor" || member.StartsWith("set_", StringComparison.Ordinal);
        }

        return type == "<PrivateImplementationDetails>" &&
            (member.StartsWith("Compute", StringComparison.Ordinal) && member.EndsWith("Hash", StringComparison.Ordinal)
             || member.StartsWith("InlineArray", StringComparison.Ordinal));
    }

    private static bool IsOperator(CalledMember member) => member.Name.StartsWith("op_", StringComparison.Ordinal);

    /// <summary>A parameter whose argument is already text, so that no <c>ToString()</c> of the program runs.</summary>
    private static bool IsText(OperandShape parameter) => parameter.Name is "System.String" or "System.String[]"
        || parameter is { Name: "System.ReadOnlySpan", Argument.Name: "System.String" or "System.Char" };

    private static bool IsTimeOut(OperandShape parameter) => parameter.Name is "System.Int32" or "System.TimeSpan";

    /// <summary>
    ///     Whether the argument for <paramref name="parameter" /> is a plain value or text that the
    ///     call only writes out: an <c>object</c> argument of <c>String.Concat</c> or
    ///     <c>String.Format</c>, by itself or in the array or span that holds many.
    /// </summary>
    private static bool OnlyWritesOut(CalledMember member, int parameter, OperandShape? value) =>
        value is { IsPlainValueOrText: true } && WritesObjectsOut(member, parameter);

    private static bool WritesObjectsOut(CalledMember member, int parameter) =>
        member is { Type.Name: "System.String", Name: "Concat" or "Format" }
        && parameter >= 0 && parameter < member.Parameters.Count
        && member.Parameters[parameter] is { Name: "System.Object" or "System.Object[]" }
            or { Name: "System.ReadOnlySpan", Argument.Name: "System.Object" };

    private static bool IsSpanMember(CalledMember member) => member.Name is ".ctor" or "Slice" or "get_Item";

    private static bool TakesPlainValues(CalledMember member) =>
        member.Parameters.All(parameter => parameter.IsPlainValue || parameter.Name == FormatProvider);

    private static bool IsConversionOfPlainValue(CalledMember member) =>
        member.Name.StartsWith("To", StringComparison.Ordinal) && TakesPlainValues(member);

    /// <summary>Comparing spans calls <c>Equals</c> of their elements, which the program may have written.</summary>
    private static bool ComparesPlainSpans(CalledMember member) =>
        member.Name == "SequenceEqual" && member.Parameters is [{ Argument.IsPlainValueOrText: true }, _];

    /// <summary>A method that only takes over what a framework handler has already formatted.</summary>
    private static bool TakesFrameworkHandler(CalledMember member, string name) =>
        member.Name == name && TakesFrameworkHandler(member);

    private static bool TakesFrameworkHandler(CalledMember member) =>
        member.Parameters.Any(parameter => FrameworkInterpolationHandlers.Contains(parameter.Name));

    /// <summary>The arity in a metadata name, <c>`1</c> in <c>List`1</c>.</summary>
    private static readonly Regex ArityMark = new("`[0-9]+", RegexOptions.NonBacktracking);
}
