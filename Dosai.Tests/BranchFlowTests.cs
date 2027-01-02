using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// A method that reads the input itself, and what its variables can hold where its paths meet.
public sealed class BranchFlowTests
{
    private const string Members = """
        // Assigned in one branch only, or in all of them.
        static void Case1() { var t = Console.ReadLine(); if (string.IsNullOrEmpty(t)) t = "ls"; Process.Start(t); }
        static void Case2() { var t = Console.ReadLine(); if (Flag()) t = "ls"; else t = "ps"; Process.Start(t); }
        static void Case3() { var t = ""; if (Flag()) t = Console.ReadLine(); else t = "ps"; Process.Start(t); }
        static void Case4() { var t = Console.ReadLine(); t = "ls"; if (Flag()) Flag(); Process.Start(t); }
        static void Case5() { var t = ""; if (Flag()) { t = Console.ReadLine(); } else { Process.Start(t); } }
        static void Case6() { var t = ""; if (Flag()) { t = Console.ReadLine(); return; } Process.Start(t); }
        static void Case7() { var t = Console.ReadLine(); if (Flag()) { t = "ls"; return; } Process.Start(t); }
        static void Case8() { var t = Console.ReadLine(); if (Flag()) t += "x"; Process.Start(t); }

        static void Case9()
        {
            var t = Console.ReadLine();
            switch (t.Length) { case 0: t = "ls"; break; case 1: t = "ps"; break; }
            Process.Start(t);
        }
        static void Case10()
        {
            var t = Console.ReadLine();
            switch (t.Length) { case 0: t = "ls"; break; default: t = "ps"; break; }
            Process.Start(t);
        }
        static void Case11()
        {
            var t = "";
            switch (Flag() ? 1 : 2) { case 1: t = Console.ReadLine(); goto case 2; case 2: Process.Start(t); break; }
        }
        static void Case12()
        {
            var t = "";
            switch (Flag() ? 1 : 2) { case 1: t = Console.ReadLine(); break; case 2: Process.Start(t); break; }
        }

        // The end of a loop is the start of its next round.
        static void Case13()
        {
            string a = "", b = "";
            while (Flag()) { Process.Start(a); a = b; b = Console.ReadLine(); }
        }
        static void Case14() { var a = ""; do { Process.Start(a); a = Console.ReadLine(); } while (Flag()); }
        static void Case15() { var a = ""; for (var i = 0; i < 3; i++, a = Console.ReadLine()) Process.Start(a); }
        static void Case16()
        {
            var a = ""; foreach (var i in new[] { 1, 2 }) { Process.Start(a); a = Console.ReadLine(); }
        }
        static void Case17() { while (Flag()) { var a = ""; Process.Start(a); a = Console.ReadLine(); } }
        static void Case18() { var a = Console.ReadLine(); while (Flag()) a = "ls"; Process.Start(a); }
        static void Case19() { var a = Console.ReadLine(); do a = "ls"; while (Flag()); Process.Start(a); }
        static void Case20()
        {
            var a = "";
            while (true) { a = Console.ReadLine(); if (Flag()) break; a = ""; }
            Process.Start(a);
        }
        static void Case21()
        {
            var a = "";
            while (true) { a = ""; if (Flag()) break; a = Console.ReadLine(); }
            Process.Start(a);
        }
        static void Case22()
        {
            var a = "";
            while (Flag()) { Process.Start(a); a = Console.ReadLine(); if (Flag()) continue; a = ""; }
        }
        static void Case23()
        {
            var a = "";
            again:
            Process.Start(a);
            a = Console.ReadLine();
            if (Flag()) goto again;
        }

        // A handler can start from any point of its try block, and the finally block runs on every way out.
        static void Case24()
        {
            var a = "";
            try { a = Console.ReadLine(); if (Flag()) throw new Exception(); a = ""; }
            catch (Exception) { Process.Start(a); }
        }
        static void Case25() { var a = Console.ReadLine(); try { Flag(); } finally { a = ""; } Process.Start(a); }
        static void Case26()
        {
            var a = ""; try { a = Console.ReadLine(); a = ""; } finally { Flag(); } Process.Start(a);
        }
        static void Case27()
        {
            var a = "";
            while (true) { try { if (Flag()) break; } finally { a = Console.ReadLine(); } a = ""; }
            Process.Start(a);
        }
        static void Case28()
        {
            var a = Console.ReadLine();
            try { Flag(); } catch (Exception) { a = ""; }
            Process.Start(a);
        }

        // The right side of an operator that may stop at the left one.
        static bool Clean(out string text) { text = "ls"; return true; }
        static void Case29() { var a = Console.ReadLine(); var ok = Flag() && Clean(out a); Process.Start(a); }
        static void Case30() { var a = Console.ReadLine(); if (Flag() && Clean(out a)) Process.Start(a); }
        static void Case31() { var a = Console.ReadLine(); if (Flag() || Clean(out a)) Process.Start(a); }
        static void Case32() { var a = Console.ReadLine(); if (Flag() || Clean(out a)) return; Process.Start(a); }

        // A function that is written in place may run or not.
        static void Case33()
        {
            var a = Console.ReadLine();
            Action clear = () => { a = ""; };
            if (Flag()) clear();
            Process.Start(a);
        }

        // Code behind an exit is not on the way to a label.
        static void Case34()
        {
            var a = ""; if (Flag()) goto done; a = Console.ReadLine(); return; done: Process.Start(a);
        }
        static void Case35()
        {
            var a = Console.ReadLine(); if (Flag()) goto done; a = ""; return; done: Process.Start(a);
        }

        // A `when` that fails goes on to the next case.
        static bool Read(out string text) { text = Console.ReadLine(); return Flag(); }
        static void Case36()
        {
            var a = "";
            switch (a) { default: Process.Start(a); break; case var x when Read(out a): break; }
        }
        static string Go(string text) { Process.Start(text); return ""; }
        static void Case37() { var a = ""; var b = a switch { var x when Read(out a) => "", _ => Go(a) }; }
        static void Case38()
        {
            var a = "";
            var b = a switch { var x when Read(out a) => "", _ => "" };
            Process.Start(a);
        }

        // Cases that cover every value leave no way past the switch.
        static void Case39()
        {
            var a = Console.ReadLine();
            switch (a) { case "x": a = "ls"; break; case var x: a = "ps"; break; }
            Process.Start(a);
        }
        static void Case40()
        {
            var a = Console.ReadLine();
            switch (Flag()) { case true: a = "ls"; break; case false: a = "ps"; break; }
            Process.Start(a);
        }
        static void Case41()
        {
            var a = Console.ReadLine();
            switch (a) { case null: a = "ls"; break; case string s: a = "ps"; break; }
            Process.Start(a);
        }
        static void Case42()
        {
            var a = Console.ReadLine();
            switch (a) { case null: a = "ls"; break; case string s when Flag(): a = "ps"; break; }
            Process.Start(a);
        }

        // What a finally block computes on the normal way out comes from the end of the try block.
        static void Case43()
        {
            string a = "", c = "";
            try { a = Console.ReadLine(); a = ""; } finally { c = "x" + a; }
            Process.Start(c);
        }
        static void Case44()
        {
            string a = "", c = "";
            while (true) { try { a = Console.ReadLine(); if (Flag()) break; a = ""; } finally { c = a; } }
            Process.Start(c);
        }

        // A loop variable is another object in each round.
        sealed class Item { public string Name = ""; }
        static void Case45()
        {
            foreach (var item in new[] { new Item(), new Item() })
            {
                Process.Start(item.Name); item.Name = Console.ReadLine();
            }
        }
        static void Case46()
        {
            var item = new Item();
            foreach (var i in new[] { 1, 2, 3 }) { Process.Start(item.Name); item.Name = Console.ReadLine(); }
        }

        // A jump to a label in the same try block does not run the finally block on its way.
        static void Case47()
        {
            var a = "";
            try
            {
                switch (Flag())
                {
                    case true: a = Console.ReadLine(); goto case false;
                    case false: Process.Start(a); break;
                }
            }
            finally { a = ""; }
        }
        static void Case48()
        {
            var a = "";
            try { switch (Flag()) { case true: goto case false; case false: Process.Start(a); break; } }
            finally { a = Console.ReadLine(); }
        }
        static void Case49()
        {
            var a = "";
            try
            {
                try { a = Console.ReadLine(); if (Flag()) goto run; a = ""; } finally { Flag(); }
                return;
                run: Process.Start(a);
            }
            finally { a = ""; }
        }
        static void Case50()
        {
            var a = "";
            try { if (Flag()) goto run; return; } finally { a = Console.ReadLine(); }
            run: Process.Start(a);
        }

        // What a filter wrote before it refused is there in the next clause, and what the handler wrote is not. A
        // filter whose clause does not take the exception never ran, and wrote nothing.
        static void Case51()
        {
            var a = "";
            try { throw new Exception(); }
            catch (Exception) when (Read(out a)) { }
            catch (Exception) { Process.Start(a); }
        }
        static void Case52()
        {
            var a = "";
            try { throw new Exception(); }
            catch (Exception) when (Read(out a)) { return; }
            catch (Exception) { Flag(); }
            Process.Start(a);
        }
        static void Case53()
        {
            var a = "";
            try { throw new Exception(); }
            catch (Exception) when (Flag()) { a = Console.ReadLine(); }
            catch (Exception) { Process.Start(a); }
        }
        static void Case54()
        {
            var a = Console.ReadLine();
            try { throw new Exception(); }
            catch (FormatException) when ((a = "ls") == "") { }
            catch (Exception) { Process.Start(a); }
        }

        // `true` and `false` are all the values of a bool, and not of an object.
        static void Case55()
        {
            var a = Console.ReadLine();
            object value = Flag() ? "x" : true;
            switch (value) { case null: a = "ls"; break; case true: a = "ls"; break; case false: a = "ls"; break; }
            Process.Start(a);
        }
        static void Case56()
        {
            var a = Console.ReadLine();
            bool? value = Flag() ? true : null;
            switch (value) { case null: a = "ls"; break; case true: a = "ls"; break; case false: a = "ls"; break; }
            Process.Start(a);
        }

        // Each jump to a label brings what its own way holds, whatever the jumps before it brought.
        static void Case57()
        {
            var a = ""; if (Flag()) goto done; a = Console.ReadLine(); if (Flag()) { a = ""; goto done; }
            if (Flag()) goto done; return; done: Process.Start(a);
        }
        static void Case58()
        {
            var a = ""; if (Flag()) goto done; a = Console.ReadLine(); if (Flag()) goto done; return;
            done: Process.Start(a);
        }
        static void Case59()
        {
            var a = ""; if (Flag()) goto done; a = Console.ReadLine(); a = ""; if (Flag()) goto done; return;
            done: Process.Start(a);
        }
        """;

    private static readonly int[] WithFlow =
    [
        1, 3, 7, 8, 9, 11, 13, 14, 15, 16, 18, 20, 22, 23, 24, 27, 28, 29, 31, 33, 35, 36, 37, 38, 42, 44, 46,
        47, 49, 50, 51, 52, 54, 55, 57, 58
    ];

    // The parameter is a source by its name, so an assignment must not make it one again.
    [Theory]
    [InlineData("if (!Regex.IsMatch(input, \"^[a-z]+$\")) return; input = input.Trim(); Process.Start(input);", false)]
    [InlineData("if (Regex.IsMatch(input, \"^[a-z]+$\")) { input += \"x\"; Process.Start(input); }", false)]
    [InlineData("if (!Regex.IsMatch(input, \"^[a-z]+$\")) return; " +
                "while (Flag()) input = \"a\" + input; Process.Start(input);", false)]
    [InlineData("if (!Regex.IsMatch(input, \"^[a-z]+$\")) return; " +
                "input = Console.ReadLine(); Process.Start(input);", true)]
    [InlineData("if (!Regex.IsMatch(input, \"^[a-z]+$\")) goto bad; Flag(); return; bad: Process.Start(input);", true)]
    [InlineData("{ if (!Regex.IsMatch(input, \"^[a-z]+$\")) return; } Process.Start(input);", false)]
    [InlineData("if (Flag()) { if (!Regex.IsMatch(input, \"^[a-z]+$\")) return; } " +
                "Process.Start(input);", true)]
    public void DataFlows_ValidatedParameter_StaysValidatedUntilItIsTainted(string body, bool hasFlow)
    {
        using var tree = new TempTree("validated-parameter");
        File.WriteAllText(Path.Combine(tree.Root, "Cases.cs"), $$"""
            using System;
            using System.Diagnostics;
            using System.Text.RegularExpressions;
            static class Cases
            {
                static bool Flag() => Environment.TickCount % 2 == 0;
                static void Run(string input) { {{body}} }
            }
            """);

        Assert.Equal(hasFlow, DataFlowAnalyzer.Analyze(tree.Root).Slices.Any(slice => slice.SinkCategory == "command"));
    }

    [Fact]
    public void DataFlows_ThreeJumpsToOnePlace_ReportsTheSourceOfEach()
    {
        using var tree = new TempTree("three-jumps");
        File.WriteAllText(Path.Combine(tree.Root, "Cases.cs"), """
            using System;
            using System.Diagnostics;
            static class Cases
            {
                static void Run()
                {
                    var text = Console.ReadLine();
                    switch (Environment.TickCount % 3)
                    {
                        case 0: break;
                        case 1: text = "ls"; break;
                        default: text = Console.In.ReadToEnd(); break;
                    }
                    Process.Start(text);
                }
            }
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Equal(["In", "ReadLine"],
            result.Slices.Select(slice => nodes[slice.SourceId].Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("foreach (var word in words) text = WebUtility.HtmlDecode(text);")]
    [InlineData("while (text.Length > 3) text = WebUtility.HtmlDecode(text);")]
    [InlineData("while (true) { if (text.Length < 3) break; text = WebUtility.HtmlDecode(text); }")]
    [InlineData("Array.ForEach(words, word => text = WebUtility.HtmlDecode(text));")]
    public void DataFlows_ValueChangedInALoop_KeepsTheStepsOfTheLoop(string loop)
    {
        using var tree = new TempTree("steps-of-a-loop");
        File.WriteAllText(Path.Combine(tree.Root, "Cases.cs"), $$"""
            using System;
            using System.Diagnostics;
            using System.Net;
            static class Cases
            {
                static void Run(string[] words)
                {
                    var text = Console.ReadLine();
                    {{loop}}
                    Process.Start(text);
                }
            }
            """);

        var result = DataFlowAnalyzer.Analyze(tree.Root);

        var names = result.Nodes.ToDictionary(node => node.Id, node => node.Name, StringComparer.Ordinal);
        Assert.Contains("HtmlDecode", Assert.Single(result.Slices).NodeIds.Select(id => names[id]));
    }

    private static string[] Names(IEnumerable<int> cases) =>
        [.. cases.Select(number => $"Case{number}").Order(StringComparer.Ordinal)];

    [Fact]
    public void Run_Branches_HasTheListedFlows() => Assert.Equal(Names(WithFlow), new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_BranchesInSource_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(Names(WithFlow), new FlowProgram(Members).Scan(FlowProgram.Pass.Source));
}
