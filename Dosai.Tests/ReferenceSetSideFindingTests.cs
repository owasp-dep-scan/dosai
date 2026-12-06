using System.Text;
using System.Text.Json;
using Depscan;
using Dosai.Tests.Roadmap;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Depscan.Tests;

/// <summary>Side findings of the issue #157 triage: pack files that are no reference, and platform-dependent member order.</summary>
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
