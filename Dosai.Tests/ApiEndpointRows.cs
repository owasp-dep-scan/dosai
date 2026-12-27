using System.Text.Json;
using System.Text.Json.Serialization;
using Depscan.Frameworks;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     The endpoint rows of a <c>methods</c> scan, for the tests that compare a tree's endpoints
///     with the ones ASP.NET maps: the scan itself and its rows in the report's own form,
///     "verb path class.method", sorted so two lists compare order apart.
/// </summary>
internal static class ApiEndpointRows
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>Scans the tree with <c>methods</c> and returns the slice as the command serializes it.</summary>
    public static MethodsSlice Scan(string path) =>
        JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(path), JsonOptions)!;

    /// <summary>
    ///     The slice's endpoint rows as "verb path class.method", in ordinal order. <paramref name="where" />
    ///     keeps the rows a test is about; without it every endpoint of the slice is a row.
    /// </summary>
    public static List<string> Of(MethodsSlice slice, Func<ApiEndpoint, bool>? where = null) =>
        (slice.ApiEndpoints ?? [])
            .Where(endpoint => where is null || where(endpoint))
            .Select(endpoint => $"{endpoint.HttpMethod} {endpoint.Path} {endpoint.ClassName}.{endpoint.MethodName}")
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Scans the tree and returns the endpoint rows <see cref="Of(MethodsSlice, Func{ApiEndpoint, bool})" /> gives for its slice.</summary>
    public static List<string> Of(string path, Func<ApiEndpoint, bool>? where = null) => Of(Scan(path), where);

    /// <summary>
    ///     Fails unless the rows are exactly the expected ones, order apart, and names both lists
    ///     sorted when they differ.
    /// </summary>
    public static void AssertRows(List<string> actual, params string[] expected) =>
        Assert.True(expected.Order(StringComparer.Ordinal).SequenceEqual(actual, StringComparer.Ordinal),
            $"expected [{string.Join(" | ", expected.Order(StringComparer.Ordinal))}] got [{string.Join(" | ", actual)}]");
}
