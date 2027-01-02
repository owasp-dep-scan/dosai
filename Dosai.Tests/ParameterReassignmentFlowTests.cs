using Xunit;

namespace Dosai.Tests;

// What a parameter holds after its own method assigned it: the value it is given last, on each path.
public sealed class ParameterReassignmentFlowTests
{
    private const string Members = """
        static string Field = "", FieldTwo = "";

        // Assigned a value that still holds the typed line.
        static void Swap(string a, string b) { (a, b) = (b, a); Process.Start(b); }
        static void Case1() => Swap(Console.ReadLine(), "");
        static void Case2() => Swap("", Console.ReadLine());
        static void SwapThenFirst(string a, string b) { (a, b) = (b, a); Process.Start(a); }
        static void Case3() => SwapThenFirst("", Console.ReadLine());
        static void Case4() => SwapThenFirst(Console.ReadLine(), "");

        static void OrElse(string a, string b) { a ??= b; Process.Start(a); }
        static void Case5() => OrElse(null, Console.ReadLine());
        static void Case6() => OrElse(Console.ReadLine(), "");
        static void OrElseOther(string a, string b) { a ??= b; Process.Start(b); }
        static void Case7() => OrElseOther(Console.ReadLine(), "");

        static void ThroughField(string a) { Field = a; a = Field; Process.Start(a); }
        static void Case8() => ThroughField(Console.ReadLine());
        static void OverField(string a) { FieldTwo = a; FieldTwo = ""; a = FieldTwo; Process.Start(a); }

        // The end of a loop is the start of its next turn.
        static void NextTurn(string a, string b)
        {
            while (Flag()) { Process.Start(a); a = b; }
        }
        static void Case9() => NextTurn("", Console.ReadLine());
        static void Case10() => NextTurn(Console.ReadLine(), "");
        static void OneTurn(string a, string b) { Process.Start(a); a = b; }
        static void Case11() => OneTurn("", Console.ReadLine());

        static void InOneBranch(string a) { if (Flag()) a = ""; Process.Start(a); }
        static void Case12() => InOneBranch(Console.ReadLine());
        static void InBothBranches(string a) { if (Flag()) a = ""; else a = "ls"; Process.Start(a); }
        static void Case13() => InBothBranches(Console.ReadLine());

        static void InHandler(string a, string b)
        {
            try { a = b; if (Flag()) throw new Exception(); a = ""; } catch (Exception) { Process.Start(a); }
        }
        static void Case14() => InHandler("", Console.ReadLine());
        static void AfterTry(string a, string b) { try { b = a; } finally { b = ""; } Process.Start(b); }
        static void Case15() => AfterTry(Console.ReadLine(), "");

        // From one parameter to another by reference.
        static void Copy(ref string to, ref string from) { to = from; }
        static void Case16() { string a = "", b = Console.ReadLine(); Copy(ref a, ref b); Process.Start(a); }
        static void Case17() { string a = Console.ReadLine(), b = ""; Copy(ref a, ref b); Process.Start(a); }
        static void Use(ref string a) { Process.Start(a); }
        static void OnByReference(string a) { Use(ref a); }
        static void Case18() => OnByReference(Console.ReadLine());
        static void CleanedFirst(string a) { a = ""; Use(ref a); }
        static void Case19() => CleanedFirst(Console.ReadLine());
        static void Give(string from, out string to) { to = from; }
        static void OnThroughOut(string a) { string local; Give(a, out local); Process.Start(local); }
        static void Case20() => OnThroughOut(Console.ReadLine());
        static void OutOfClean(string a) { string local; Give("", out local); Process.Start(local); }
        static void Case21() => OutOfClean(Console.ReadLine());

        static void Local(string a) { void Set(string text) { a = text; } Set(""); Set(a); Process.Start(a); }
        static string Returned(string a, string b) { a = b; return a; }
        static void Case22() => Process.Start(Returned("", Console.ReadLine()));
        static void Case23() => Process.Start(Returned(Console.ReadLine(), ""));
        """;

    private static readonly int[] WithFlow = [1, 3, 5, 6, 8, 9, 10, 12, 14, 16, 18, 20, 22];

    // Reported although the program has no such flow. A callee may leave a `ref` argument as it is, so what the
    // caller had there stays beside what the callee wrote. A call gives what its arguments carry, also when the
    // callee returns another one. In a source summary each assignment adds to a variable.
    private static readonly int[] OverReported = [17, 23];
    private static readonly int[] OverReportedInSource = [2, 4, 15];

    private static string[] Names(params IEnumerable<int> cases) =>
        [.. cases.Select(number => $"Case{number}").Order(StringComparer.Ordinal)];

    [Fact]
    public void Run_ReassignedParameters_HasTheListedFlows() =>
        Assert.Equal(Names(WithFlow), new FlowProgram(Members).Run());

    [Theory]
    [InlineData(nameof(FlowProgram.Pass.Debug))]
    [InlineData(nameof(FlowProgram.Pass.Release))]
    public void DataFlows_ReassignedParametersInAssembly_FollowsTheLastValue(string pass) =>
        Assert.Equal(Names([.. WithFlow, .. OverReported]),
            new FlowProgram(Members).Scan(Enum.Parse<FlowProgram.Pass>(pass)));

    [Fact]
    public void DataFlows_ReassignedParametersInSource_FollowsEachAssignment() =>
        Assert.Equal(Names([.. WithFlow, .. OverReported, .. OverReportedInSource]),
            new FlowProgram(Members).Scan(FlowProgram.Pass.Source));
}
