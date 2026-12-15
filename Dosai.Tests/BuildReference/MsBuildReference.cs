namespace Dosai.Tests.BuildReference;

internal sealed class MsBuildReference
{
    public required string Path { get; init; }

    public required IReadOnlyList<string> Aliases { get; init; }

    public required string Origin { get; init; }
}
