using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// A source that a call brings into a member: a helper, a constructor or an out or ref argument stores it there, in
// another object or in the method's own.
public sealed class OutsideMemberFlowTests
{
    // A member that takes a source on another object counts only where some type assigns one to its own member of
    // that name, as Login does here.
    private const string Members = """
        class Login
        {
            public string User = "", Owner = "", Subject = "", Host = "", Topic = "";
            public string Rank = "", Mode = "", Zone = "", Guest = "", Alias = "";
            public List<string> Lines = new();
            public string[] Parts = new string[1];
            public void Ask()
            {
                User = Console.ReadLine();
                Owner = Console.ReadLine();
                Subject = Console.ReadLine();
                Host = Console.ReadLine();
                Topic = Console.ReadLine();
                Rank = Console.ReadLine();
                Mode = Console.ReadLine();
                Zone = Console.ReadLine();
                Guest = Console.ReadLine();
                Alias = Console.ReadLine();
                Lines.Add(Console.ReadLine());
                Parts[0] = Console.ReadLine();
            }
        }
        class Session
        {
            public string User = "ls", Host = "ls", Rank = "ls", Mode = "ls", Zone = "ls", Alias = "ls";
            public List<string> Lines = new(), Topic = new();
            public string[] Parts = new string[1];
        }

        static void Rename(Session session, string text, int left)
        {
            if (left > 0) Rename(session, text.Trim(), left - 1);
            else Call(session, text);
        }
        static void Call(Session session, string text) { Put(session, text); }
        static void Put(Session session, string text) { session.User = text; }
        static void Case1()
        {
            var session = new Session();
            Rename(session, Console.ReadLine(), 2);
            Process.Start(session.User);
        }

        class Badge { public string Owner; public Badge(string owner) { Owner = owner; } }
        static event Action<Badge> Issued;
        static void Issue() { Issued(new Badge(Console.ReadLine())); }
        static void Case2() { Issued += badge => Process.Start(badge.Owner); Issue(); }

        record Ticket(string Subject);
        static event Action<Ticket> Sent;
        static void Send() { Sent(new Ticket(Console.ReadLine())); }
        static void Case3() { Sent += ticket => Process.Start(ticket.Subject); Send(); }

        static void Read(out string text) { text = Console.ReadLine(); }
        static void Renew(ref string text) { text = Console.ReadLine(); }
        static void Connect(Session session) { Read(out session.Host); }
        static void Case4() { var session = new Session(); Connect(session); Process.Start(session.Host); }

        static void Collect(Session session) { session.Lines.Add(Console.ReadLine()); }
        static void Case5() { var session = new Session(); Collect(session); Process.Start(session.Lines[0]); }

        static void Divide(Session session) { session.Parts[0] = Console.ReadLine(); }
        static void Case6() { var session = new Session(); Divide(session); Process.Start(session.Parts[0]); }

        static void Gather(Session session) { var login = new Login(); login.Ask(); session.Topic.Add(login.Topic); }
        static void Case7() { var session = new Session(); Gather(session); Process.Start(session.Topic[0]); }

        static void Promote(Session session, string text) { session.Rank = text; }
        static void Case8() { var session = new Session(); Promote(session, "ls"); Process.Start(session.Rank); }

        static void Choose(Session session, string text) { session.Mode = text == "x" ? "ls" : "cat"; }
        static void Case9()
        {
            var session = new Session();
            Choose(session, Console.ReadLine());
            Process.Start(session.Mode);
        }

        static string FieldTyped = "", FieldFound = "", FieldMatched = "";
        static Dictionary<string, string> Known = new() { ["list"] = "ls" };
        static void Match(string key, out string text) { text = key == "list" ? "ls" : "cat"; }
        static void FillFields()
        {
            Read(out FieldTyped);
            Known.TryGetValue(Console.ReadLine(), out FieldFound);
            Match(Console.ReadLine(), out FieldMatched);
        }
        static void Case10() { FillFields(); Process.Start(FieldTyped); }
        static void Case11() { FillFields(); Process.Start(FieldFound); }
        static void Case12() { FillFields(); Process.Start(FieldMatched); }

        static void Place(Session session, string text) { session.Zone = text; }
        static void Case13()
        {
            var session = new Session();
            var login = new Login();
            login.Ask();
            Place(session, login.Zone);
            Process.Start(session.Zone);
        }

        class Visit { public string Guest; public Visit(Login login) { Guest = login.Guest; } }
        static void Case14() { var login = new Login(); login.Ask(); Process.Start(new Visit(login).Guest); }

        static void Erase(out string text) { text = "ls"; }
        class Errand
        {
            string Task = "ls", Step = "ls", Plan = "ls";
            void Ask() { Read(out Task); }
            public void Case15() { Erase(out Task); Ask(); Process.Start(Task); }
            public void Case16() { Step = "ls"; Read(out Step); Process.Start(Step); }
            public void Case17() { Plan = "ls"; Renew(ref Plan); Process.Start(Plan); }
        }
        static void Case15() => new Errand().Case15();
        static void Case16() => new Errand().Case16();
        static void Case17() => new Errand().Case17();

        static class Settings
        {
            public static string Guest = "ls";
            public static void Take(Login login) { Guest = login.Guest; }
        }
        static void Case18()
        {
            var login = new Login();
            login.Ask();
            Settings.Take(login);
            Process.Start(Settings.Guest);
        }

        class Quest { public string Goal = "ls"; public void Go() { Process.Start(Goal); } }
        static void Case19() { var quest = new Quest(); Read(out quest.Goal); quest.Go(); }
        static void Case20() { var quest = new Quest(); Renew(ref quest.Goal); quest.Go(); }

        // The text is stored behind a value that it only decides.
        static void Stamp(Session session, string text)
        {
            var kind = text == "x" ? "a" : "b";
            var typed = text;
            session.Alias = kind + typed;
        }
        static void Case21()
        {
            var session = new Session();
            Stamp(session, Console.ReadLine());
            Process.Start(session.Alias);
        }
        """;

    private static readonly int[] WithFlow = [1, 2, 3, 4, 5, 6, 7, 10, 13, 14, 15, 16, 17, 18, 19, 20, 21];

    [Fact]
    public void Run_SourcesThatComeIntoAnotherObject_HasTheListedFlows() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_SourcesThatComeIntoAnotherObject_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Scan(FlowProgram.Pass.Source));

    // Picker has a source of medium confidence. Typist has one of low confidence, since only the name of the control
    // says that it holds what a user typed. The source of the one that calls First is found last: it comes to Middle
    // through one more call. Login makes Place a member that takes a source, as in Members.
    private static string? ConfidenceOfTheFlow(string pickerCalls, string typistCalls)
    {
        using var tree = new TempTree("source-confidences");
        File.WriteAllText(Path.Combine(tree.Root, "Forms.cs"), $$"""
            using System.Diagnostics;
            class Box { public string Text = "ls"; }
            class Item { public string Value = "ls"; }
            class Combo { public Item SelectedItem = new(); }
            class Login
            {
                public string Place = "";
                Combo combo = new();
                void Ask() => Place = combo.SelectedItem.Value;
            }
            class Session { public string Place = "ls"; void Run() => Process.Start(Place); }
            class Picker
            {
                Combo combo = new();
                void Fill(Session session) => Way.{{pickerCalls}}(session, combo.SelectedItem.Value);
            }
            class Typist
            {
                Box txtPlace = new();
                void Fill(Session session) => Way.{{typistCalls}}(session, txtPlace.Text);
            }
            static class Way
            {
                public static void First(Session session, string text) => Middle(session, text);
                public static void Middle(Session session, string text) => Last(session, text);
                static void Last(Session session, string text) => session.Place = text;
            }
            """);
        return Assert.Single(DataFlowAnalyzer.Analyze(tree.Root).Slices).Confidence;
    }

    [Fact]
    public void DataFlows_LowConfidenceSourceFoundLast_LowersTheConfidenceOfTheMember() =>
        Assert.Equal("Low", ConfidenceOfTheFlow(pickerCalls: "Middle", typistCalls: "First"));

    [Fact]
    public void DataFlows_LowConfidenceSourceFoundFirst_LowersTheConfidenceOfTheMember() =>
        Assert.Equal("Low", ConfidenceOfTheFlow(pickerCalls: "First", typistCalls: "Middle"));

    private static List<string> DiagnosticsOfCopying(int members)
    {
        var names = Enumerable.Range(0, members).Select(index => $"Name{index}").ToList();
        using var tree = new TempTree("stored-members");
        File.WriteAllText(Path.Combine(tree.Root, "Copier.cs"), $$"""
            class Box { public string {{string.Join(", ", names)}}; }
            static class Copier
            {
                static void Copy(Box from, Box to)
                {
                    var all = {{string.Join(" + ", names.Select(name => $"from.{name}"))}};
                    {{string.Join("\n        ", names.Select(name => $"to.{name} = all;"))}}
                }
            }
            """);
        return DataFlowAnalyzer.Analyze(tree.Root).Diagnostics;
    }

    // A method has room for a stored value for each of its characters, and for 10,000 at least
    // (StoredArguments.SmallestRoom): 80 times 80 values fit there, and 150 times 150 do not.
    [Fact]
    public void DataFlows_SumOfEightyMembersStoredInEach_FitsTheRoomOfTheMethod() =>
        Assert.DoesNotContain(DiagnosticsOfCopying(members: 80),
            line => line.StartsWith("Source members:", StringComparison.Ordinal));

    [Fact]
    public void DataFlows_SumOfAHundredAndFiftyMembersStoredInEach_CountsTheMethod() =>
        Assert.Single(DiagnosticsOfCopying(members: 150),
            line => line.StartsWith("Source members: 1 method(s)", StringComparison.Ordinal));
}
