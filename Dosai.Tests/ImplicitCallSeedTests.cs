using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     <c>--dependency-flows reachable</c> on an unbuilt program starts from the package members
///     the compiler calls for it, and not from a member only <c>nameof</c> names. Every member of
///     the fixture package holds a flow of its own, so a slice in it says its body was analyzed.
/// </summary>
public sealed class ImplicitCallSeedTests
{
    private const string Package = """
        using System;
        using System.Collections;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Runtime.CompilerServices;
        using System.Threading.Tasks;

        namespace FakePkg;

        public class Pt { public void Deconstruct(out int a, out int b) { a = b = 1; Process.Start(Console.ReadLine()); } }
        public class Seq
        {
            public int Length { get { Process.Start(Console.ReadLine()); return 3; } }
            public int this[int i] { get { Process.Start(Console.ReadLine()); return 1; } }
            public Seq Slice(int a, int b) { Process.Start(Console.ReadLine()); return this; }
        }
        public class Aw { public AwR GetAwaiter() { Process.Start(Console.ReadLine()); return new(); } }
        public class AwR : INotifyCompletion
        {
            public bool IsCompleted { get { Process.Start(Console.ReadLine()); return true; } }
            public void OnCompleted(Action a) { }
            public int GetResult() { Process.Start(Console.ReadLine()); return 1; }
        }
        public class Items { public Walker GetEnumerator() { Process.Start(Console.ReadLine()); return new(); } }
        public class Walker
        {
            public bool MoveNext() { Process.Start(Console.ReadLine()); return false; }
            public int Current { get { Process.Start(Console.ReadLine()); return 1; } }
        }
        public ref struct Duck { public void Dispose() { Process.Start(Console.ReadLine()); } }
        public class DuckAsync { public ValueTask DisposeAsync() { Process.Start(Console.ReadLine()); return default; } }
        [CollectionBuilder(typeof(Builder), "Create")]
        public class Made : IEnumerable<int> { public IEnumerator<int> GetEnumerator() { yield break; } IEnumerator IEnumerable.GetEnumerator() => null; }
        public static class Builder { public static Made Create(ReadOnlySpan<int> items) { Process.Start(Console.ReadLine()); return new(); } }
        public class Pinned { static int value; public ref int GetPinnableReference() { Process.Start(Console.ReadLine()); return ref value; } }
        public struct Number
        {
            public static implicit operator Number(int x) { Process.Start(Console.ReadLine()); return default; }
            public static Number operator &(Number a, Number b) { Process.Start(Console.ReadLine()); return a; }
            public static bool operator true(Number a) => true;
            public static bool operator false(Number a) { Process.Start(Console.ReadLine()); return false; }
        }
        public class Named
        {
            public string Read { get { Process.Start(Console.ReadLine()); return ""; } }
            public string Both { get { Process.Start(Console.ReadLine()); return ""; } set { Process.Start(Console.ReadLine()); } }
        }
        """;

    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
            <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
          </PropertyGroup>
          <ItemGroup>
            <Reference Include="FakePkg">
              <HintPath>..\packages\Fake.1.0\lib\net11.0\FakePkg.dll</HintPath>
            </Reference>
          </ItemGroup>
        </Project>
        """;

    private const string Program = """
        using System;
        using FakePkg;

        public static class Program
        {
            public static async System.Threading.Tasks.Task Main()
            {
                var (a, b) = new Pt();
                _ = new Seq()[^1];
                _ = new Seq()[0..1];
                _ = await new Aw();
                foreach (var item in new Items()) { }
                Disposals();
                await using var asynchronous = new DuckAsync();
                Made made = [1, 2];
                Number n = 5;
                if (n && n) { }
                Console.WriteLine(nameof(Named.Read));
                new Named().Both += "x";
                Fixed();
            }

            static void Disposals() { using Duck duck = new(); }

            static unsafe void Fixed() { fixed (int* p = new Pinned()) { } }
        }
        """;

    private static List<string> ReachedBodies(string program, string programName, string projectName, string project)
    {
        using var fixture = new TempTree("implicit-seeds");
        var app = Path.Combine(fixture.Root, "app");
        var lib = Path.Combine(fixture.Root, "packages", "Fake.1.0", "lib", "net11.0");
        Directory.CreateDirectory(app);
        Directory.CreateDirectory(lib);
        File.WriteAllText(Path.Combine(app, projectName), project);
        File.WriteAllText(Path.Combine(app, programName), program);
        EmitFixture.EmitWithUnsafeCode(lib, "FakePkg", Package, Path.Combine(fixture.Root, "FakePkg.cs"));
        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Root);
        }

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices
            .Where(slice => slice.Scope == "dependency")
            .Select(slice => $"{nodes[slice.SinkId].ClassName}.{nodes[slice.SinkId].MethodName}")
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
    }

    private static void AssertReached(List<string> reached, string[] expected, string[] unexpected)
    {
        var missing = expected.Except(reached, StringComparer.Ordinal).ToList();
        var extra = unexpected.Intersect(reached, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0 && extra.Count == 0, $"missing {string.Join(", ", missing)}; unexpected {string.Join(", ", extra)}; reached {string.Join(", ", reached)}");
    }

    [Fact]
    public void Reachable_UnbuiltProgram_SeedsFromTheCallsTheCompilerAdds() => AssertReached(
        ReachedBodies(Program, "Program.cs", "App.csproj", Project),
        [
            "Pt.Deconstruct", "Seq.get_Length", "Seq.get_Item", "Seq.Slice", "Aw.GetAwaiter", "AwR.get_IsCompleted", "AwR.GetResult",
            "Items.GetEnumerator", "Walker.MoveNext", "Walker.get_Current", "Duck.Dispose", "DuckAsync.DisposeAsync", "Builder.Create",
            "Pinned.GetPinnableReference", "Number.op_Implicit", "Number.op_BitwiseAnd", "Number.op_False", "Named.get_Both", "Named.set_Both"
        ],
        ["Named.get_Read"]);

    [Fact]
    public void Reachable_UnbuiltVisualBasicProgram_SeedsFromTheCallsTheCompilerAdds() => AssertReached(
        ReachedBodies("""
            Imports System
            Imports FakePkg

            Module Program
                Sub Main()
                    For Each item In New Items()
                    Next
                    Dim n As Number = 5
                    Console.WriteLine(NameOf(Named.Read))
                    Dim holder As New Named()
                    holder.Both &= "x"
                End Sub
            End Module
            """, "Program.vb", "App.vbproj", Project),
        ["Items.GetEnumerator", "Walker.MoveNext", "Walker.get_Current", "Number.op_Implicit", "Named.get_Both", "Named.set_Both"],
        ["Named.get_Read", "Pt.Deconstruct", "Duck.Dispose"]);
}
