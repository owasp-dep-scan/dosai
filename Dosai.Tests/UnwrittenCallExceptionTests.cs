using System.Text.RegularExpressions;
using Depscan;
using Xunit;

namespace Dosai.Tests;

// An indexer, a property setter, a user-defined operator, a foreach and an await call a method
// without being written as calls, and each can throw an exception that holds its operand. The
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
        }
        """;

    [Fact]
    public void DataFlows_Source_FollowsWhatAnUnwrittenCallThrows()
    {
        using var tree = new TempTree("unwritten-call-source");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), Source);
        AssertNamedMethods(DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    [Fact]
    public void DataFlows_Build_FollowsWhatAnUnwrittenCallThrows()
    {
        using var tree = new TempTree("unwritten-call-build");
        EmitFixture.EmitApplication(Path.Combine(tree.Root, "app.dll"), "app", ("Program.cs", Source));
        AssertNamedMethods(DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    private static void AssertNamedMethods(DataFlowResult result)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        // An async method's source node can carry the state machine's name, <Awaited_YES>d__0.
        var reached = result.Slices.Select(slice => nodes[slice.SourceId])
            .Select(node => CaseName().Match(node.MethodName + " " + node.ClassName).Value).Where(name => name.Length > 0);
        var expected = CaseName().Matches(Source).Select(match => match.Value).Where(name => name.EndsWith("_YES", StringComparison.Ordinal));
        Assert.Equal(string.Join(' ', expected.Order(StringComparer.Ordinal)), string.Join(' ', reached.Distinct().Order(StringComparer.Ordinal)));
    }

    [GeneratedRegex(@"[A-Z][A-Za-z]+_(?:YES|NO)")]
    private static partial Regex CaseName();
}
