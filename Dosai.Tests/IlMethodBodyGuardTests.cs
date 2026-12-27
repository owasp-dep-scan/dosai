using Xunit;

namespace Depscan.Tests;

public class IlMethodBodyGuardTests
{
    [Fact]
    public void MethodBodies_AreReadOnlyThroughIlMethodBody()
    {
        var violations = DosaiSourceTree.CodeLines()
            .Where(entry => entry.RelativePath != "Dosai/Assemblies/IlMethodBody.cs" && entry.Line.Contains("GetMethodBody", StringComparison.Ordinal))
            .Select(entry => $"{entry.RelativePath}: {entry.Line}")
            .ToList();

        Assert.True(
            violations.Count == 0
            , "read method bodies through IlMethodBody.Read, which skips bodies that are not IL:\n" + string.Join("\n", violations)
        );
    }
}
