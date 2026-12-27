using Depscan;
using Depscan.References;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #138: the only way to widen the packageFolders trust rule was to change NuGet's
///     own machine configuration. An analyst can now name extra trusted package folders for
///     one run with the repeatable <c>--trust-package-folder</c> option (and
///     <c>DOSAI_TRUSTED_PACKAGE_FOLDERS</c> for hosts such as the MCP server): the folders join
///     the configured roots and go through the same checks, and a relative, UNC or missing
///     value is refused with a diagnostic that names it.
/// </summary>
public sealed class Issue138TrustedPackageFolderTests
{
    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue138-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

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

    private static void WriteAssets(string root, params string[] packageFolderEntries)
    {
        Directory.CreateDirectory(System.IO.Path.Combine(root, "obj"));
        var folders = string.Join(", ", packageFolderEntries.Select(entry => $"\"{JsonEscape(entry)}\": {{}}"));
        File.WriteAllText(System.IO.Path.Combine(root, "obj", "project.assets.json"), $$"""
{
  "version": 3,
  "project": { "version": "1.0.0" },
  "packageFolders": { {{folders}} },
  "libraries": {
    "Sample.Lib/1.0.0": { "type": "package", "path": "sample.lib/1.0.0" }
  },
  "targets": {
    "net8.0": {
      "Sample.Lib/1.0.0": {
        "type": "package",
        "compile": { "lib/net8.0/Sample.Lib.dll": {} }
      }
    }
  }
}
""");
    }

    private static void PlaceCachedDll(string cacheRoot)
    {
        var directory = System.IO.Path.Combine(cacheRoot, "sample.lib", "1.0.0", "lib", "net8.0");
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(System.IO.Path.Combine(directory, "Sample.Lib.dll"), []);
    }

    private static string JsonEscape(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    [Fact]
    public void EnvironmentVariableFolder_IsTrustedLikeAConfiguredFolder()
    {
        using var fixture = new TempDir();
        var root = System.IO.Path.Combine(fixture.Path, "src");
        var cache = System.IO.Path.Combine(fixture.Path, "ci-cache");
        PlaceCachedDll(cache);
        WriteAssets(root, cache.Replace('\\', '/'));
        var previous = Environment.GetEnvironmentVariable("DOSAI_TRUSTED_PACKAGE_FOLDERS");
        Environment.SetEnvironmentVariable("DOSAI_TRUSTED_PACKAGE_FOLDERS", cache);
        try
        {
            var references = NuGetRestoreCache.GetReferencePaths(root);

            Assert.Contains(references, path => path.EndsWith("Sample.Lib.dll", StringComparison.Ordinal));
            Assert.DoesNotContain(NuGetRestoreCache.GetDiagnostics(root), diagnostic => diagnostic.Contains("was skipped", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOSAI_TRUSTED_PACKAGE_FOLDERS", previous);
        }
    }

    [Fact]
    public void EnvironmentVariableInvalidValues_AreRefusedWithDiagnosticsNamingTheValue()
    {
        using var fixture = new TempDir();
        var missing = System.IO.Path.Combine(fixture.Path, "not-there");
        var previous = Environment.GetEnvironmentVariable("DOSAI_TRUSTED_PACKAGE_FOLDERS");
        Environment.SetEnvironmentVariable("DOSAI_TRUSTED_PACKAGE_FOLDERS",
            string.Join(Path.PathSeparator, "relative/packages", "//server/share/packages", missing));
        try
        {
            var diagnostics = NuGetRestoreCache.GetDiagnostics(fixture.Path);

            Assert.Contains(diagnostics, diagnostic => diagnostic.Contains("relative/packages", StringComparison.Ordinal) && diagnostic.Contains("not absolute", StringComparison.Ordinal));
            Assert.Contains(diagnostics, diagnostic => diagnostic.Contains("//server/share/packages", StringComparison.Ordinal) && diagnostic.Contains("UNC", StringComparison.Ordinal));
            Assert.Contains(diagnostics, diagnostic => diagnostic.Contains(missing, StringComparison.Ordinal) && diagnostic.Contains("does not exist", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOSAI_TRUSTED_PACKAGE_FOLDERS", previous);
        }
    }

    [Fact]
    public void CommandLineOption_TrustsTheFolderForTheRun()
    {
        using var fixture = new TempDir();
        var root = System.IO.Path.Combine(fixture.Path, "src");
        var cache = System.IO.Path.Combine(fixture.Path, "restore-cache");
        PlaceCachedDll(cache);
        WriteAssets(root, cache.Replace('\\', '/'));
        var output = System.IO.Path.Combine(fixture.Path, "methods.json");

        var exit = CommandLine.Main(["methods", "--path", root, "--o", output, "--trust-package-folder", cache]);

        Assert.Equal(0, exit);
        using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(output));
        var diagnostics = document.RootElement.GetProperty("Diagnostics");
        Assert.Contains(diagnostics.EnumerateArray(), diagnostic => diagnostic.GetString()?.Contains("Resolved 1 package assemblies", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(diagnostics.EnumerateArray(), diagnostic => diagnostic.GetString()?.Contains("was skipped", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void CommandLineOption_IsAcceptedByEveryCommandThatReadsRestoreOutput()
    {
        using var fixture = new TempDir();
        var cache = System.IO.Path.Combine(fixture.Path, "restore-cache");
        PlaceCachedDll(cache);
        foreach (var (command, extra) in new[]
                 {
                     ("methods", Array.Empty<string>()),
                     ("dataflows", Array.Empty<string>()),
                     ("crypto", Array.Empty<string>()),
                     ("agent-context", Array.Empty<string>())
                 })
        {
            var root = System.IO.Path.Combine(fixture.Path, command);
            WriteAssets(root, cache.Replace('\\', '/'));
            var output = System.IO.Path.Combine(fixture.Path, $"{command}.json");

            var exit = CommandLine.Main([command, "--path", root, "--o", output, "--trust-package-folder", cache, .. extra]);

            Assert.True(exit == 0, $"{command} rejected --trust-package-folder with exit {exit}");
        }
    }

    [Fact]
    public void UntrustedFolderSkipDiagnostic_NamesTheTrustOption()
    {
        using var fixture = new TempDir();
        var root = System.IO.Path.Combine(fixture.Path, "src");
        var outsideCache = System.IO.Path.Combine(fixture.Path, "outside-cache");
        PlaceCachedDll(outsideCache);
        WriteAssets(root, outsideCache.Replace('\\', '/'));

        var diagnostics = NuGetRestoreCache.GetDiagnostics(root);

        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Contains("outside-cache", StringComparison.Ordinal) &&
            diagnostic.Contains("--trust-package-folder", StringComparison.Ordinal) &&
            diagnostic.Contains("DOSAI_TRUSTED_PACKAGE_FOLDERS", StringComparison.Ordinal));
    }
}
