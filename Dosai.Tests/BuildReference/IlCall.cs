namespace Dosai.Tests.BuildReference;

internal sealed class IlCall
{
    public required string Path { get; init; }

    public required int StartLine { get; init; }

    public required int StartColumn { get; init; }

    public required int EndLine { get; init; }

    public required int EndColumn { get; init; }

    public required string TypeName { get; init; }

    public required string MethodName { get; init; }

    public required int ParameterCount { get; init; }

    public bool Holds(CallSite site)
    {
        return site.Path == Path
            && (site.Line, site.Column).CompareTo((StartLine, StartColumn)) >= 0
            && (site.Line, site.Column).CompareTo((EndLine, EndColumn)) < 0;
    }
}
