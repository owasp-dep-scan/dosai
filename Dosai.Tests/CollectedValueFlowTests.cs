using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

public sealed class CollectedValueFlowTests
{
    private const string Members = """
        // What goes into a builder comes out of it.
        static void Append(string text)
        {
            var made = new StringBuilder();
            made.Append(text);
            Process.Start(made.ToString());
        }
        static void Case1() => Append(Console.ReadLine());
        static void Chain(string text)
        {
            var made = new StringBuilder();
            made.Append("run ").Append(text).Append(';');
            Process.Start(made.ToString());
        }
        static void Case2() => Chain(Console.ReadLine());
        static void Case3()
        {
            var made = new StringBuilder();
            made.Append("run ").Append(Console.ReadLine()).Append(';');
            Process.Start(made.ToString());
        }
        static void Case4() =>
            Process.Start(new StringBuilder().Append(Console.ReadLine()).Append(';').ToString());
        static void Format(string text)
        {
            var made = new StringBuilder();
            made.AppendFormat("run {0}", text).AppendLine();
            Process.Start(made.ToString());
        }
        static void Case5() => Format(Console.ReadLine());
        static void Case6()
        {
            var made = new StringBuilder("run {0}");
            made.Replace("{0}", Console.ReadLine());
            Process.Start(made.ToString());
        }

        // The same for a list, a dictionary, an array and a linked list.
        static void InAList(string text)
        {
            var parts = new List<string>();
            if (Flag()) parts.Add(text);
            Process.Start(string.Join(" ", parts));
        }
        static void Case7() => InAList(Console.ReadLine());
        static void InADictionary(string text)
        {
            var parts = new Dictionary<string, string>();
            parts["k"] = text;
            Process.Start(parts["k"]);
        }
        static void Case8() => InADictionary(Console.ReadLine());
        static void InAnArray(string text)
        {
            var parts = new string[1][];
            parts[0] = new string[1];
            parts[0][0] = text;
            Process.Start(parts[0][0]);
        }
        static void Case9() => InAnArray(Console.ReadLine());
        static void Case10()
        {
            var parts = new LinkedList<string>();
            parts.AddLast(Console.ReadLine());
            Process.Start(string.Join(" ", parts));
        }

        // A builder or a list that an object keeps holds it for the object's other methods, each member its own.
        class Query
        {
            readonly StringBuilder text = new StringBuilder();
            readonly List<string> notes = new List<string>();
            public void Where(string given) { text.Append(" and ").Append(given); }
            public void Note(string given) { notes.Add(given); }
            public void Run() { Process.Start(text.ToString()); }
        }
        static void Case11() { var query = new Query(); query.Where(Console.ReadLine()); query.Run(); }
        static void Case12() { var query = new Query(); query.Note(Console.ReadLine()); query.Run(); }

        // A helper fills the builder or the list that its caller passed.
        static void Fill(StringBuilder made, string text) { made.Append(text); }
        static void Case13()
        {
            var made = new StringBuilder();
            Fill(made, Console.ReadLine());
            Process.Start(made.ToString());
        }
        static void FillThrough(StringBuilder made, string text) { Fill(made, text); }
        static void Pass(string text)
        {
            var made = new StringBuilder();
            FillThrough(made, text);
            Process.Start(made.ToString());
        }
        static void Case14() => Pass(Console.ReadLine());
        static void Read(List<string> lines) { lines.Add(Console.ReadLine()); }
        static void Case15() { var lines = new List<string>(); Read(lines); Process.Start(lines[0]); }

        // What stays clean: another builder, a string, which no call changes, and a builder that the helper made anew.
        static void Drop(string text) { }
        static void Two(string text)
        {
            var noted = new StringBuilder();
            noted.Append(text);
            var made = new StringBuilder();
            made.Append("ls");
            Drop(noted.ToString());
            Process.Start(made.ToString());
        }
        static void Case16() => Two(Console.ReadLine());
        static void Case17() { var word = "ls"; word.Insert(0, Console.ReadLine()); Process.Start(word); }
        static void FillOther(StringBuilder made, StringBuilder noted, string text) { noted.Append(text); }
        static void Case18()
        {
            var made = new StringBuilder("ls");
            FillOther(made, new StringBuilder(), Console.ReadLine());
            Process.Start(made.ToString());
        }
        static void FillNew(StringBuilder made, string text) { made = new StringBuilder(); made.Append(text); }
        static void Case19()
        {
            var made = new StringBuilder("ls");
            FillNew(made, Console.ReadLine());
            Process.Start(made.ToString());
        }

        // No call changes an immutable list: the list that Add returns holds the value. A builder of one is changed.
        static void Case20()
        {
            var parts = System.Collections.Immutable.ImmutableList.Create("ls");
            parts.Add(Console.ReadLine());
            Process.Start(string.Join(" ", parts));
        }
        static void Case21()
        {
            var parts = System.Collections.Immutable.ImmutableList.Create("ls");
            parts = parts.Add(Console.ReadLine());
            Process.Start(string.Join(" ", parts));
        }
        static void Case22()
        {
            var parts = System.Collections.Immutable.ImmutableList.CreateBuilder<string>();
            parts.Add(Console.ReadLine());
            Process.Start(string.Join(" ", parts));
        }

        // Started before the value comes, cleared, searched for or used as a key: none of these holds the value.
        // What is appended after the clearing or stored under a key does.
        static void RunThenKeep(List<string> parts, string text) { Process.Start(parts[0]); parts.Add(text); }
        static void Case23() { var parts = new List<string> { "ls" }; RunThenKeep(parts, Console.ReadLine()); }
        static void Case24()
        {
            var made = new StringBuilder();
            made.Append(Console.ReadLine());
            Process.Start(made.Clear().Append("ls").ToString());
        }
        static void Case25()
        {
            var made = new StringBuilder("ls -a");
            made.Replace(Console.ReadLine(), "");
            Process.Start(made.ToString());
        }
        static void Case26()
        {
            var made = new StringBuilder("ls");
            made.Clear().Append(Console.ReadLine());
            Process.Start(made.ToString());
        }
        class Known
        {
            readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> tools = new();
            public void Name(string given) { tools.TryAdd(given, "ls"); }
            public void Keep(string given) { tools.TryAdd("k", given); }
            public void NameAgain(string given) { tools.AddOrUpdate(given, "ls", (name, tool) => tool); }
            public void KeepAgain(string given) { tools.AddOrUpdate("k", given, (name, tool) => tool); }
            public void Run() { foreach (var tool in tools.Values) Process.Start(tool); }
        }
        static void Case27() { var known = new Known(); known.Name(Console.ReadLine()); known.Run(); }
        static void Case28() { var known = new Known(); known.Keep(Console.ReadLine()); known.Run(); }
        static void Case29() { var known = new Known(); known.NameAgain(Console.ReadLine()); known.Run(); }
        static void Case30() { var known = new Known(); known.KeepAgain(Console.ReadLine()); known.Run(); }
        """;

    private static readonly int[] WithFlow = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 14, 15, 21, 22, 26, 28, 30];

    [Fact]
    public void Run_CollectedValues_HasTheListedFlows() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_CollectedValues_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Scan(FlowProgram.Pass.Source));

    [Theory]
    [InlineData("made.Append(args[0]); made.Append(Console.ReadLine());")]
    [InlineData("made.Append(args[0]).Append(Console.ReadLine());")]
    public void DataFlows_TwoSourcesInOneBuilder_GiveASliceEach(string statements)
    {
        using var tree = new TempTree("collected-values");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), $"""
            using System;
            var made = new System.Text.StringBuilder();
            {statements}
            System.Diagnostics.Process.Start(made.ToString());
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Equal(["ReadLine", "args"],
            result.Slices.Select(slice => nodes[slice.SourceId].Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DataFlows_HelperThatKeepsAValueAndRunsIt_GivesOneSlice()
    {
        using var tree = new TempTree("kept-and-run");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), """
            using System;
            using System.Collections.Generic;
            var parts = new List<string>();
            KeepAndRun(parts, Console.ReadLine());
            static void KeepAndRun(List<string> parts, string text)
            {
                parts.Add(text);
                System.Diagnostics.Process.Start(parts[0]);
            }
            """);

        Assert.Equal("command", Assert.Single(DataFlowAnalyzer.Analyze(tree.Root).Slices).SinkCategory);
    }
}
