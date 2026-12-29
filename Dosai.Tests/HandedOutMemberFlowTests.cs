using Xunit;

namespace Dosai.Tests;

// A member that a method hands to its caller through a parameter: an out or ref one, or a builder or a list that
// the caller passed.
public sealed class HandedOutMemberFlowTests
{
    private const string Members = """
        class Store
        {
            static string shared = "";
            string text = "", note = "";
            readonly Dictionary<string, string> named = new Dictionary<string, string>();
            readonly List<string> lines = new List<string>();

            public void Set(string given) { text = given; }
            public void Note(string given) { note = given; }
            public void Put(string name, string given) { named[name] = given; }
            public void Add(string given) { lines.Add(given); }
            public static void Share(string given) { shared = given; }

            public bool TryText(out string found) { found = text; return found.Length > 0; }
            public bool TryNamed(string name, out string found) => named.TryGetValue(name, out found);
            public void Replace(ref string found) { if (text.Length > 0) found = text; }
            public void Pass(out string found) { TryText(out found); }
            public static void Shared(out string found) { found = shared; }
            public void Describe(StringBuilder made) { made.Append(text); }
            public void CopyTo(List<string> into) { into.AddRange(lines); }
            public void Run() { TryText(out var found); Process.Start(found); }
            public void PassOther(Store other, out string found) { other.TryText(out found); }

            public void Mode(out string mode) { mode = text == "fast" ? "-f" : "-s"; }
        }

        static void Case1()
        {
            var store = new Store();
            store.Set(Console.ReadLine());
            if (store.TryText(out var found)) Process.Start(found);
        }
        static void Case2()
        {
            var store = new Store();
            var text = Console.ReadLine();
            store.Set(text);
            store.TryText(out text);
            Process.Start(text);
        }
        static void Case3()
        {
            var store = new Store();
            store.Put("k", Console.ReadLine());
            if (store.TryNamed("k", out var found)) Process.Start(found);
        }
        static void Case4()
        {
            var store = new Store();
            store.Set(Console.ReadLine());
            var found = "";
            store.Replace(ref found);
            Process.Start(found);
        }
        static void Case5()
        {
            var store = new Store();
            store.Set(Console.ReadLine());
            store.Pass(out var found);
            Process.Start(found);
        }
        static void Case6() { Store.Share(Console.ReadLine()); Store.Shared(out var found); Process.Start(found); }
        static void Case7()
        {
            var store = new Store();
            store.Set(Console.ReadLine());
            var made = new StringBuilder();
            store.Describe(made);
            Process.Start(made.ToString());
        }
        static void Case8()
        {
            var store = new Store();
            store.Add(Console.ReadLine());
            var into = new List<string>();
            store.CopyTo(into);
            Process.Start(into[0]);
        }
        static void Case9() { var store = new Store(); store.Set(Console.ReadLine()); store.Run(); }

        static void Case10()
        {
            var store = new Store();
            store.Note(Console.ReadLine());
            store.TryText(out var found);
            Process.Start(found);
        }
        static void Case11()
        {
            var store = new Store();
            store.Set(Console.ReadLine());
            new Store().TryText(out var found);
            Process.Start(found);
        }
        static void Case12()
        {
            var store = new Store();
            store.Set(Console.ReadLine());
            store.Mode(out var mode);
            Process.Start(mode);
        }
        static void Case13()
        {
            var store = new Store();
            store.Set(Console.ReadLine());
            store.PassOther(new Store(), out var found);
            Process.Start(found);
        }
        """;

    private static readonly string[] WithFlow =
        ["Case1", "Case2", "Case3", "Case4", "Case5", "Case6", "Case7", "Case8", "Case9"];

    [Fact]
    public void Run_HandedOutMembers_HasTheListedFlows() =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_HandedOutMembers_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(WithFlow, new FlowProgram(Members).Scan(FlowProgram.Pass.Source));
}
