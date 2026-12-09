namespace Dosai.Tests.BuildReference;

internal sealed class BuildCall
{
    public required CallSite Site { get; init; }

    public required bool IsInExpressionTree { get; init; }

    public required string AssemblyName { get; init; }

    public required string LeastOverriddenType { get; init; }

    public required string Origin { get; init; }
}
