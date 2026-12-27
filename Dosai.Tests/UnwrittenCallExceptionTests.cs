using System.Text.RegularExpressions;
using Depscan;
using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

// An indexer, a property setter, a user-defined operator, a foreach and an await call a method
// without being written as calls, and each can throw an exception that holds its operand. So can a
// range, a pattern, a deconstruction and the ToString() that text calls on an object. The
// source pass and the IL pass must give the same answer for them, so one fixture is analyzed as
// source and as its build. A name ends in _YES when its source must reach the sink in the catch.
public sealed partial class UnwrittenCallExceptionTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Threading.Tasks;

        public class Box
        {
            public string Text => "a";
            public string Name { get => "a"; set => throw new Exception(value); }
            public int this[string key] { get => throw new Exception(key); set => throw new Exception(key + value); }
            public static Box operator +(Box a, string b) => throw new Exception(b);
            public static Box operator !(Box a) => throw new Exception(a.Text);
            public static explicit operator Box(string s) => throw new Exception(s);
            public static implicit operator Box(int n) => new Box();
        }

        public class Pair
        {
            private readonly string _value;
            public Pair(string value) { _value = value; }
            public void Deconstruct(out string first, out string second) => throw new Exception(_value);
        }

        public static class Program
        {
            public static void Main() { }
            static async Task<string> Fetch(string s) { await Task.Yield(); throw new Exception(s); }
            static IEnumerable<string> Lines(string s) { yield return "a"; throw new Exception(s); }

            static void DictionaryKey_YES() { var t = Console.ReadLine(); var d = new Dictionary<string, int>(); try { Environment.ExitCode = d[t!]; } catch (Exception e) { Process.Start(e.Message); } }
            static void IndexerRead_YES() { var t = Console.ReadLine(); var b = new Box(); try { Environment.ExitCode = b[t!]; } catch (Exception e) { Process.Start(e.Message); } }
            static void IndexerWrite_YES() { var t = Console.ReadLine(); var b = new Box(); try { b[t!] = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void Setter_YES() { var t = Console.ReadLine(); var b = new Box(); try { b.Name = t!; } catch (Exception e) { Process.Start(e.Message); } }
            static void Operator_YES() { var t = Console.ReadLine(); var b = new Box(); try { b = b + t!; } catch (Exception e) { Process.Start(e.Message); } }
            static void CompoundOperator_YES() { var t = Console.ReadLine(); var b = new Box(); try { b += t!; } catch (Exception e) { Process.Start(e.Message); } }
            static void ExplicitConversion_YES() { var t = Console.ReadLine(); try { var b = (Box)t!; } catch (Exception e) { Process.Start(e.Message); } }
            static async Task Awaited_YES() { var t = Console.ReadLine(); var task = Fetch(t!); try { await task; } catch (Exception e) { Process.Start(e.Message); } }
            static void TaskResult_YES() { var t = Console.ReadLine(); var task = Fetch(t!); try { Environment.ExitCode = task.Result.Length; } catch (Exception e) { Process.Start(e.Message); } }
            static void Enumerated_YES() { var t = Console.ReadLine(); var lines = Lines(t!); try { foreach (var line in lines) { Environment.ExitCode = 1; } } catch (Exception e) { Process.Start(e.Message); } }
            static void Wrap(string s) { var d = new Dictionary<string, int>(); try { Environment.ExitCode = d[s]; } catch (Exception e) { Process.Start(e.Message); } }
            static void Summary_YES() { Wrap(Console.ReadLine()!); }

            static void Characters_NO() { var t = Console.ReadLine(); try { if (t![3] == 'a') Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void Length_NO() { var t = Console.ReadLine(); try { if (t!.Length > 3) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void PlainGetter_NO() { var t = Console.ReadLine(); var u = new Uri(t!); try { if (u.Port > 3) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void ImplicitConversion_NO() { var t = Console.ReadLine(); try { ReadOnlySpan<char> s = t; if (s.Length > 3) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void ArrayLoop_NO() { var t = new[] { Console.ReadLine() }; try { foreach (var s in t) { Environment.ExitCode = 1; } } catch (Exception e) { Process.Start(e.Message); } }
            static void CleanKey_NO() { var t = Console.ReadLine(); var d = new Dictionary<string, int>(); try { Environment.ExitCode = d["a"]; } catch (Exception e) { Process.Start(e.Message); } }

            static Pair[] Pairs(string s) => Array.ConvertAll(s.Split(','), part => new Pair(part));
            static void InterpolatedObject_YES() { object t = Console.ReadLine()!;
                try { var line = $"got {t}"; } catch (Exception e) { Process.Start(e.Message); } }
            static void InterpolatedText_NO() { var t = Console.ReadLine();
                try { var line = $"got {t,5} {Environment.ExitCode}"; }
                catch (Exception e) { Process.Start(e.Message); } }
            static void InterpolatedBool_NO() { var on = Console.ReadLine() == "on";
                try { var line = $"is it on? {on}"; } catch (Exception e) { Process.Start(e.Message); } }
            static void InterpolatedNumber_NO() { var n = Console.ReadLine()!.Length;
                try { var line = $"got {n:x} of {n}"; } catch (Exception e) { Process.Start(e.Message); } }
            static void FormattableText_NO() { object t = Console.ReadLine()!;
                try { FormattableString line = $"got {t}"; } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatObject_YES() { object t = Console.ReadLine()!;
                try { var line = "got " + t; } catch (Exception e) { Process.Start(e.Message); } }
            static void AppendObject_YES() { object t = Console.ReadLine()!; var line = "got ";
                try { line += t; } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatBool_NO() { var on = Console.ReadLine() == "on";
                try { var line = "on: " + on; } catch (Exception e) { Process.Start(e.Message); } }
            static void AppendNumber_NO() { var n = Console.ReadLine()!.Length; var line = "got "; try { line += n;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void WrittenBoolText_NO() { var on = Console.ReadLine() == "on";
                try { var line = on.ToString(); } catch (Exception e) { Process.Start(e.Message); } }
            static void Tuple_NO() { var t = Console.ReadLine();
                try { var pair = (t, 1); } catch (Exception e) { Process.Start(e.Message); } }
            static void WrittenTuple_NO() { var t = Console.ReadLine();
                try { var pair = new ValueTuple<string?, int>(t, 1); }
                catch (Exception e) { Process.Start(e.Message); } }
            static void ToNullable_NO() { var on = Console.ReadLine() == "on"; bool? copy = null;
                try { copy = on; } catch (Exception e) { Process.Start(e.Message); } }
            static void CompareNullable_NO(int? request) { var n = request;
                try { if (n == 3) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void SwitchOnText_NO() { var t = Console.ReadLine();
                try { switch (t) { case "a": case "b": case "c": case "d": case "e": case "f": case "g": case "h":
                    Environment.ExitCode = 1; break; } } catch (Exception e) { Process.Start(e.Message); } }
            static void Lock_NO() { object t = Console.ReadLine()!;
                try { lock (t) { Environment.ExitCode = 1; } } catch (Exception e) { Process.Start(e.Message); } }
            static void TextRange_YES() { var t = Console.ReadLine();
                try { var rest = t![1..]; } catch (Exception e) { Process.Start(e.Message); } }
            static void TextIndex_NO() { var t = Console.ReadLine();
                try { var last = t![^1]; } catch (Exception e) { Process.Start(e.Message); } }
            static void ListIndex_YES() { var t = new List<string> { Console.ReadLine()! };
                try { var last = t[^1]; } catch (Exception e) { Process.Start(e.Message); } }
            static void ArrayRange_YES() { var t = Console.ReadLine()!.Split(',');
                try { var rest = t[1..]; } catch (Exception e) { Process.Start(e.Message); } }
            static void ArrayIndex_NO() { var t = Console.ReadLine()!.Split(',');
                try { var last = t[^1]; } catch (Exception e) { Process.Start(e.Message); } }
            static void ListPattern_YES() { var t = new List<string> { Console.ReadLine()! };
                try { if (t is [var first, ..]) Environment.ExitCode = 1; }
                catch (Exception e) { Process.Start(e.Message); } }
            static void ListPatternLength_NO() { var t = new List<string> { Console.ReadLine()! };
                try { if (t is [_, ..]) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void TextPattern_NO() { var t = Console.ReadLine();
                try { if (t is ['a', ..]) Environment.ExitCode = 1; }
                catch (Exception e) { Process.Start(e.Message); } }
            static void SlicePattern_YES() { var t = Console.ReadLine();
                try { if (t is [_, .. var rest]) Environment.ExitCode = 1; }
                catch (Exception e) { Process.Start(e.Message); } }
            static void Deconstruction_YES() { var t = new Pair(Console.ReadLine()!);
                try { var (first, second) = t; } catch (Exception e) { Process.Start(e.Message); } }
            static void DeconstructionInLoop_YES() { var t = Pairs(Console.ReadLine()!);
                try { foreach (var (first, second) in t) Environment.ExitCode = 1; }
                catch (Exception e) { Process.Start(e.Message); } }
            static void TupleDeconstruction_NO() { var t = (Console.ReadLine(), 1);
                try { var (first, second) = t; } catch (Exception e) { Process.Start(e.Message); } }
            static void PositionalPattern_YES() { var t = new Pair(Console.ReadLine()!);
                try { if (t is (var first, _)) Environment.ExitCode = 1; }
                catch (Exception e) { Process.Start(e.Message); } }
            static void PositionalSwitch_YES() { var t = new Pair(Console.ReadLine()!);
                try { Environment.ExitCode = t switch { (var first, "a") => 1, _ => 2 }; }
                catch (Exception e) { Process.Start(e.Message); } }
        }
        """;

    // Visual Basic writes text through Conversions.ToString and concatenates an Object at run time.
    private const string VisualBasicSource = """
        Imports System
        Imports System.Diagnostics

        Public Module Program
            Public Sub Main()
            End Sub

            Sub ConcatBool_NO()
                Dim [on] = Console.ReadLine() = "on"
                Try
                    Dim line = "on: " & [on]
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub ConcatObject_YES()
                Dim t As Object = Console.ReadLine()
                Try
                    Dim line = "got " & t
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
        End Module
        """;

    [Fact]
    public void DataFlows_Source_FollowsWhatAnUnwrittenCallThrows()
    {
        using var tree = new TempTree("unwritten-call-source");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), Source);
        AssertNamedMethods(Source, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    [Fact]
    public void DataFlows_Build_FollowsWhatAnUnwrittenCallThrows()
    {
        using var tree = new TempTree("unwritten-call-build");
        EmitFixture.EmitApplication(Path.Combine(tree.Root, "app.dll"), "app", ("Program.cs", Source));
        AssertNamedMethods(Source, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    [Fact]
    public void DataFlows_DebugBuild_FollowsWhatAnUnwrittenCallThrows()
    {
        using var tree = new TempTree("unwritten-call-debug");
        var dll = EmitFixture.Emit(tree.Root, "app", Source, Path.Combine(tree.Root, "Program.cs"));
        AssertNamedMethods(Source, DataFlowAnalyzer.Analyze(dll, null));
    }

    [Fact]
    public void DataFlows_VisualBasicSource_FollowsWhatTextConversionThrows()
    {
        using var tree = new TempTree("unwritten-call-vb");
        File.WriteAllText(Path.Combine(tree.Root, "Program.vb"), VisualBasicSource);
        AssertNamedMethods(VisualBasicSource, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    [Fact]
    public void DataFlows_VisualBasicBuild_FollowsWhatTextConversionThrows()
    {
        using var tree = new TempTree("unwritten-call-vb-build");
        EmitFixture.EmitApplicationVisualBasic(Path.Combine(tree.Root, "app.dll"), "app",
            ("Program.vb", VisualBasicSource));
        AssertNamedMethods(VisualBasicSource, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    private static void AssertNamedMethods(string source, DataFlowResult result)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        // An async method's source node can carry the state machine's name, <Awaited_YES>d__0.
        var reached = result.Slices.Select(slice => nodes[slice.SourceId])
            .Select(node => CaseName().Match(node.MethodName + " " + node.ClassName).Value).Where(name => name.Length > 0);
        var expected = CaseName().Matches(source)
            .Select(match => match.Value)
            .Where(name => name.EndsWith("_YES", StringComparison.Ordinal));
        Assert.Equal(expected.Order(StringComparer.Ordinal), reached.Distinct().Order(StringComparer.Ordinal));
    }

    [GeneratedRegex(@"[A-Z][A-Za-z]+_(?:YES|NO)")]
    private static partial Regex CaseName();
}
