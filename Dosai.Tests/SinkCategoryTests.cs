using Xunit;

namespace Dosai.Tests;

// A flow through a helper that has more than one sink goes by the most severe sink that its own value reaches.
public sealed class SinkCategoryTests
{
    private const string Members = """
        static string Field = "";

        // One argument reaches the log, through a field, and the process. Uri.EscapeDataString cleans it for the log.
        static void LogAndRun(string text) { Field = text; Console.WriteLine(Field); Process.Start(text); }
        static void Case1() => LogAndRun(Console.ReadLine());
        static void Case2() => LogAndRun(Uri.EscapeDataString(Console.ReadLine()));

        // A parameter for each sink, in either order, and through one helper more.
        static void LogThenRun(string noted, string started) { Console.WriteLine(noted); Process.Start(started); }
        static void Case3() => LogThenRun("", Console.ReadLine());
        static void Case4() => LogThenRun(Console.ReadLine(), "ls");
        static void RunThenLog(string started, string noted) { Process.Start(started); Console.WriteLine(noted); }
        static void Case5() => RunThenLog(Console.ReadLine(), "");
        static void Case6() => RunThenLog("ls", Console.ReadLine());
        static void Outer(string started, string noted) => LogThenRun(noted, started);
        static void Case7() => Outer(Console.ReadLine(), "");
        static void Case8() => Outer("ls", Console.ReadLine());

        // What is logged reaches a process two helpers further down.
        static void First(string noted, string started) => Second(noted, started);
        static void Second(string noted, string started)
        {
            Console.WriteLine(noted);
            Process.Start(started);
            Third(noted);
        }
        static void Third(string noted) => Fourth(noted);
        static void Fourth(string noted) => Process.Start(noted);
        static void Case9() => First(Console.ReadLine(), "");
        """;

    [Fact]
    public void Run_HelpersThatLogAndRun_HasTheListedFlows() =>
        Assert.Equal(["Case1", "Case2", "Case3", "Case5", "Case7", "Case9"], new FlowProgram(Members).Run());

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Source))]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_HelpersThatLogAndRun_ReportsWhatTheArgumentReaches(string pass) =>
        Assert.Equal(
        [
            "Case1 command", "Case2 command", "Case3 command", "Case4 log", "Case5 command", "Case6 log",
            "Case7 command", "Case8 log", "Case9 command"
        ], new FlowProgram(Members).ScanCategories(Enum.Parse<FlowProgram.Pass>(pass)));

    private const string HeldMembers = """
        class Runner
        {
            string tool, note = "";
            public Runner(string text) { tool = text; }
            public void Go(string text) { note = text; Console.WriteLine(note); Process.Start(tool); }
            public void Show() { Console.WriteLine(tool); }
            public void KeepAndGo(string text) { tool = text; Go(""); }
            public void ShowAndGo() { Show(); Go(""); }
        }
        class Relay
        {
            string note = "", tool = "";
            public Relay(string text) { note = text; }
            public void Open() => Show();
            void Show() { Console.WriteLine(note); Process.Start(tool); Pass(); }
            void Pass() => Start();
            void Start() => Process.Start(note);
        }
        static void Case1() { var runner = new Runner(Console.ReadLine()); runner.Go(""); }
        static void Case2() { var runner = new Runner("ls"); runner.Go(Console.ReadLine()); }
        static void Case3() { var runner = new Runner(Console.ReadLine()); runner.Show(); }
        static void Case4() { var runner = new Runner("ls"); runner.KeepAndGo(Console.ReadLine()); }
        static void Case5() { var runner = new Runner(Console.ReadLine()); runner.ShowAndGo(); }
        static void Case6() { var relay = new Relay(Console.ReadLine()); relay.Open(); }
        """;

    [Fact]
    public void Run_MembersLoggedAndRun_HasTheListedFlows() =>
        Assert.Equal(["Case1", "Case4", "Case5", "Case6"], new FlowProgram(HeldMembers).Run());

    [Fact]
    public void DataFlows_MembersLoggedAndRun_ReportsWhatTheMemberReaches() =>
        Assert.Equal(["Case1 command", "Case2 log", "Case3 log", "Case4 command", "Case5 command", "Case6 command"],
            new FlowProgram(HeldMembers).ScanCategories(FlowProgram.Pass.Source));

    // AppendHeader is a header sink by its name. Uri.EscapeDataString cleans a value for a header, which is medium, and
    // not for a regular expression, which is low.
    private const string CleanedMembers = """
        static void AppendHeader(string text) { }
        static void AppendAndMatch(string text)
        {
            AppendHeader(text);
            _ = new System.Text.RegularExpressions.Regex(text);
        }
        static void Case1() => AppendAndMatch(Console.ReadLine());
        static void Case2() => AppendAndMatch(Uri.EscapeDataString(Console.ReadLine()));
        """;

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Source))]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_ValueCleanedForTheMoreSevereSink_ReportsTheOther(string pass) =>
        Assert.Equal(["Case1 header", "Case2 redos"],
            new FlowProgram(CleanedMembers).ScanCategories(Enum.Parse<FlowProgram.Pass>(pass)));
}
