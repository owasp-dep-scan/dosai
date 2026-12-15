using System.Globalization;

namespace Dosai.Tests.BuildReference;

/// <summary>Path is relative to the scan root and Target is a <c>TargetId</c> without its return type.</summary>
internal readonly record struct CallSite
{
    public required string Path { get; init; }

    public required int Line { get; init; }

    public required int Column { get; init; }

    public required string Target { get; init; }

    public override string ToString()
    {
        return string.Create(CultureInfo.InvariantCulture, $"{Path} {Line}:{Column} {Target}");
    }
}
