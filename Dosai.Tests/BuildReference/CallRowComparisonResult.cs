namespace Dosai.Tests.BuildReference;

internal sealed class CallRowComparisonResult
{
    public required IReadOnlyList<string> RightCalls { get; init; }

    public required IReadOnlyList<string> WrongCalls { get; init; }

    public required IReadOnlyList<string> RowsNotInTheBuild { get; init; }

    public required IReadOnlyList<string> BuildCallsWithoutIl { get; init; }
}
