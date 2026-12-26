using System.Text;
using System.Text.Json;
using Depscan;
using Depscan.Model;
using Depscan.References;
using Dosai.Tests.Roadmap;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Depscan.Tests;

/// <summary>Side findings of the issue #157 triage: pack files that are no reference, in-tree package folders, and platform-dependent member order.</summary>
public class ReferenceSetSideFindingTests
{
    // The net48 reference pack holds System.EnterpriseServices.Thunk.dll (native) and
    // System.EnterpriseServices.Wrapper.dll (a module with no assembly row). Referencing either
    // made every net48 family report CS0009 or CS1509.
    [Fact]
    public void HasAssemblyRow_RejectsModulesAndNativeFiles()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        var assembly = IlDataFlowParityTests.EmitAssembly(fixture.Path, "public class Kept { }");

        var modulePath = Path.Combine(fixture.Path, "Wrapper.dll");
        var module = CSharpCompilation.Create("Wrapper",
            [CSharpSyntaxTree.ParseText("public class InModule { }")],
            FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference),
            new CSharpCompilationOptions(OutputKind.NetModule));
        using (var stream = File.Create(modulePath))
        {
            Assert.True(module.Emit(stream).Success);
        }

        var nativePath = Path.Combine(fixture.Path, "Thunk.dll");
        File.WriteAllBytes(nativePath, Encoding.ASCII.GetBytes("MZ not a managed image"));

        Assert.True(FrameworkReferences.HasAssemblyRow(assembly));
        Assert.False(FrameworkReferences.HasAssemblyRow(modulePath));
        Assert.False(FrameworkReferences.HasAssemblyRow(nativePath));
    }

    // Hangfire's NuGet.config names %USERPROFILE%, which restore on macOS and Linux creates
    // literally inside the tree. Its packages are the restore cache: offered as build output,
    // every target framework of every package competed with the reference packs. The file the
    // restore assets select must still be heard when the build-output walk saw it first.
    [Fact]
    public void ReferenceSet_InTreePackageFolderIsRestoreCacheNotBuildOutput()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        var package = Path.Combine(fixture.Path, "%USERPROFILE%", ".nuget", "packages", "sample.lib", "1.0.0");
        var selected = Path.Combine(package, "lib", "netstandard2.0");
        var other = Path.Combine(package, "lib", "net45");
        Directory.CreateDirectory(selected);
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(package, ".nupkg.metadata"), "{}");
        var selectedPath = IlDataFlowParityTests.EmitAssembly(selected, "public class FromPackage { }", assemblyName: "Sample.Lib");
        var otherPath = IlDataFlowParityTests.EmitAssembly(other, "public class FromOtherTarget { }", assemblyName: "Sample.Other");

        var set = new CompilationReferenceSet([], fixture.Path) { RestoreOffers = [selectedPath] };
        set.AddBuildOutput(otherPath, path => MetadataReference.CreateFromFile(path));
        set.AddBuildOutput(selectedPath, path => MetadataReference.CreateFromFile(path));
        set.AddRestoreCache(selectedPath, path => MetadataReference.CreateFromFile(path));

        var reference = Assert.Single(set.References());
        Assert.Equal(selectedPath, reference.FilePath);
        Assert.Contains(set.Diagnostics(), diagnostic => diagnostic.StartsWith("2 assembly file(s) inside a restored NuGet package folder", StringComparison.Ordinal));
    }

    // NamespaceMembers came out in symbol-table order, which differs between the runtimes a
    // base reference set can come from (macOS and Linux disagreed on the same tree).
    [Fact]
    public void Methods_NamespaceMembersAreInOrdinalOrder()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        File.WriteAllText(Path.Combine(fixture.Path, "Program.cs"), """
            using Outer;

            namespace Outer.zeta { public class Z { } }
            namespace Outer.Alpha { public class A { } }
            namespace Outer.beta { public class B { } }
            namespace Outer.Gamma { public class G { } }

            public static class Program
            {
                public static void Main() { }
            }
            """);

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        var outer = Assert.Single(slice.Dependencies ?? [], dependency => dependency.Name == "Outer");
        Assert.Equal(["Alpha", "Gamma", "beta", "zeta"], outer.NamespaceMembers);
    }
}
