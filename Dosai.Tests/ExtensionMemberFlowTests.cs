using Depscan.DataFlow;
using Depscan;
using Xunit;

namespace Dosai.Tests;

// A member of a C# extension block takes the block's receiver as the first parameter of the built
// method, so a flow goes into and through it whether it is called on the receiver or as a static
// method. Each method is named for whether its source must reach a sink (_YES) or must not (_NO).
public sealed class ExtensionMemberFlowTests
{
    private const string Source = """
        using System;
        using System.Diagnostics;

        public static class Extensions
        {
            extension(string text)
            {
                public void Launch() { Process.Start(text); }
                public void LaunchArgument(string other) { Process.Start(other); }
                public void LaunchReceiver(string other) { Process.Start(text); }
                public static void LaunchStatic(string other) { Process.Start(other); }
                public string Echo() => text;
                public void Fail() { throw new InvalidOperationException(text); }
            }
            extension<T>(T value)
            {
                public void LaunchGeneric() { Process.Start(value!.ToString()!); }
            }
            extension(ref int number)
            {
                public void LaunchNumber() { Process.Start(number.ToString()); }
            }
        }

        public static class Program
        {
            public static void Main() { }
            static void F01_OnReceiver_YES() { var t = Console.ReadLine()!; t.Launch(); }
            static void F02_StaticForm_YES() { var t = Console.ReadLine()!; Extensions.Launch(t); }
            static void F03_Argument_YES() { var t = Console.ReadLine()!; "x".LaunchArgument(t); }
            static void F04_HarmlessArgument_NO() { var t = Console.ReadLine()!; t.LaunchArgument("ls"); }
            static void F05_ArgumentStaticForm_YES() { var t = Console.ReadLine()!; Extensions.LaunchArgument("x", t); }
            static void F06_HarmlessArgumentStaticForm_NO()
            {
                var t = Console.ReadLine()!; Extensions.LaunchArgument(t, "ls");
            }
            static void F07_ReceiverBesideArgument_YES() { var t = Console.ReadLine()!; t.LaunchReceiver("y"); }
            static void F08_HarmlessReceiver_NO() { var t = Console.ReadLine()!; "ls".LaunchReceiver(t); }
            static void F09_StaticMember_YES() { var t = Console.ReadLine()!; string.LaunchStatic(t); }
            static void F10_StaticMemberStaticForm_YES() { var t = Console.ReadLine()!; Extensions.LaunchStatic(t); }
            static void F11_Returned_YES() { var t = Console.ReadLine()!; Process.Start(t.Echo()); }
            static void F12_ReturnedClean_NO() { var t = Console.ReadLine()!; Process.Start("ls".Echo()); }
            static void F13_GenericReceiver_YES() { var t = Console.ReadLine()!; t.LaunchGeneric(); }
            static void Forward(string s) { s.Launch(); }
            static void F14_ThroughHelper_YES() { Forward(Console.ReadLine()!); }
            static void F15_ByReferenceReceiver_YES() { var n = Console.ReadLine()!.Length; n.LaunchNumber(); }
            static void F16_Thrown_YES()
            {
                var t = Console.ReadLine()!;
                try { t.Fail(); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F18_AfterQuestionMark_YES() { Console.ReadLine()?.Launch(); }
            static void F19_AfterQuestionMarkThrown_YES()
            {
                var t = Console.ReadLine();
                try { t?.Fail(); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F20_AfterQuestionMarkReturned_YES() { Process.Start(Console.ReadLine()?.Echo()!); }
        }
        """;

    // A call that does not bind cleanly is matched to its candidates, receiver first.
    private const string Unbound = """
        public static class Unbound
        {
            static void F17_UnboundReceiver_YES()
            {
                var t = System.Console.ReadLine()!; t.LaunchReceiver(Missing.Value);
            }
        }
        """;

    [Fact]
    public void DataFlows_ExtensionMembers_TakeTheReceiverAsTheFirstParameter()
    {
        using var tree = new TempTree("extension-members");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), Source);
        File.WriteAllText(Path.Combine(tree.Root, "Unbound.cs"), Unbound);

        Assert.Equal(Expected(Source + Unbound), Reached(tree.Root, Source + Unbound));
    }

    [Fact]
    public void DataFlows_ExtensionMembersBuild_GivesTheSameFlows()
    {
        using var tree = new TempTree("extension-members-built");
        var dll = EmitFixture.EmitApplication(Path.Combine(tree.Root, "app.dll"), "app", ("Program.cs", Source));

        Assert.Equal(Expected(Source), Reached(dll, Source));
    }

    private static List<string> Named(string source) =>
        System.Text.RegularExpressions.Regex.Matches(source, @"F\d\d\w+?_(?:YES|NO)(?=\()")
            .Select(match => match.Value).Distinct().Order(StringComparer.Ordinal).ToList();

    private static List<string> Expected(string source) =>
        Named(source).Where(name => name.EndsWith("_YES", StringComparison.Ordinal)).ToList();

    private static List<string> Reached(string path, string source)
    {
        var result = DataFlowAnalyzer.Analyze(path, null);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var reached = result.Slices.Select(slice => nodes[slice.SourceId].MethodName).ToHashSet(StringComparer.Ordinal);
        return Named(source).Where(reached.Contains).ToList();
    }
}
