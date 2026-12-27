using Depscan.DataFlow;
using Depscan;
using Xunit;

namespace Dosai.Tests;

// After ?. the call is made on the value before the question mark, so that value flows as it does
// without one. Each method is named for whether its source must reach a sink (_YES) or not (_NO),
// and the source pass and the scan of the build must give the same answer.
public sealed class ConditionalAccessFlowTests
{
    private const string CSharpSource = """
        using System;
        using System.Diagnostics;

        public static class Classic
        {
            public static void Run(this string text) => Process.Start(text);
            public static void Fail(this string text) => throw new InvalidOperationException(text);
        }
        public class Node
        {
            public Node(string name) { Name = name; }
            public string Name;
            public Node? Next() => this;
            public string Read() => Name;
            public void Run() => Process.Start(Name);
        }

        public static class Program
        {
            public static void Main() { }
            static string? Input() => Console.ReadLine();
            static void F01_Extension_YES() { Input()?.Run(); }
            static void F02_ExtensionOfClean_NO() { var t = Input(); "ls"?.Run(); }
            static void F03_Returned_YES() { Process.Start(Input()?.Trim()!); }
            static void F04_Chain_YES() { var t = Input(); Process.Start(t?.Trim()?.ToUpper()?.Substring(1)!); }
            static void F05_ChainIntoSink_YES() { var t = Input(); t?.Trim()?.ToUpper().Run(); }
            static void F06_Thrown_YES()
            {
                var t = Input();
                try { t?.Fail(); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F07_OwnMethods_YES() { var n = new Node(Input()!); Process.Start(n?.Next()?.Read()!); }
            static void F08_OwnMethodsClean_NO()
            {
                var t = Input(); var n = new Node("ls"); Process.Start(n?.Next()?.Read()!);
            }
            static void F09_Indexed_YES() { var t = Input()?.Split(' '); Process.Start(t?[0]!); }
            static void F10_Argument_YES() { var t = Input(); Process.Start("ls"?.Insert(0, t!)!); }
        }
        """;

    private const string VisualBasicSource = """
        Imports System
        Imports System.Diagnostics
        Imports System.Runtime.CompilerServices

        Public Module Classic
            <Extension>
            Public Sub Run(text As String)
                Process.Start(text)
            End Sub
        End Module

        Public Module Program
            Public Sub Main()
            End Sub
            Sub F01_Extension_YES()
                Console.ReadLine()?.Run()
            End Sub
            Sub F02_Chain_YES()
                Dim t = Console.ReadLine()
                Process.Start(t?.Trim()?.ToUpper())
            End Sub
            Sub F03_Clean_NO()
                Dim t = Console.ReadLine()
                Dim clean = "ls"
                Process.Start(clean?.Trim())
            End Sub
        End Module
        """;

    [Fact]
    public void DataFlows_CSharp_FollowsTheValueBeforeTheQuestionMark() =>
        Assert.Equal(Expected(CSharpSource), Source("Program.cs", CSharpSource));

    [Fact]
    public void DataFlows_CSharpBuild_GivesTheSameFlows()
    {
        using var tree = new TempTree("conditional-access-built");
        var dll = EmitFixture.EmitApplication(Path.Combine(tree.Root, "app.dll"), "app", ("Program.cs", CSharpSource));

        Assert.Equal(Expected(CSharpSource), Reached(dll, CSharpSource));
    }

    [Fact]
    public void DataFlows_VisualBasic_FollowsTheValueBeforeTheQuestionMark() =>
        Assert.Equal(Expected(VisualBasicSource), Source("Program.vb", VisualBasicSource));

    [Fact]
    public void DataFlows_VisualBasicBuild_GivesTheSameFlows()
    {
        using var tree = new TempTree("conditional-access-built-vb");
        var dll = EmitFixture.EmitApplicationVisualBasic(
            Path.Combine(tree.Root, "app.dll"), "app", ("Program.vb", VisualBasicSource));

        Assert.Equal(Expected(VisualBasicSource), Reached(dll, VisualBasicSource));
    }

    private static List<string> Named(string source) =>
        System.Text.RegularExpressions.Regex.Matches(source, @"F\d\d\w+?_(?:YES|NO)(?=\()")
            .Select(match => match.Value).Distinct().Order(StringComparer.Ordinal).ToList();

    private static List<string> Expected(string source) =>
        Named(source).Where(name => name.EndsWith("_YES", StringComparison.Ordinal)).ToList();

    private static List<string> Source(string fileName, string source)
    {
        using var tree = new TempTree("conditional-access");
        File.WriteAllText(Path.Combine(tree.Root, fileName), source);
        return Reached(tree.Root, source);
    }

    private static List<string> Reached(string path, string source)
    {
        var result = DataFlowAnalyzer.Analyze(path, null);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var reached = result.Slices.Select(slice => nodes[slice.SourceId].MethodName).ToHashSet(StringComparer.Ordinal);
        return Named(source).Where(reached.Contains).ToList();
    }
}
