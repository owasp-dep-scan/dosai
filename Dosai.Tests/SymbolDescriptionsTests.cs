using System.Runtime.CompilerServices;
using Depscan.DataFlow;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Dosai.Tests;

// The table for the text of a symbol in the data-flow pass (pull request #203).
public sealed class SymbolDescriptionsTests
{
    private int _renders;
    private Func<ISymbol, string> _textOf = symbol => symbol.ToDisplayString();

    private SymbolDescriptions CreateSut() => new(symbol =>
    {
        _renders++;
        return _textOf(symbol);
    });

    private static List<IMethodSymbol> OverloadsOfRun()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "class First { } class Second { } class Sample { void Run(First value) { } void Run(Second value) { } }");
        var compilation = CSharpCompilation.Create("sample", [tree]);
        return [.. compilation.GetTypeByMetadataName("Sample")!.GetMembers("Run").OfType<IMethodSymbol>()];
    }

    private static List<IMethodSymbol> ConstructionsOfKeep()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "class First { } class Second { } class Sample { void Keep<T>(T value) { } }");
        var compilation = CSharpCompilation.Create("sample", [tree]);
        var keep = compilation.GetTypeByMetadataName("Sample")!.GetMembers("Keep").OfType<IMethodSymbol>().Single();
        return
        [
            keep.Construct(compilation.GetTypeByMetadataName("First")!),
            keep.Construct(compilation.GetTypeByMetadataName("Second")!),
        ];
    }

    // In a method of its own, since a Debug build keeps a local alive until its method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference AskedAndLetGo(SymbolDescriptions sut)
    {
        var run = OverloadsOfRun()[0];
        sut.Of(run);
        return new WeakReference(run);
    }

    [Fact]
    public void Of_ASymbolAskedTwice_IsRenderedOnce()
    {
        var run = OverloadsOfRun()[0];
        var sut = CreateSut();

        var first = sut.Of(run);
        var second = sut.Of(run);

        Assert.Equal(1, _renders);
        Assert.Same(first, second);
    }

    [Fact]
    public void Of_ATextAsLongAsTheLimit_IsKept()
    {
        var run = OverloadsOfRun()[0];
        _textOf = _ => new string('x', SymbolDescriptions.LongestKept);
        var sut = CreateSut();

        sut.Of(run);
        sut.Of(run);

        Assert.Equal(1, _renders);
    }

    [Fact]
    public void Of_ATextLongerThanTheLimit_IsNotKept()
    {
        var run = OverloadsOfRun()[0];
        _textOf = _ => new string('x', SymbolDescriptions.LongestKept + 1);
        var sut = CreateSut();

        sut.Of(run);
        sut.Of(run);

        Assert.Equal(2, _renders);
    }

    [Fact]
    public void Of_ATextLongerThanTheLimit_IsGivenWhole()
    {
        var run = OverloadsOfRun()[0];
        var longText = new string('x', SymbolDescriptions.LongestKept + 1);
        _textOf = _ => longText;
        var sut = CreateSut();

        var given = sut.Of(run);

        Assert.Equal(longText, given);
    }

    [Fact]
    public void Of_TwoOverloads_GivesEachItsOwnText()
    {
        var overloads = OverloadsOfRun();
        var sut = CreateSut();

        var texts = overloads.Select(sut.Of).ToList();

        Assert.Equal(["Sample.Run(First)", "Sample.Run(Second)"], texts);
    }

    [Fact]
    public void Of_TwoConstructionsOfOneMethod_GivesEachItsOwnText()
    {
        var constructions = ConstructionsOfKeep();
        var sut = CreateSut();

        var texts = constructions.Select(sut.Of).ToList();

        Assert.Equal(["Sample.Keep<First>(First)", "Sample.Keep<Second>(Second)"], texts);
    }

    [Fact]
    public void Of_ASymbolThatNothingElseHolds_IsLetGo()
    {
        var sut = CreateSut();

        var symbol = AskedAndLetGo(sut);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(symbol.IsAlive, "The table holds on to a symbol that nothing else holds.");
        GC.KeepAlive(sut);
    }

    [Fact]
    public void DataFlows_AMethodAndACallOfIt_AreNamedByOneTable()
    {
        using var tree = new TempTree("symbol-texts");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), """
            using System;
            using System.Diagnostics;

            static class Program
            {
                static string Ask() => Console.ReadLine();

                static void Main()
                {
                    Process.Start(Ask());
                }
            }
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        var summary = Assert.Single(result.MethodSummaries, method => method.Method == "Program.Ask()");
        var call = Assert.Single(result.Nodes, node => node.Kind == "CallSummary");
        Assert.Same(summary.Method, call.Symbol);
    }

    [Fact]
    public void DataFlows_TwoConstructionsOfOneMethod_AreNamedApart()
    {
        using var tree = new TempTree("symbol-texts-generic");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), """
            using System;
            using System.Diagnostics;

            static class Program
            {
                static T Keep<T>(T value) => value;

                static void Main()
                {
                    Process.Start(Keep(Console.ReadLine()));
                    Process.Start(Keep(new[] { Console.ReadLine() })[0]);
                }
            }
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        var calls = result.Nodes.Where(node => node.Kind == "CallSummary").Select(node => node.Symbol);
        Assert.Equal(["Program.Keep(string)", "Program.Keep(string[])"], calls);
    }
}
