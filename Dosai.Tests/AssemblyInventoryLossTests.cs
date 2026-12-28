using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using Depscan.Crypto;
using Depscan.References;
using Depscan.Model;
using Depscan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     What the assembly inventory of <c>methods</c> lists from a dll it can only read in part, and
///     what the report says about every dll that was left out or read in part. Every case keeps a
///     readable dll beside the broken one.
/// </summary>
public sealed class AssemblyInventoryLossTests
{
    private const string PackageSource = """
        namespace InventoryPkg;

        public interface IClock { long Now(); }
        public class Token { }
        public delegate void Ticked();
        public enum Level { Low, High }
        public sealed class LevelAttribute : System.Attribute { public LevelAttribute(Level level) { } }
        [System.AttributeUsage(System.AttributeTargets.All)]
        public sealed class MarkAttribute : System.Attribute { }
        """;

    private const string LibrarySource = """
        namespace InventoryLib;

        public class Members
        {
            public Members() { }
            public Members(InventoryPkg.Token token) { }
            public InventoryPkg.Token Property { get; set; }
            public InventoryPkg.Token Field;
            public event InventoryPkg.Ticked Event;
            public string ReadableProperty { get; set; }
            public int ReadableField;
            public void Readable(string text) { }
            public void Parameter(InventoryPkg.Token token) { }
            public InventoryPkg.Token Returns() => null;
            [InventoryPkg.Mark] public void Marked() { }
            [System.Obsolete("keep"), InventoryPkg.Level(InventoryPkg.Level.High)] public void Levelled() { }
        }

        public class Clock : InventoryPkg.IClock
        {
            public long Now() => 0;
            public void Reset() { }
        }
        """;

    private const string GoodSource = "namespace InventoryGood; public class Good { public void Fine() { } }";

    [Fact]
    public void Methods_AMemberThatCannotBeResolved_CostsOnlyThatMember()
    {
        using var tree = new TempTree("inventory");
        using var packages = new TempTree("inventory-pkg");
        WriteLibraryTree(tree.Root, packages.Root, withPackage: false);

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var names = Names(slice, "Library.dll");
        Assert.Contains("Members.Readable", names);
        Assert.Contains("Members.ReadableProperty", names);
        Assert.Contains("Members.ReadableField", names);
        Assert.Contains("Members.Marked", names);
        Assert.Contains("Members..ctor", names);
        Assert.DoesNotContain("Members.Parameter", names);
        Assert.DoesNotContain("Members.Returns", names);
        Assert.DoesNotContain("Members.Property", names);
        Assert.DoesNotContain("Members.Field", names);
        Assert.DoesNotContain("Members.Event", names);
        Assert.DoesNotContain("Clock.Reset", names);
        Assert.Contains("Good.Fine", Names(slice, "Good.dll"));

        var line = Assert.Single(InventoryLines(slice));
        Assert.StartsWith("Assembly inventory: read in part (", line, StringComparison.Ordinal);
        Assert.Contains("missing dependency InventoryPkg", line, StringComparison.Ordinal);
        Assert.Contains("lib/Library.dll (", line, StringComparison.Ordinal);
        Assert.Contains("members left out", line, StringComparison.Ordinal);
        Assert.Contains("1 type not loaded, declaring 3 public members", line, StringComparison.Ordinal);
        Assert.Contains("1 row with attributes or base types not read", line, StringComparison.Ordinal);

        // Each attribute is read on its own: an unresolvable one keeps its name, the others all of it.
        var marked = Assert.Single(slice.Methods!, method => method.Name == "Marked");
        Assert.Equal("InventoryPkg.MarkAttribute", Assert.Single(marked.CustomAttributes!).FullName);
        var levelled = Assert.Single(slice.Methods!, method => method.Name == "Levelled").CustomAttributes!;
        Assert.Equal(["ObsoleteAttribute", "LevelAttribute"], levelled.Select(attribute => attribute.Name));
        Assert.Equal("keep", Assert.Single(levelled[0].ConstructorArguments!).Value);
        Assert.Empty(levelled[1].ConstructorArguments!);
        AssertNoRootIn(slice, tree.Root);
    }

    [Fact]
    public void Methods_WithTheDependencyBesideIt_ListsEveryMemberAndReportsNothing()
    {
        using var tree = new TempTree("inventory");
        using var packages = new TempTree("inventory-pkg");
        WriteLibraryTree(tree.Root, packages.Root, withPackage: true);

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var names = Names(slice, "Library.dll");
        Assert.Contains("Members.Parameter", names);
        Assert.Contains("Members.Event", names);
        Assert.Contains("Clock.Reset", names);
        Assert.Empty(InventoryLines(slice));
    }

    [Fact]
    public void Methods_AnEntryPointThatCannotBeRead_IsReported()
    {
        using var tree = new TempTree("inventory");
        using var packages = new TempTree("inventory-pkg");
        var package = EmitFixture.Emit(packages.Root, "InventoryPkg", PackageSource, "Pkg.cs");
        EmitFixture.EmitHost(tree.Root, "App",
            "public class Program : InventoryPkg.IClock { public long Now() => 0; public static void Main() { } }",
            "Program.cs", package);
        EmitFixture.Emit(tree.Root, "Good", GoodSource, "Good.cs");

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        Assert.Contains("entry point not read", Assert.Single(InventoryLines(slice)), StringComparison.Ordinal);
        Assert.Contains("Good.Fine", Names(slice, "Good.dll"));
    }

    [Fact]
    public void Methods_AKindOfMemberThatCannotBeListed_LeavesTheTypesOtherMembers()
    {
        using var tree = new TempTree("inventory");
        var broken = EmitFixture.Emit(tree.Root, "Broken", """
            namespace Damage;
            public class Holder
            {
                public int Field;
                public int First { get; set; }
                public int Second { get; set; }
                public void Kept() { }
            }
            public class Intact { public int Stays { get; set; } }
            """, "Broken.cs");
        BreakPropertyName(broken, "First");
        EmitFixture.Emit(tree.Root, "Good", GoodSource, "Good.cs");

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var names = Names(slice, "Broken.dll");
        Assert.Contains("Holder.Kept", names);
        Assert.Contains("Holder.Field", names);
        Assert.Contains("Holder..ctor", names);
        Assert.Contains("Intact.Stays", names);
        Assert.DoesNotContain("Holder.Second", names);
        var line = Assert.Single(InventoryLines(slice));
        Assert.Contains("Broken.dll (2 members left out)", line, StringComparison.Ordinal);
        Assert.Contains("Good.Fine", Names(slice, "Good.dll"));
    }

    // Points the Name column of one Property row past the string heap, so listing the type's
    // properties throws while the type itself still loads.
    private static void BreakPropertyName(string assemblyPath, string propertyName)
    {
        var image = File.ReadAllBytes(assemblyPath);
        using (var peReader = new PEReader(new MemoryStream(image)))
        {
            var reader = peReader.GetMetadataReader();
            var handle = reader.PropertyDefinitions.Single(candidate =>
                reader.GetString(reader.GetPropertyDefinition(candidate).Name) == propertyName);
            var offset = peReader.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.Property)
                         + (MetadataTokens.GetRowNumber(handle) - 1) * reader.GetTableRowSize(TableIndex.Property)
                         + sizeof(short);
            image.AsSpan(offset, reader.GetHeapSize(HeapIndex.String) < 0x10000 ? 2 : 4).Fill(0xFF);
        }

        File.WriteAllBytes(assemblyPath, image);
    }

    [Theory]
    [InlineData(Platform.X86, "built for 32-bit x86")]
    [InlineData(null, "mixed-mode image with native code")]
    public void Methods_AnImageTheRuntimeRefuses_IsNamedWithTheReason(Platform? platform, string reason)
    {
        using var tree = new TempTree("inventory");
        var refused = Path.Combine(tree.Root, "native", "Refused.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(refused)!);
        if (platform is { } target)
        {
            EmitFor(refused, target, "public class C { public void M() { } }");
        }
        else
        {
            MixedModeAssemblyFixture.WriteMixedModeAssembly(refused, MixedModeAssemblyFixture.IlMethod("Run"));
        }

        EmitFixture.Emit(tree.Root, "Good", GoodSource, "Good.cs");

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var line = Assert.Single(InventoryLines(slice));
        Assert.StartsWith("Assembly inventory: not read", line, StringComparison.Ordinal);
        Assert.Contains(reason, line, StringComparison.Ordinal);
        Assert.Contains("native/Refused.dll", line, StringComparison.Ordinal);
        Assert.Contains("Good.Fine", Names(slice, "Good.dll"));
        AssertNoRootIn(slice, tree.Root);
    }

    [Fact]
    public void Methods_DamagedFilesAreNamedAndNativeLibrariesAreNot()
    {
        using var tree = new TempTree("inventory");
        var good = EmitFixture.Emit(tree.Root, "Good", GoodSource, "Good.cs");
        var image = File.ReadAllBytes(good);
        File.WriteAllBytes(Path.Combine(tree.Root, "Truncated.dll"), image[..200]);
        File.WriteAllText(Path.Combine(tree.Root, "Pointer.dll"), "version https://git-lfs.github.com/spec/v1\n");
        File.WriteAllBytes(Path.Combine(tree.Root, "Native.dll"), WithoutClrHeader(image));

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var line = Assert.Single(InventoryLines(slice));
        Assert.Contains("Pointer.dll, Truncated.dll", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Native.dll", line, StringComparison.Ordinal);
        Assert.Contains("Good.Fine", Names(slice, "Good.dll"));
    }

    [Fact]
    public void Methods_ASecondBuildWithTheSameIdentity_IsNamed_AndACopyIsNot()
    {
        using var tree = new TempTree("inventory");
        var first = Directory.CreateDirectory(Path.Combine(tree.Root, "a")).FullName;
        var second = Directory.CreateDirectory(Path.Combine(tree.Root, "b")).FullName;
        var third = Directory.CreateDirectory(Path.Combine(tree.Root, "c")).FullName;
        var built = EmitFixture.Emit(first, "Twin", "public class One { public void A() { } }", "One.cs");
        EmitFixture.Emit(second, "Twin", "public class Two { public void B() { } }", "Two.cs");
        File.Copy(built, Path.Combine(third, "Twin.dll"));

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var line = Assert.Single(InventoryLines(slice));
        Assert.Contains("same assembly identity", line, StringComparison.Ordinal);
        Assert.Contains("b/Twin.dll (read a/Twin.dll)", line, StringComparison.Ordinal);
        Assert.DoesNotContain("c/Twin.dll", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Methods_ACopyThatReadsEveryMember_IsPreferredToOneThatDropsOne()
    {
        using var tree = new TempTree("inventory");
        using var packages = new TempTree("inventory-pkg");
        var package = EmitFixture.Emit(packages.Root, "InventoryPkg", PackageSource, "Pkg.cs");
        var library = Directory.CreateDirectory(Path.Combine(tree.Root, "a")).FullName;
        var output = Directory.CreateDirectory(Path.Combine(tree.Root, "z")).FullName;
        // Every type loads without the package, so only the one method is lost in a/.
        var built = EmitFixture.Emit(library, "Core", """
            public class Core { public void Ok() { } public void Needs(InventoryPkg.Token token) { } }
            """, "Core.cs", package);
        File.Copy(built, Path.Combine(output, "Core.dll"));
        File.Copy(package, Path.Combine(output, "InventoryPkg.dll"));

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var needs = Assert.Single(slice.Methods!, method => method.Name == "Needs");
        Assert.Equal("z/Core.dll", needs.Path);
        Assert.Empty(InventoryLines(slice));
    }

    // The attributes of a member with an unresolvable one are read from metadata, those of its
    // twin by reflection. Both must encode the same arguments the same way.
    [Fact]
    public void Methods_AnAttributeReadFromMetadata_IsEncodedAsReflectionEncodesIt()
    {
        const string attributes = """
            [Sample("text", 7, true, null, typeof(System.Collections.Generic.List<int>),
                new[] { 1, 2 }, System.AttributeTargets.Class, Named = new[] { "a", "b" }, Boxed = 'c')]
            """;
        using var tree = new TempTree("inventory");
        using var packages = new TempTree("inventory-pkg");
        var package = EmitFixture.Emit(packages.Root, "InventoryPkg", PackageSource, "Pkg.cs");
        EmitFixture.Emit(tree.Root, "Attributed", $$"""
            using System;

            public sealed class SampleAttribute : Attribute
            {
                public SampleAttribute(string a, int b, bool c, string d, Type e, int[] f, AttributeTargets g) { }
                public string[] Named { get; set; }
                public object Boxed { get; set; }
            }

            public class Holder
            {
                {{attributes}} public void Listed() { }
                {{attributes}} [InventoryPkg.Mark] public void Recovered() { }
            }
            """, "Attributed.cs", package);

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        string Sample(string method) => JsonSerializer.Serialize(Assert.Single(slice.Methods!, m => m.Name == method)
            .CustomAttributes!.Single(attribute => attribute.Name == "SampleAttribute"));
        Assert.Equal(Sample("Listed"), Sample("Recovered"));
        Assert.Empty(InventoryLines(slice));
    }

    [Fact]
    public void Methods_ManyFilesOfOneCause_AreAllNamedOnOneLine()
    {
        using var tree = new TempTree("inventory");
        for (var index = 10; index < 25; index++)
        {
            File.WriteAllText(Path.Combine(tree.Root, $"Broken{index}.dll"), "not a PE image");
        }

        EmitFixture.Emit(tree.Root, "Good", GoodSource, "Good.cs");

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        var line = Assert.Single(InventoryLines(slice));
        Assert.All(Enumerable.Range(10, 15),
            index => Assert.Contains($"Broken{index}.dll", line, StringComparison.Ordinal));
    }

    [Fact]
    public void Crypto_CarriesTheInventoryLossesOfItsReachability()
    {
        using var tree = new TempTree("inventory");
        using var packages = new TempTree("inventory-pkg");
        WriteLibraryTree(tree.Root, packages.Root, withPackage: false);

        var result = CryptoAnalyzer.Analyze(tree.Root);

        Assert.Contains(result.Diagnostics,
            line => line.StartsWith("Assembly inventory: read in part", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("dosai.services")]
    [InlineData("dosai.ai_components")]
    [InlineData("dosai.reachability")]
    public void Mcp_PayloadsBuiltFromTheMethodsSlice_CarryTheInventoryLosses(string tool)
    {
        using var tree = new TempTree("inventory");
        using var packages = new TempTree("inventory-pkg");
        WriteLibraryTree(tree.Root, packages.Root, withPackage: false);
        var request = JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "tools/call",
            @params = new { name = tool, arguments = new { path = tree.Root } }
        });
        using var input = new StringReader(request + "\n");
        using var output = new StringWriter();

        McpServer.Run(tree.Root, null, null, tree.Root, input, output);

        Assert.Contains("Assembly inventory: read in part", output.ToString(), StringComparison.Ordinal);
    }

    private static void WriteLibraryTree(string root, string packageDirectory, bool withPackage)
    {
        var package = EmitFixture.Emit(packageDirectory, "InventoryPkg", PackageSource, "Pkg.cs");
        var lib = Directory.CreateDirectory(Path.Combine(root, "lib")).FullName;
        EmitFixture.Emit(lib, "Library", LibrarySource, "Library.cs", package);
        EmitFixture.Emit(root, "Good", GoodSource, "Good.cs");
        if (withPackage)
        {
            File.Copy(package, Path.Combine(lib, "InventoryPkg.dll"));
        }
    }

    private static void EmitFor(string path, Platform platform, string source)
    {
        var references = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference);
        var compilation = CSharpCompilation.Create(Path.GetFileNameWithoutExtension(path),
            [CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8))], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, platform: platform));
        Assert.True(compilation.Emit(path).Success);
    }

    // The image of a native library: a PE file whose CLR header directory is empty.
    private static byte[] WithoutClrHeader(byte[] image)
    {
        var copy = (byte[])image.Clone();
        using var peReader = new PEReader(new MemoryStream(image));
        var headers = peReader.PEHeaders;
        var directories = headers.PEHeader!.Magic == PEMagic.PE32Plus ? 112 : 96;
        var clrEntry = headers.PEHeaderStartOffset + directories + 14 * 8;
        BinaryPrimitives.WriteInt64LittleEndian(copy.AsSpan(clrEntry), 0);
        return copy;
    }

    private static List<string> Names(MethodsSlice slice, string file)
        => (slice.Methods ?? []).Where(method => method.FileName == file)
            .Select(method => $"{method.ClassName}.{method.Name}").ToList();

    private static List<string> InventoryLines(MethodsSlice slice)
        => (slice.Diagnostics ?? [])
            .Where(line => line.StartsWith("Assembly inventory: ", StringComparison.Ordinal)).ToList();

    private static void AssertNoRootIn(MethodsSlice slice, string root)
        => Assert.DoesNotContain(InventoryLines(slice), line => line.Contains(root, StringComparison.Ordinal));
}
