using Xunit;

namespace Dosai.Tests;

public sealed class SameNamedMemberFlowTests
{
    private const string Members = """
        class LineReader
        {
            public string Text;
            public int Length;
            public LineReader(string text) { Text = text; Length = Text.Length; }
        }
        class Settings
        {
            public string Text;
            public void Load() { Text = Console.ReadLine(); }
        }
        abstract class Form
        {
            public string Kept;
            protected abstract string Typed { get; set; }
            public void Keep() { Kept = Typed; }
        }
        class Dialog : Form
        {
            protected override string Typed { get; set; }
            public void Load() { Typed = Console.ReadLine(); }
        }

        static string FieldTool = "", FieldWord = "";
        interface IJob
        {
            string Tool { get; }
            void Keep() { FieldTool = Tool; }
        }
        class Job : IJob
        {
            public string Tool { get; set; } = "";
            public void Load() { Tool = Console.ReadLine(); }
        }
        class Letter : ILetter
        {
            public string Word { get; set; } = "";
            public void Keep() { FieldWord = Word; }
        }
        interface ILetter
        {
            string Word { get; set; }
            void Load() { Word = Console.ReadLine(); }
        }

        // Settings makes Text a source, and LineReader keeps Text.Length in a Length of its own: the Length of an array
        // is another member.
        static void Case1() => Process.Start("kill " + new[] { 1, 2 }.Length);

        // A member is the one that its base type or its interface declares, whichever of them assigns it.
        static void Case2() { var settings = new Settings(); settings.Load(); Process.Start(settings.Text); }
        static void Case3()
        {
            var dialog = new Dialog();
            dialog.Load();
            dialog.Keep();
            Process.Start(dialog.Kept);
        }
        static void Case4() { var job = new Job(); job.Load(); ((IJob)job).Keep(); Process.Start(FieldTool); }
        static void Case5()
        {
            var letter = new Letter();
            ((ILetter)letter).Load();
            letter.Keep();
            Process.Start(FieldWord);
        }
        """;

    private static readonly int[] WithFlow = [2, 3, 4, 5];

    [Fact]
    public void Run_MembersOfOneName_HasTheListedFlows() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_MembersOfOneName_ReportsTheFlowsOfTheRunningProgram() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Scan(FlowProgram.Pass.Source));
}
