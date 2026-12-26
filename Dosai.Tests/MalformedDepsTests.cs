using Depscan.References;
using Xunit;

namespace Dosai.Tests;

// Found while running the December 2026 security report's corpus: a deps file whose
// "libraries" entry holds a string instead of an object made PackageUrlResolver.ReadDepsJson
// throw InvalidOperationException (JsonElement's type errors are not JsonException, so the
// best-effort catch never saw them), and PackageUrlResolver.Create crashed the analysis of
// any tree holding such a file. The resolver skips the malformed entry instead.
public class MalformedDepsTests
{
    [Fact]
    public void MalformedDepsEntry_DoesNotFailAnalysis()
    {
        var root = Path.Combine(Path.GetTempPath(), "dosai-deps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "App.cs"), "class App { void M() { System.Console.WriteLine(1); } }\n");
            File.WriteAllText(Path.Combine(root, "fxapp.deps.json"), """
{
  "runtimeTarget": { "name": "fx", "signature": "" },
  "targets": {},
  "libraries": {
    "NotADict/1.0": "text",
    "Newtonsoft.Json/13.0.3": { "type": "package" }
  }
}
""");

            var exception = Record.Exception(() => PackageUrlResolver.Create(root));
            Assert.Null(exception);

            // The well-formed entry in the same file still resolves.
            var resolver = PackageUrlResolver.Create(root);
            Assert.Equal("pkg:nuget/Newtonsoft.Json@13.0.3", resolver.Resolve(namespaceName: "Newtonsoft.Json", location: root));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
