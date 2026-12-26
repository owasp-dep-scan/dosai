using Depscan;
using Depscan.References;
using Depscan.Source;
using Xunit;
using Xunit.Sdk;

namespace Depscan.Tests;

/// <summary>
///     Issue #148: the purl resolver matched packages by name alone, so a call that bound to the
///     framework's own assembly was credited to the package the tree merely references: a
///     System.Net.Http 4.3.0 reference beside a net11.0 app put
///     <c>pkg:nuget/System.Net.Http@4.3.0</c> on its HttpClient calls, and a
///     System.Configuration.ConfigurationManager 4.5.0 reference beside a net48 app credited the
///     framework's ConfigurationManager with its purl through the qualified-name prefix match.
///     The enrichment now knows which assembly names the compilation kept from the tree, and a
///     framework-bound record keeps only the versionless framework fallback. Fixtures are
///     restore-free temporary directories; the net48 case skips where the reference assemblies
///     are not in the NuGet cache.
/// </summary>
public class Issue148FrameworkPurlTests
{
    private sealed class TempDir : IDisposable
    {
        public TempDir() => Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue148-" + Guid.NewGuid().ToString("N"));

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static string Write(string directory, string name, string content)
    {
        Directory.CreateDirectory(directory);
        var path = System.IO.Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string NuGetCache() =>
        Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } configured
            ? configured
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");

    [Fact]
    public void Methods_FrameworkBoundCall_KeepsOnlyTheVersionlessFrameworkFallback()
    {
        using var fixture = new TempDir();
        // The project references System.Net.Http 4.3.0, which on net11.0 contributes no code:
        // restore leaves the reference at _._ placeholders, the build copies nothing to bin,
        // and the calls bind to the framework's own System.Net.Http.
        Write(fixture.Path, "Http.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="System.Net.Http" Version="4.3.0" />
    <PackageReference Include="Newtonsoft.Json" Version="13.0.3" />
  </ItemGroup>
</Project>
""");
        Write(fixture.Path, "Program.cs", """
public static class Program
{
    public static void Main()
    {
        System.Console.WriteLine(new System.Net.Http.HttpClient().Timeout);
        System.Console.WriteLine(Newtonsoft.Json.JsonConvert.SerializeObject(1));
    }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The framework-bound rows carry the documented versionless fallback, never the
        // referenced package's version.
        var httpClientRows = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("HttpClient", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(httpClientRows);
        Assert.All(httpClientRows, call => Assert.Equal("pkg:nuget/System.Net.Http", call.Purl));
        Assert.DoesNotContain(result.PackageReachability ?? [], package => package.Purl == "pkg:nuget/System.Net.Http@4.3.0");
        // A row the tree's package genuinely provides keeps its versioned purl: the reference
        // alone does not make a row framework-bound.
        Assert.Contains(result.MethodCalls ?? [], call => call.TargetId!.Contains("JsonConvert.SerializeObject", StringComparison.Ordinal) && call.Purl == "pkg:nuget/Newtonsoft.Json@13.0.3");
    }

    [SkippableFact]
    public void Methods_NetFrameworkBoundCall_DoesNotCarryTheForwardingPackagesPurl()
    {
        var net48Pack = FrameworkReferences.ResolveNetFrameworkReferenceAssemblies(
            "microsoft.netframework.referenceassemblies.net48", new FrameworkPreprocessorDefines.FrameworkVersion(4, 8, 0), [NuGetCache()]);
        Skip.If(net48Pack is null, "microsoft.netframework.referenceassemblies.net48 is not in the NuGet cache");
        using var fixture = new TempDir();
        // The net48 package's System.Configuration.ConfigurationManager.dll forwards
        // ConfigurationManager to the framework's System.Configuration: the call binds there, and
        // the forwarding package's purl must not land on it.
        Write(fixture.Path, "Config.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net48</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="System.Configuration.ConfigurationManager" Version="4.5.0" />
  </ItemGroup>
</Project>
""");
        Write(fixture.Path, "Program.cs", """
public static class Program
{
    public static void Main()
    {
        System.Console.WriteLine(System.Configuration.ConfigurationManager.AppSettings["x"]);
    }
}
""");

        var result = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The TargetId names the accessor: ConfigurationManager.get_AppSettings().
        var appSettingsRows = (result.MethodCalls ?? []).Where(call => call.TargetId!.Contains("get_AppSettings", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(appSettingsRows);
        Assert.All(appSettingsRows, call => Assert.DoesNotContain("@4.5.0", call.Purl, StringComparison.Ordinal));
        Assert.DoesNotContain(result.PackageReachability ?? [], package => package.Purl == "pkg:nuget/System.Configuration.ConfigurationManager@4.5.0");
    }

    [Fact]
    public void Resolve_FrameworkBoundRecord_SkipsThePackageTablesButKeepsTheSystemFallback()
    {
        using var fixture = new TempDir();
        Write(fixture.Path, "Http.csproj", """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="System.Net.Http" Version="4.3.0" />
  </ItemGroup>
</Project>
""");
        var resolver = PackageUrlResolver.Create(fixture.Path);

        var boundAssembly = "System.Net.Http, Version=11.0.0.0, Culture=neutral, PublicKeyToken=b03f5f7f11d50a3a";
        // The tables would answer with the referenced package's version (the lookup by name the
        // issue reports); a framework-bound record must not take it.
        Assert.Equal("pkg:nuget/System.Net.Http@4.3.0", resolver.Resolve(assembly: boundAssembly, symbol: "System.Net.Http.HttpClient.get_Timeout():System.TimeSpan"));
        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: boundAssembly, symbol: "System.Net.Http.HttpClient.get_Timeout():System.TimeSpan", boundToTreeAssembly: true));
        // The prefix lookup (System.Configuration.ConfigurationManager.AppSettings.get) is a
        // package-table answer too, and a framework-bound record keeps none of it.
        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: boundAssembly, symbol: "System.Net.Http", namespaceName: "System.Net.Http", boundToTreeAssembly: true));
        // A qualified name outside the framework-prefix table answers nothing: a framework-bound
        // record never takes a package-table purl.
        Assert.Null(resolver.Resolve(assembly: boundAssembly, symbol: "Contoso.Widget.Do", boundToTreeAssembly: true));
    }

    [Fact]
    public void Resolve_FrameworkBoundRecord_KeepsTheRestoreEvidenceButNotTheNameFallback()
    {
        using var fixture = new TempDir();
        // OldLib's shape (issue #81's fixture): the closure evidences the assembly itself, so a
        // record bound to the framework's copy of that name reports the project's own version
        // when no asset file can say it lost and the framework does not supersede the package
        // (net11.0's override list stops far below 99.0.0).
        Write(System.IO.Path.Combine(fixture.Path, "OldLib"), "OldLib.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "OldLib", "obj"), "project.assets.json", """
{
  "version": 3,
  "targets": { "net11.0": { "System.Text.Json/99.0.0": { "type": "package", "compile": { "lib/net8.0/System.Text.Json.dll": {} } } } },
  "libraries": { "System.Text.Json/99.0.0": { "type": "package", "path": "system.text.json/99.0.0" } },
  "project": { "restore": { "projectPath": "OldLib.csproj" } }
}
""");
        // Http's shape (issue #148): the closure names the package but restore lists only _._
        // placeholders for the target, so nothing evidences the assembly.
        Write(System.IO.Path.Combine(fixture.Path, "Http"), "Http.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net11.0</TargetFramework></PropertyGroup><ItemGroup><PackageReference Include=\"System.Net.Http\" Version=\"4.3.0\" /></ItemGroup></Project>\n");
        Write(System.IO.Path.Combine(fixture.Path, "Http", "obj"), "project.assets.json", """
{
  "version": 3,
  "targets": { "net11.0": { "System.Net.Http/4.3.0": { "type": "package", "compile": { "ref/netstandard1.3/_._": {} } } } },
  "libraries": { "System.Net.Http/4.3.0": { "type": "package", "path": "system.net.http/4.3.0" } },
  "project": { "restore": { "projectPath": "Http/Http.csproj" } }
}
""");
        var resolver = PackageUrlResolver.Create(fixture.Path);

        var oldLibLocation = System.IO.Path.Combine("OldLib", "Class1.cs");
        Assert.Equal("pkg:nuget/System.Text.Json@99.0.0", resolver.Resolve(assembly: "System.Text.Json, Version=8.0.0.0, Culture=neutral", symbol: "System.Text.Json.JsonSerializer.Serialize(object)", location: oldLibLocation, boundToTreeAssembly: true));
        var httpLocation = System.IO.Path.Combine("Http", "Program.cs");
        Assert.Equal("pkg:nuget/System.Net.Http", resolver.Resolve(assembly: "System.Net.Http, Version=11.0.0.0, Culture=neutral", symbol: "System.Net.Http.HttpClient.get_Timeout():System.TimeSpan", location: httpLocation, boundToTreeAssembly: true));
    }
}
