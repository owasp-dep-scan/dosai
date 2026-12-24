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

    /// <summary>The first and last source position of the method body that makes the call.</summary>
    public required (int Line, int Column) BodyStart { get; init; }

    public required (int Line, int Column) BodyEnd { get; init; }

    /// <summary>The type and name of the method that makes the call.</summary>
    public required (string Type, string Name) Caller { get; init; }

    /// <summary>Whether the site is inside the body that makes the call.</summary>
    public bool BodyHolds(CallSite site)
    {
        return site.Path == Path
            && (site.Line, site.Column).CompareTo(BodyStart) >= 0
            && (site.Line, site.Column).CompareTo(BodyEnd) < 0;
    }

    public bool Holds(CallSite site)
    {
        return site.Path == Path
            && (site.Line, site.Column).CompareTo((StartLine, StartColumn)) >= 0
            && (site.Line, site.Column).CompareTo((EndLine, EndColumn)) < 0;
    }
}
