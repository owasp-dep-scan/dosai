namespace Dosai.Tests.BuildReference;

internal sealed class BuildCall
{
    public required CallSite Site { get; init; }

    public required bool IsInExpressionTree { get; init; }

    /// <summary>The compiler emits some of the calls it adds under a hidden sequence point.</summary>
    public required bool IsCompilerAdded { get; init; }

    /// <summary>
    ///     Where the IL's statement starts when that is past the call's own position, as after the
    ///     colon of a constructor initializer.
    /// </summary>
    public required CallSite? StatementSite { get; init; }

    /// <summary>The class whose generated constructor makes the call, which has no sequence points.</summary>
    public required string? GeneratedIn { get; init; }

    /// <summary>The record whose clone method stands for this copy constructor call in the IL.</summary>
    public required string? ClonedType { get; init; }

    /// <summary>The interface whose member the method implements, which the IL may call it through.</summary>
    public required string? InterfaceType { get; init; }

    public required string AssemblyName { get; init; }

    public required string LeastOverriddenType { get; init; }

    public required string Origin { get; init; }
}
