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

        class Report
        {
            public string Name = "ls", Title = "ls";
            public string Heading => Title;
        }
        class Upload
        {
            public string Name = "", Title = "";
            public void Load() { Name = Console.ReadLine(); Title = Console.ReadLine(); }
            public string Heading => Title;
        }
        interface ITask { string Order { get; set; } void Load() { Order = Console.ReadLine(); } }
        class Task : ITask { public string Order { get; set; } = ""; }

        class Loader(string tool)
        {
            public string Tool => tool;
            public void Load() { tool = Console.ReadLine(); }
        }
        class Starter(string tool) { public string Used => tool; }

        class Login
        {
            public string User = "", Place = "", Mode = "", Host = "";
            public void Ask()
            {
                User = Console.ReadLine();
                Place = Console.ReadLine();
                Mode = Console.ReadLine();
                Host = Console.ReadLine();
            }
        }
        class Session
        {
            public string User = "ls", Place = "ls", Mode = "ls", Host = "ls", Room = "ls", Alias = "ls";
            public string Shown() => "kill " + User;
            public void Case14() { Process.Start(User); }
        }
        class Guest { public string User { get; set; } = "ls"; }
        interface IVisitor { string User { get; set; } }
        class Visitor : IVisitor { public string User { get; set; } = "ls"; }
        class Feed { public string Source = ""; public void Load() { Source = Console.ReadLine(); } }
        static void Ask(Session session) { session.User = Console.ReadLine(); }
        static void Greet(IVisitor visitor) { visitor.User = Console.ReadLine(); }
        static void Name(Session session) { session.Alias = Console.ReadLine(); }
        static void Copy(Login login, Session session) { var place = login.Place; session.Place = place; }
        static void Move(Booking booking, Session session) { session.Room = booking.Room; }
        class Booking { public string Room = ""; public void Ask() { Room = Console.ReadLine(); } }
        static void Choose(Login login, Session session) { session.Mode = login.Mode == "x" ? "ls" : "cat"; }
        static void Answer(Session session) { session.Mode = Console.ReadLine() == "x" ? "ls" : "cat"; }
        static void Recall(Session session)
        {
            var login = new Login();
            var last = "ls";
            login.Ask();
            for (var turn = 0; turn < 2; turn++)
            {
                session.Host = last;
                last = login.Host;
            }
        }
        static void Fill((string User, int Count) pair)
        {
            pair.User = Console.ReadLine();
            var row = new { User = Console.ReadLine() };
            Console.WriteLine(pair.User + row.User);
        }
        static void Mark(Exception error) { error.Source = Console.ReadLine(); }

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

        // A member of the same name in an unrelated type is another member, and one that implements an interface member
        // is that member.
        static void Case6() { new Upload().Load(); Process.Start(new Report().Name); }
        static void Case7() { new Upload().Load(); Process.Start(new Report().Heading); }
        static void Case8() { var upload = new Upload(); upload.Load(); Process.Start(upload.Heading); }
        static void Case9() { var task = new Task(); ((ITask)task).Load(); Process.Start(task.Order); }

        // A parameter of a primary constructor is a member of its type alone.
        static void Case10() { var loader = new Loader("ls"); loader.Load(); Process.Start(loader.Tool); }
        static void Case11() { new Loader("ls").Load(); Process.Start(new Starter("ls").Used); }

        // A member that a method assigns on another object. Login, Booking and Feed assign a source to one of that
        // name.
        static void Case12() { var session = new Session(); Ask(session); Process.Start(session.User); }
        static void Case13() { var session = new Session(); Ask(session); Process.Start(session.Shown()); }
        static void Case14() { var session = new Session(); Ask(session); session.Case14(); }
        static void Case15()
        {
            var login = new Login();
            var session = new Session();
            login.Ask();
            Copy(login, session);
            Process.Start(session.Place);
        }
        static void Case16() { Ask(new Session()); Greet(new Visitor()); Process.Start(new Guest().User); }
        static void Case17() { var session = new Session(); Name(session); Process.Start(session.Alias); }
        static void Case18() { Mark(new Exception()); Process.Start("" + new Exception().Source); }
        static void Case19() { Fill(("", 1)); var row = new { User = "ls" }; Process.Start(row.User); }
        static void Case20() { Fill(("", 1)); (string User, int Count) pair = ("ls", 1); Process.Start(pair.User); }
        static void Case21() { var row = new { User = Console.ReadLine() }; Process.Start(row.User); }
        static void Case22()
        {
            var login = new Login();
            var session = new Session();
            login.Ask();
            Choose(login, session);
            Answer(session);
            Process.Start(session.Mode);
        }
        static void Case23() { var session = new Session(); Recall(session); Process.Start(session.Host); }
        static void Case24()
        {
            var booking = new Booking();
            var session = new Session();
            booking.Ask();
            Move(booking, session);
            Process.Start(session.Room);
        }
        """;

    private static readonly int[] WithFlow = [2, 3, 4, 5, 8, 9, 10, 12, 13, 14, 15, 17, 21, 23, 24];

    // No type assigns a source to an Alias of its own.
    private static readonly int[] Missed = [17];

    [Fact]
    public void Run_MembersOfOneName_HasTheListedFlows() =>
        Assert.Equal(FlowProgram.Names(WithFlow), new FlowProgram(Members).Run());

    [Fact]
    public void DataFlows_MembersOfOneName_GoByTheTypeThatDeclaresThem() =>
        Assert.Equal(FlowProgram.Names(WithFlow.Except(Missed)),
            new FlowProgram(Members).Scan(FlowProgram.Pass.Source));
}
