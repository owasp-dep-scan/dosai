namespace Depscan.References;

/// <summary>The assembly files the projects of a tree reference by path, told apart by whether the file is there.</summary>
internal sealed record HintPathReferences(
    IReadOnlyList<(string SimpleName, string HintPath, string ProjectDirectory)> Missing,
    IReadOnlySet<string> Files)
{
    public static HintPathReferences None { get; } = new([], new HashSet<string>());
}
