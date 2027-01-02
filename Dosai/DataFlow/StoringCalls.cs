namespace Depscan.DataFlow;

/// <summary>
///     The calls of .NET's builders and collections that keep their arguments in the object they are called on,
///     for the source pass, which has no body to read for them.
/// </summary>
internal static class StoringCalls
{
    private const string Builder = "System.Text.StringBuilder";

    private static readonly HashSet<string> BuilderMethods = new(StringComparer.Ordinal)
    {
        "Append", "AppendFormat", "AppendJoin", "AppendLine", "Insert", "Replace"
    };

    private static readonly HashSet<string> CollectionMethods = new(StringComparer.Ordinal)
    {
        "Add", "AddAfter", "AddBefore", "AddFirst", "AddLast", "AddOrUpdate", "AddRange", "Enqueue", "EnqueueRange",
        "GetOrAdd", "Insert", "InsertRange", "Push", "PushRange", "TryAdd", "TryUpdate", "UnionWith"
    };

    public static bool KeepsArguments(string typeName, string methodName) =>
        typeName == Builder
            ? BuilderMethods.Contains(methodName)
            : IsCollection(typeName) && CollectionMethods.Contains(methodName);

    /// <summary>Whether the call keeps the value of this parameter, and does not only look for it.</summary>
    public static bool KeepsParameter(string methodName, string? parameterName) => (methodName, parameterName) switch
    {
        ("Replace", "oldValue" or "oldChar") => false,
        ("AddOrUpdate" or "TryAdd" or "TryUpdate", "key" or "comparisonValue") => false,
        _ => true
    };

    /// <summary>Whether a call gives back the object it is called on, as each <c>Append</c> of a chain does.</summary>
    public static bool ReturnsReceiver(string typeName, string returnTypeName) =>
        typeName == Builder && returnTypeName == Builder;

    /// <summary>Whether what the call gives back also holds what the object held before.</summary>
    public static bool ReturnsContent(string typeName, string methodName, string returnTypeName) =>
        ReturnsReceiver(typeName, returnTypeName) && methodName != "Clear";

    private static bool IsCollection(string typeName) =>
        (typeName.StartsWith("System.Collections.", StringComparison.Ordinal) && !IsImmutable(typeName)) ||
        typeName.StartsWith("System.Text.Json.Nodes.", StringComparison.Ordinal);

    /// <summary>Whether an <c>Add</c> gives a new collection and leaves the one it is called on as it was.</summary>
    private static bool IsImmutable(string typeName) =>
        typeName.StartsWith("System.Collections.Immutable.", StringComparison.Ordinal) &&
        !typeName.EndsWith(".Builder", StringComparison.Ordinal);
}
