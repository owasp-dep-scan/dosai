using System.Globalization;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// What a method knows of an object while its variables come and go: a loop variable of the next loop over the same
// rows, or the same variable once more.
public sealed class ReusedObjectFlowTests
{
    private const string Members = """
        class Row : IDisposable
        {
            public string Name = "ls", Title = "ls";
            public List<string> Cells = new();
            public void Ask() { Title = Console.ReadLine(); }
            public void Go() { Process.Start(Name); }
            public void Dispose() { }
        }

        // A later variable of the name goes on with what an earlier one gave the rows.
        static void Case1()
        {
            var rows = new List<Row>();
            while (rows.Count < 2) { var row = new Row(); row.Name = Console.ReadLine(); rows.Add(row); }
            foreach (var row in rows) Process.Start(row.Name);
        }
        static void Case2()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Cells.Add(Console.ReadLine());
            foreach (var row in rows) { if (Flag()) Process.Start(row.Cells[0]); }
        }
        static void Case3()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Name = Console.ReadLine();
            foreach (object item in rows) { if (item is Row row) Process.Start(row.Name); }
        }
        static void Case4()
        {
            var rows = new Dictionary<string, Row> { ["a"] = new Row() };
            foreach (var row in rows.Values) row.Name = Console.ReadLine();
            { if (rows.TryGetValue("a", out var row)) Process.Start(row.Name); }
        }
        static void Case5()
        {
            var rows = new Queue<Row>();
            rows.Enqueue(new Row());
            foreach (var row in rows) row.Cells.Add(Console.ReadLine());
            while (rows.Count > 0) { var row = rows.Dequeue(); Process.Start(row.Cells[0]); }
        }
        static void Case6()
        {
            var rows = new List<Row> { new Row() };
            for (var i = 0; i < 1; i++) { var row = rows[i]; row.Cells.Add(Console.ReadLine()); }
            for (var i = 0; i < 1; i++) { var row = rows[i]; Process.Start(row.Cells[0]); }
        }
        static void Case7()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Name = Console.ReadLine();
            foreach (var name in rows.ConvertAll(row => row.Name)) Process.Start(name);
        }
        static void Case8()
        {
            var rows = new List<Row> { new Row() };
            rows.ForEach(row => row.Name = Console.ReadLine());
            foreach (var row in rows) Process.Start(row.Name);
        }
        static void Case9()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Name = Console.ReadLine();
            rows.ForEach(row => row.Go());
        }

        // A loop that gives every row a clean value ends that, and one that may stop before the last row does not.
        static void Case10()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Name = Console.ReadLine();
            foreach (var row in rows) row.Name = "ls";
            foreach (var row in rows) Process.Start(row.Name);
        }
        static void Case11()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Cells.Add(Console.ReadLine());
            foreach (var row in rows) row.Cells = new() { "ls" };
            foreach (var row in rows) Process.Start(row.Cells[0]);
        }
        static void Case12()
        {
            var rows = new List<Row> { new Row(), new Row() };
            foreach (var row in rows) row.Name = Console.ReadLine();
            foreach (var row in rows) { if (Flag()) break; row.Name = "ls"; }
            foreach (var row in rows) Process.Start(row.Name);
        }

        // The row of the next round, a new object and the row that a lambda is given are other rows.
        static void Case13()
        {
            for (var i = 0; i < 2; i++) { var row = new Row(); row.Name = Console.ReadLine(); }
            for (var i = 0; i < 2; i++) { var row = new Row(); Process.Start(row.Name); }
        }
        static void Case14()
        {
            var rows = new List<Row> { new Row(), new Row() };
            for (var i = 0; i < 2; i++) { var row = rows[i]; Process.Start(row.Name); row.Name = Console.ReadLine(); }
        }
        static void Case15()
        {
            var rows = new List<Row> { new Row(), new Row() };
            foreach (var row in rows) { Process.Start(string.Concat(row.Cells)); row.Cells.Add(Console.ReadLine()); }
        }
        static void Case16()
        {
            var row = new Row(); row.Name = Console.ReadLine();
            new List<Row> { new Row() }.ForEach(row => row.Name = "ls");
            Process.Start(row.Name);
        }

        // A variable that ended leaves no clean value for the next one of its name.
        static void Case17()
        {
            var rows = new List<Row> { new Row() };
            foreach (var item in rows) item.Ask();
            lock (rows) { var row = new Row(); row.Title = "ps"; }
            rows.ForEach(row => Process.Start(row.Title));
        }
        static void Case18()
        {
            var rows = new List<Row> { new Row() };
            foreach (var item in rows) item.Ask();
            using (var row = new Row()) row.Title = "ps";
            rows.ForEach(row => Process.Start(row.Title));
        }
        static void Case19()
        {
            var rows = new List<Row> { new Row() };
            foreach (var item in rows) item.Ask();
            switch (rows.Count) { default: var row = new Row(); row.Title = "ps"; break; }
            rows.ForEach(row => Process.Start(row.Title));
        }

        record Held
        {
            public List<string> Parts = new(), Kept = new();
            public string Note = "", Label = "";
            public Held Next;
            public Held Noted(string note) { Note = note; return this; }
            public string Tool = "ls";
            public Held Asked() { Tool = Console.ReadLine(); return this; }
            public void Go() { Process.Start(Parts[0]); }
            public string First() { return Parts[0]; }
            public void Give(out string part) { part = Parts[0]; }
        }
        static Held Sorted(Held held) { held.Parts.Sort(); return held; }
        static Held WithNext() { var held = new Held(); held.Next = new Held(); return held; }
        static Held Holding(List<string> parts) => new Held { Parts = parts };
        static void Change(ref Held held, Held other) { held = other; }

        // The variable goes on with its object when a copy, a call or another variable gives it back.
        static void Case20()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = held with { Note = "a" };
            Process.Start(held.Parts[0]);
        }
        // Nothing fills Label: a copy that sets a member which a method fills from input counts as an input itself.
        static void Case21()
        {
            var held = WithNext(); held.Note = Console.ReadLine(); held = held with { Label = "a" };
            Process.Start(held.Note);
        }
        static void Case22()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = held.Noted("a");
            Process.Start(held.Parts[0]);
        }
        static void Case23()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = Sorted(held);
            Process.Start(held.Parts[0]);
        }
        static void Case24()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = Flag() ? held ?? new Held() : new Held();
            Process.Start(held.Parts[0]);
        }
        static void Case25()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); var first = held; held = new Held();
            held = first;
            Process.Start(held.Parts[0]);
        }
        static void Case26()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); var first = held; held = new Held();
            (held, _) = (first, 1);
            Process.Start(held.Parts[0]);
        }
        static void Case27()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); var first = held; held = new Held();
            Change(ref held, first);
            Process.Start(held.Parts[0]);
        }
        static void Case28()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); var first = held; held = new Held();
            for (var i = 0; i < 2; i++) { Process.Start(string.Concat(held.Parts)); held = first; }
        }
        static void Case29()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); var first = held;
            held = new Held(); if (Flag()) held = first;
            Process.Start(string.Concat(held.Parts));
        }
        static void Case30()
        {
            var held = new Held();
            while (Flag())
            {
                Process.Start(string.Concat(held.Parts)); held.Parts.Add(Console.ReadLine());
                if (Flag()) held = new Held();
            }
        }
        static void Case31()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); var first = held; held = new Held();
            try { held = first; held.Next.Go(); } catch (Exception) { Process.Start(string.Concat(held.Parts)); }
        }

        // What went into a list outlives a new object for the variable: the method may come by the old one again.
        static void Case32()
        {
            var rows = new List<Row>(); var row = new Row();
            for (var i = 0; i < 2; i++) { row.Cells.Add(Console.ReadLine()); rows.Add(row); row = new Row(); }
            rows.ForEach(row => Process.Start(row.Cells[0]));
        }
        static void Case33()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Cells.Add(Console.ReadLine());
            while (true) { var row = new Row(); if (rows.Count > 0) break; }
            { if (rows[0] is { } row) Process.Start(row.Cells[0]); }
        }

        // Another object's member is not the variable's, and neither is a list that a new one replaced.
        static void Case34()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = held with { Parts = new() { "ls" } };
            Process.Start(held.Parts[0]);
        }
        static void Case35()
        {
            var held = WithNext(); held.Note = Console.ReadLine(); held = held.Next;
            Process.Start(held.Note);
        }
        static void Case36()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held.Parts = new() { "ls" }; held = Sorted(held);
            Process.Start(held.Parts[0]);
        }
        static void Case37()
        {
            var parts = new List<string>(); parts.Add(Console.ReadLine()); parts = new List<string> { "ls" };
            Process.Start(parts[0]);
        }

        // A list goes along to the member or the object that takes it.
        static void Case38()
        {
            var held = new Held(); held.Parts.Add(Console.ReadLine()); held = new Held { Parts = held.Parts };
            Process.Start(held.Parts[0]);
        }
        static void Case39()
        {
            var held = new Held(); held.Parts.Add(Console.ReadLine()); held = Holding(held.Parts); var next = held;
            Process.Start(next.Parts[0]);
        }
        static void Case40()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine());
            held = held with { Parts = new(), Kept = held.Parts };
            Process.Start(held.Kept[0]);
        }
        static void Case41()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = new Held { Kept = held.Parts };
            Process.Start(held.Kept[0]);
        }

        // The methods of the object find the list as well.
        static void Case42()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = Sorted(held);
            held.Go();
        }
        static void Case43()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = Sorted(held);
            Process.Start(held.First());
        }
        static void Case44()
        {
            var held = WithNext(); held.Parts.Add(Console.ReadLine()); held = Sorted(held);
            held.Give(out var part);
            Process.Start(part);
        }

        // A member that refers to the object is such a variable too, and each object has its own.
        class Page { public Held Held = WithNext(); }
        static void Case45()
        {
            var page = new Page(); page.Held.Parts.Add(Console.ReadLine()); page.Held = Sorted(page.Held);
            Process.Start(page.Held.Parts[0]);
        }
        static void Case46()
        {
            var page = new Page(); var other = new Page();
            page.Held.Parts.Add(Console.ReadLine()); other.Held = new Held();
            Process.Start(page.Held.Parts[0]);
        }

        // A clean value lasts only until a method fills the member.
        static void Case47()
        {
            var rows = new List<Row> { new Row() };
            foreach (var row in rows) row.Title = "ps";
            foreach (var row in rows) row.Ask();
            foreach (var row in rows) Process.Start(row.Title);
        }
        static void Case48() { var held = new Held(); held.Tool = "ps"; held = held.Asked(); Process.Start(held.Tool); }
        static void Case49()
        {
            var rows = new List<Row> { new Row() };
            foreach (var item in rows) item.Ask();
            var row = new Row(); row.Title = "ps";
            Action start = () => { foreach (var row in rows) Process.Start(row.Title); };
            start();
        }

        // An object made from the old one, or awaited from a call that took it, holds what the old one held.
        class Sheet
        {
            public List<string> Texts = new();
            public Sheet() { }
            public Sheet(Sheet other) { Texts.AddRange(other.Texts); }
        }
        static System.Threading.Tasks.Task<Sheet> Later(Sheet sheet) => System.Threading.Tasks.Task.FromResult(sheet);
        static void Case50()
        {
            var sheet = new Sheet(); sheet.Texts.Add(Console.ReadLine()); sheet = new Sheet(sheet);
            Process.Start(sheet.Texts[0]);
        }
        static void Case51()
        {
            var sheet = new Sheet(); sheet.Texts.Add(Console.ReadLine()); var old = sheet; sheet = new Sheet(old);
            Process.Start(sheet.Texts[0]);
        }
        static async void Case52()
        {
            var sheet = new Sheet(); sheet.Texts.Add(Console.ReadLine()); sheet = await Later(sheet);
            Process.Start(sheet.Texts[0]);
        }

        // A round that jumps out of the loop after cleaning its row leaves the other rows as they were.
        static void Case53()
        {
            var rows = new List<Row> { new Row(), new Row() };
            foreach (var row in rows) row.Name = Console.ReadLine();
            foreach (var row in rows) { row.Name = "ls"; goto done; }
            done: foreach (var row in rows) Process.Start(row.Name);
        }
        """;

    private static readonly int[] WithFlow =
    [
        1, 2, 3, 4, 5, 6, 7, 8, 9, 12, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27,
        28, 29, 30, 31, 32, 33, 38, 39, 40, 41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53
    ];

    [Fact]
    public void Run_ReusedObjects_HasTheListedFlows() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_ReusedObjects_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Scan(FlowProgram.Pass.Source));

    // The rows of Go take what was typed in two ways, so that the name of a source says which line arrived.
    private static string[] SourcesOf(string members)
    {
        using var tree = new TempTree("reused-object-sources");
        File.WriteAllText(Path.Combine(tree.Root, "Rows.cs"), $$"""
            using System;
            using System.Collections.Generic;
            using System.Diagnostics;
            class Row { public List<string> Cells = new(); }
            static class Program
            {
                {{members}}
            }
            """);
        var result = DataFlowAnalyzer.Analyze(tree.Root);
        var names = result.Nodes.ToDictionary(node => node.Id, node => node.Name, StringComparer.Ordinal);
        return [.. result.Slices.Select(slice => names[slice.SourceId]).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public void DataFlows_ListsOfTwoObjectsUnderOneName_ReportsWhatWentIntoEach() =>
        Assert.Equal(["In", "ReadLine"], SourcesOf("""
            static void Go(List<Row> rows)
            {
                foreach (var row in rows) row.Cells.Add(Console.ReadLine());
                lock (rows) { var row = new Row(); row.Cells.Add(Console.In.ReadToEnd()); rows.Add(row); }
                var any = rows[Environment.TickCount % rows.Count];
                { var row = any; Process.Start(row.Cells[0]); }
            }
            """));

    [Fact]
    public void DataFlows_ListThatTookThePlaceOfAnother_ReportsWhatIsInTheNewOne() =>
        Assert.Equal(["In"], SourcesOf("""
            static Row Same(Row row) => row;
            static void Go(Row row)
            {
                row.Cells.Add(Console.ReadLine());
                row.Cells = new List<string> { Console.In.ReadToEnd() };
                row = Same(row);
                Process.Start(row.Cells[0]);
            }
            """));

    [Fact]
    public void DataFlows_ListFilledBeforeAndAfterACallGaveTheObjectBack_ReportsBoth() =>
        Assert.Equal(["In", "ReadLine"], SourcesOf("""
            static Row Same(Row row) => row;
            static void Go(Row row)
            {
                row.Cells.Add(Console.In.ReadToEnd());
                row = Same(row);
                row.Cells.Add(Console.ReadLine());
                Process.Start(row.Cells[Environment.TickCount % 2]);
            }
            """));

    // Both lines of the second row are reported as well, since a list goes by the name of its variable.
    [Fact]
    public void DataFlows_ListFilledAfterAnInitializerSetIt_StillReportsWhatTheRowBeforeHeld() =>
        Assert.Contains("In", SourcesOf("""
            static void Go(Row first)
            {
                var row = first;
                row.Cells.Add(Console.In.ReadToEnd());
                row = new Row { Cells = new List<string> { Console.ReadLine() } };
                row.Cells.Add(Console.ReadLine());
                row = first;
                Process.Start(row.Cells[0]);
            }
            """));

    // docs/dataflow-patterns.md: a sanitizer in a condition takes the taint from what it checks in the guarded branch.
    [Theory]
    [InlineData("if (AllowListed(row.Cells)) ", 0)]
    [InlineData("", 1)]
    public void DataFlows_ListThatAValidatorAccepted_HasNoFlowBehindTheCheck(string check, int flows)
    {
        using var tree = new TempTree("validated-list");
        using var patterns = new TempTree("validated-list-patterns");
        var patternsPath = Path.Combine(patterns.Root, "patterns.json");
        File.WriteAllText(patternsPath, """
            {
              "sanitizers": [
                { "kind": "Method", "match": "Contains", "pattern": "AllowListed", "category": "validation" }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(tree.Root, "Rows.cs"), $$"""
            using System;
            using System.Collections.Generic;
            using System.Diagnostics;
            class Row { public List<string> Cells = new(); }
            static class Program
            {
                static bool AllowListed(List<string> cells) => cells.TrueForAll(cell => cell == "ls");
                static void Go()
                {
                    var row = new Row();
                    row.Cells.Add(Console.ReadLine());
                    {{check}}Process.Start(row.Cells[0]);
                }
            }
            """);

        Assert.Equal(flows, DataFlowAnalyzer.Analyze(tree.Root, patternsPath).Slices.Count);
    }

    // Ways to give a variable named row its value other than `var row = ...;` and `row = ...;`, and places where the
    // expression that does so also reads it.
    private static readonly string[] LaterRows =
    [
        "foreach (var row in rows) Process.Start(row.Name);",
        "foreach (var (row, _) in new[] { (rows[0], 1) }) Process.Start(row.Name);",
        "if (Find(rows, out var row)) Process.Start(row.Name);",
        "Row row; Find(rows, out row); Process.Start(row.Name);",
        "var finder = new Finder(rows, out var row); Process.Start(row.Name);",
        "Finding find = Find; find(rows, out var row); Process.Start(row.Name);",
        "var (row, _) = (rows[0], 1); Process.Start(row.Name);",
        "(var row, _) = (rows[0], 1); Process.Start(row.Name);",
        "var (row, _) = new Pair(rows[0], 1); Process.Start(row.Name);",
        "Row row; (row, _) = (rows[0], 1); Process.Start(row.Name);",
        "if (rows[0] is Row row) Process.Start(row.Name);",
        "if (rows[0] is var row) Process.Start(row.Name);",
        "if (rows[0] is { } row) Process.Start(row.Name);",
        "if (rows[0] is not { } row) return; Process.Start(row.Name);",
        "if (rows is [var row, ..]) Process.Start(row.Name);",
        "if ((rows[0], 1) is (var row, 1)) Process.Start(row.Name);",
        "switch (rows[0]) { case Row row: Process.Start(row.Name); break; }",
        "Process.Start(rows[0] switch { { } row => row.Name });",
        "Process.Start(rows[0] is { } row ? row.Name : null);",
        "Process.Start(Find(rows, out var row) ? row.Name : null);",
        "var name = rows[0] is { } row ? row.Name : null; Process.Start(name);",
        "rows.ForEach(row => Process.Start(row.Name));",
        "rows.ForEach(delegate (Row row) { Process.Start(row.Name); });"
    ];

    private static readonly FlowProgram LaterRowProgram = new($$"""
        class Row { public string Name = "ls"; }
        record Pair(Row First, int Second);
        class Finder { public Finder(List<Row> rows, out Row found) { found = rows[0]; } }
        delegate bool Finding(List<Row> rows, out Row found);
        static bool Find(List<Row> rows, out Row found) { found = rows[0]; return true; }
        {{string.Join("\n", LaterRows.Select((statements, index) => $$"""
            static void Case{{index}}()
            {
                var rows = new List<Row> { new Row() };
                foreach (var row in rows) row.Name = Console.ReadLine();
                { {{statements}} }
            }
            """))}}
        """);

    private static IEnumerable<string> StatementsOf(string[] cases) =>
        cases.Select(name => int.Parse(name["Case".Length..], CultureInfo.InvariantCulture)).Order()
            .Select(index => LaterRows[index]);

    [Fact]
    public void Run_LaterVariablesOfTheRows_StartWhatTheLoopBeforeLeft() =>
        Assert.Equal(LaterRows, StatementsOf(LaterRowProgram.Run()));

    [Fact]
    public void DataFlows_LaterVariablesOfTheRows_ReportsWhatTheLoopBeforeLeft() =>
        Assert.Equal(LaterRows, StatementsOf(LaterRowProgram.Scan(FlowProgram.Pass.Source)));
}
