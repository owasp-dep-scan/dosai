using System.Reflection;
using Depscan.Assemblies;
using Xunit;

namespace Dosai.Tests;

public sealed class AssemblyAttributeReaderTests
{
    public enum Declared { InTheSameDll, InAnotherDll }

    [Theory]
    [InlineData(Declared.InTheSameDll)]
    [InlineData(Declared.InAnotherDll)]
    public void Read_NestedAttribute_IsNamedThroughItsOuterTypes(Declared place) =>
        Assert.Equal("Outer.T0+T1+DeepAttribute", NameOfAttributeInside(levels: 2, place));

    [Theory]
    [InlineData(Declared.InTheSameDll)]
    [InlineData(Declared.InAnotherDll)]
    public void Read_AttributeInsideMoreThan64Types_IsNamedThrough64OfThem(Declared place)
    {
        var name = NameOfAttributeInside(levels: 100, place);

        Assert.Equal(64 + 1, name.Split('+').Length);
        Assert.EndsWith("+DeepAttribute", name, StringComparison.Ordinal);
    }

    private static string NameOfAttributeInside(int levels, Declared place)
    {
        var outer = Enumerable.Range(0, levels).Select(level => $"T{level}").ToList();
        var attribute = string.Concat(outer.Select(type => $"public class {type} {{ "))
            + "public sealed class DeepAttribute : System.Attribute { }" + new string('}', levels);
        var marked = $"public class Marked {{ [Outer.{string.Join('.', outer)}.Deep] public void Here() {{ }} }}";
        using var tree = new TempTree("nested-attribute");
        var dll = place == Declared.InTheSameDll
            ? EmitFixture.Emit(tree.Root, "Marked", $"namespace Outer {{ {attribute} }} {marked}", "Marked.cs")
            : EmitFixture.Emit(tree.Root, "Marked", marked, "Marked.cs",
                EmitFixture.Emit(tree.Root, "Attributes", $"namespace Outer {{ {attribute} }}", "Attributes.cs"));

        var assembly = Assembly.Load(File.ReadAllBytes(dll));
        using var reader = new AssemblyAttributeReader(assembly, dll);
        var (attributes, _) = reader.Read(assembly.GetType("Marked")!.GetMethod("Here")!);
        return Assert.Single(attributes).FullName!;
    }
}
