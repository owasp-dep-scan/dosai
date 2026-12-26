using System.Text.Json;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

// December 2026 security report, findings 4 and 5: the unresolved-call cap's interactions
// with long callees and long chains. A callee whose full span passes 256 characters was
// recorded by its member name alone on the assumption that such a callee is the end of a
// call chain, but a span crosses 256 in ordinary qualified names too (a long generic type
// argument list, or trivia anywhere in the file), and the namespace went with it, so the
// package call the GHSA-wchq fix promises to keep was not kept. Every call of one chain
// also shared the site id, so the 512-row cap counted a 10000-call file as one hundred
// sites. The trees are unrestored: PackageReference tables only, as the report's fixtures.
public class UnresolvedCallCapsTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    private const string Project =
        "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>"
        + "<ItemGroup><PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" /></ItemGroup></Project>";

    [Fact]
    public void QualifiedGenericCall_PastTheCalleeCap_KeepsTheNamespace()
    {
        // The plainest case from the report: ordinary code, no comment anywhere. The type
        // argument list alone carries the callee's span past 256 characters.
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(string text) {
    var r = Newtonsoft.Json.JsonConvert.DeserializeObject<{{new string('A', 236)}}String>(text);
    System.Console.WriteLine(r);
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod == "DeserializeObject");
        Assert.Equal("Newtonsoft.Json", call.Namespace);
        Assert.Equal("pkg:nuget/Newtonsoft.Json@13.0.3", call.Purl);
        Assert.Contains(slice.PackageReachability ?? [], reachability => reachability.Purl == "pkg:nuget/Newtonsoft.Json@13.0.3");
    }

    [Fact]
    public void CommentedCall_PastTheCalleeCap_KeepsTheNamespace()
    {
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(string text) {
    /* {{new string('x', 300)}} */ Newtonsoft.Json.JsonConvert.SerializeObject(text);
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod == "SerializeObject");
        Assert.Equal("Newtonsoft.Json", call.Namespace);
        Assert.Equal("pkg:nuget/Newtonsoft.Json@13.0.3", call.Purl);
    }

    [Fact]
    public void CallAfterADisabledIfArm_PastTheCalleeCap_KeepsTheNamespace()
    {
        // The disabled arm is the call's leading trivia: the callee's full span crosses 256
        // through the region's text alone, though the callee itself is short.
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(string text) {
#if NEVER
    System.Console.WriteLine({{new string('x', 200)}});
#endif
    Newtonsoft.Json.JsonConvert.SerializeObject(text);
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod == "SerializeObject");
        Assert.Equal("Newtonsoft.Json", call.Namespace);
        Assert.Equal("pkg:nuget/Newtonsoft.Json@13.0.3", call.Purl);
    }

    [Fact]
    public void CommentInsideTheQualifiedName_PastTheCalleeCap_KeepsTheNamespace()
    {
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(string text) {
    Newtonsoft./* {{new string('x', 300)}} */Json.JsonConvert.SerializeObject(text);
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod == "SerializeObject");
        Assert.Equal("Newtonsoft.Json", call.Namespace);
    }

    [Fact]
    public void CommentBeforeTheArgumentList_PastTheCalleeCap_KeepsTheNamespace()
    {
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(string text) {
    Newtonsoft.Json.JsonConvert.SerializeObject/* {{new string('x', 300)}} */(text);
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod == "SerializeObject");
        Assert.Equal("Newtonsoft.Json", call.Namespace);
        Assert.Equal("pkg:nuget/Newtonsoft.Json@13.0.3", call.Purl);
    }

    [Fact]
    public void CallChain_PastTheCalleeCap_IsRecordedByItsMemberNameAlone()
    {
        // Control: the shape the old assumption was written for. A value receiver ends the
        // name walk and only the member name is recorded, with no namespace credit.
        var chain = string.Join(string.Empty, Enumerable.Range(0, 60).Select(i => $".Step{i}()"));
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main() {
    var text = "x";
    text{{chain}}Missing();
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        var call = Assert.Single(slice.MethodCalls!, call => call.CalledMethod == "Missing");
        Assert.Null(call.Namespace);
        Assert.Null(call.Purl);
    }

    [Fact]
    public void PastTheCap_KeptPackageCall_IsARowAndTheDiagnosticReportsIt()
    {
        // The GHSA-wchq keep path: past the 512-row cap, a site whose namespace qualification
        // resolves to a known package is kept. With the namespace lost to the callee cap the
        // promise was false; the diagnostic claimed reachability survived while the report
        // held nothing.
        var calls = string.Join("\n", Enumerable.Range(0, 600).Select(i => $"    Missing.M{i}();"));
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(string text) {
{{calls}}
    /* {{new string('x', 300)}} */ Newtonsoft.Json.JsonConvert.SerializeObject(text);
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        Assert.Contains(slice.MethodCalls!, call => call.CalledMethod == "SerializeObject" && call.Purl == "pkg:nuget/Newtonsoft.Json@13.0.3");
        Assert.Contains(slice.PackageReachability ?? [], reachability => reachability.Purl == "pkg:nuget/Newtonsoft.Json@13.0.3");
        var diagnostic = Assert.Single(slice.Diagnostics!, line => line.Contains("per-file cap of 512", StringComparison.Ordinal));
        Assert.Contains("1 call site(s)", diagnostic, StringComparison.Ordinal);
        Assert.Contains("pkg:nuget/Newtonsoft.Json@13.0.3", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void PastCapDiagnostic_CountsTheSitesItKept_NotTheFiles()
    {
        // One file keeps one row per distinct package past the cap: two packages are two kept
        // call sites, though only one file hit the cap.
        var calls = string.Join("\n", Enumerable.Range(0, 600).Select(i => $"    Missing.Lib.Tool.M{i}();"));
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(string text) {
{{calls}}
    Newtonsoft.Json.JsonConvert.SerializeObject(text);
    Serilog.Log.Information(text);
  }
}
""");
        File.WriteAllText(Path.Combine(tree.Path, "P.csproj"),
            "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>"
            + "<ItemGroup><PackageReference Include=\"Newtonsoft.Json\" Version=\"13.0.3\" /><PackageReference Include=\"Serilog\" Version=\"4.0.0\" /></ItemGroup></Project>");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;

        var diagnostic = Assert.Single(slice.Diagnostics!, line => line.Contains("per-file cap of 512", StringComparison.Ordinal));
        Assert.Contains("2 call site(s) past the cap", diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public void ChainCap_ExtendsToEveryCallOfEveryChain()
    {
        // Finding 5: every call of one chain shared the site id, so 100 statements of 100
        // calls were 100 sites and the report grew to 10000 rows; the cap must bound it at
        // 512 rows and say so.
        var statements = string.Join("\n", Enumerable.Range(0, 100).Select(i =>
            $"    missing{i}.M0()" + string.Join(string.Empty, Enumerable.Range(1, 99).Select(j => $".M{j}()")) + ";"));
        var tree = UnresolvedCallCapsTestsTree($$"""
class P {
  static void Main(MissingType[] missing) {
{{statements}}
  }
}
""");

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(tree.Path), JsonOptions)!;
        Assert.Equal(512, slice.MethodCalls!.Count);
        Assert.Contains(slice.Diagnostics!, line => line.Contains("per-file cap of 512", StringComparison.Ordinal));
    }

    private static UnresolvedTree UnresolvedCallCapsTestsTree(string source)
    {
        var directory = Path.Combine(Path.GetTempPath(), "dosai-caps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "P.cs"), source);
        File.WriteAllText(Path.Combine(directory, "P.csproj"), Project);
        return new UnresolvedTree(directory);
    }

    private sealed class UnresolvedTree(string path) : IDisposable
    {
        public string Path { get; } = path;

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
