using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     A copy into a <c>MemoryStream</c> writes no file, and the assembly pass drops its file sink
///     when every load of the destination is statically a <c>MemoryStream</c>. A built tree still
///     reported the copy when the destination came out of an array element, a <c>List&lt;T&gt;</c>
///     item, a <c>Lazy&lt;T&gt;</c> value, a tuple element, a generic method's result or a
///     <c>ref</c>, <c>out</c> or <c>in</c> parameter or <c>ref</c> local: the pass knew the type of
///     a local, a parameter, a field or a plain call, and none of these. The copies into a
///     <c>FileStream</c> or a plain <c>Stream</c> reached the same ways keep their sinks.
/// </summary>
public sealed class Issue180MemoryStreamLoadTests
{
    private const string Program = """
        using System;
        using System.Collections.Generic;
        using System.IO;

        public static class Program
        {
            public static void Main()
            {
                Element(new[] { new MemoryStream() });
                Listed(new List<MemoryStream> { new MemoryStream() });
                Lazily(new Lazy<MemoryStream>(() => new MemoryStream()));
                Paired((new MemoryStream(), 1));
                Generic();
                var buffer = new MemoryStream();
                ByRef(ref buffer);
                ByOut(out var written);
                ByIn(in buffer);
                RefLocal(new[] { new MemoryStream() });
                DiskElement(new Stream[] { File.Create("a.bin") });
                DiskListed(new List<FileStream> { File.Create("b.bin") });
                DiskGeneric();
                DiskByRef(ref buffer);
                DiskPaired((File.Create("c.bin"), 1));
            }

            private static void Element(MemoryStream[] buffers) { Console.OpenStandardInput().CopyTo(buffers[0]); }

            private static void Listed(List<MemoryStream> buffers) { Console.OpenStandardInput().CopyTo(buffers[0]); }

            private static void Lazily(Lazy<MemoryStream> buffer) { Console.OpenStandardInput().CopyTo(buffer.Value); }

            private static void Paired((MemoryStream Buffer, int Size) pair) { Console.OpenStandardInput().CopyTo(pair.Buffer); }

            private static T Make<T>() where T : new() => new T();

            private static void Generic() { Console.OpenStandardInput().CopyTo(Make<MemoryStream>()); }

            private static void ByRef(ref MemoryStream buffer) { Console.OpenStandardInput().CopyTo(buffer); }

            private static void ByOut(out MemoryStream buffer)
            {
                buffer = new MemoryStream();
                Console.OpenStandardInput().CopyTo(buffer);
            }

            private static void ByIn(in MemoryStream buffer) { Console.OpenStandardInput().CopyTo(buffer); }

            private static void RefLocal(MemoryStream[] buffers)
            {
                ref MemoryStream slot = ref buffers[0];
                Console.OpenStandardInput().CopyTo(slot);
            }

            private static void DiskElement(Stream[] targets) { Console.OpenStandardInput().CopyTo(targets[0]); }

            private static void DiskListed(List<FileStream> targets) { Console.OpenStandardInput().CopyTo(targets[0]); }

            private static void DiskGeneric() { Console.OpenStandardInput().CopyTo(Make<FileStreamHolder>().Target); }

            private static void DiskByRef(ref MemoryStream unused)
            {
                Stream target = File.Create("d.bin");
                Console.OpenStandardInput().CopyTo(target);
            }

            private static void DiskPaired((FileStream Target, int Size) pair) { Console.OpenStandardInput().CopyTo(pair.Target); }
        }

        public sealed class FileStreamHolder
        {
            public Stream Target = File.Create("e.bin");
        }
        """;

    private static List<string> CopySinkMethods()
    {
        using var fixture = new TempTree("issue180");
        EmitFixture.EmitApplication(Path.Combine(fixture.Root, "App.dll"), "App", (Path.Combine(fixture.Root, "Program.cs"), Program));

        var result = DataFlowAnalyzer.Analyze(Path.Combine(fixture.Root, "App.dll"));
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        return result.Slices
            .Where(slice => slice.SinkCategory == "file" && nodes[slice.SinkId].Name == "CopyTo")
            .Select(slice => nodes[slice.SinkId].MethodName ?? "")
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    [Fact]
    public void DataFlows_BuiltTree_CopyIntoAMemoryStreamReachedAnyWay_IsNoFileSink()
    {
        var methods = CopySinkMethods();

        foreach (var shape in new[] { "Element", "Listed", "Lazily", "Paired", "Generic", "ByRef", "ByOut", "ByIn", "RefLocal" })
        {
            Assert.DoesNotContain(shape, methods);
        }
    }

    [Fact]
    public void DataFlows_BuiltTree_CopyIntoAFileOrPlainStreamReachedTheSameWays_KeepsItsSink()
    {
        var methods = CopySinkMethods();

        Assert.Equal(["DiskByRef", "DiskElement", "DiskGeneric", "DiskListed", "DiskPaired"], methods);
    }
}
