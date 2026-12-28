using Xunit;

namespace Dosai.Tests;

// https://github.com/cdxgen/cdxgen/issues/5265: Sonarr sets only the assembly version, and on Linux
// and macOS its version was reported as 0.0.0.0.
public sealed class AssemblyInformationTests
{
    [Fact]
    public void Version_WithoutAFileVersionAttribute_IsTheAssemblyVersion() =>
        Assert.Equal("4.0.20.3014", VersionOf("""[assembly: System.Reflection.AssemblyVersion("4.0.20.3014")]"""));

    [Fact]
    public void Version_WithAFileVersionAttribute_IsTheFileVersion() =>
        Assert.Equal("10.11.6.0", VersionOf("""
            [assembly: System.Reflection.AssemblyVersion("10.0.0.0")]
            [assembly: System.Reflection.AssemblyFileVersion("10.11.6")]
            """));

    private static string? VersionOf(string source)
    {
        using var output = new TempTree("cdxgen5265");
        EmitFixture.Emit(output.Root, "App", source, "App.cs");

        var assembly = Assert.Single(Depscan.Dosai.GetMethodsSlice(output.Root).AssemblyInformation ?? []);
        return assembly.Version;
    }
}
