using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Depscan;
using Depscan.DataFlow;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Dosai.Tests;

// Issue #186: the IL pass gave a catch variable the taint of the whole evaluation stack after
// every instruction of the try, so a value that a branch or a compare only read appeared in the
// exception. The rules under test, in the body interpreter and in the summary interpreter: only a
// call hands its arguments and receiver to a handler, `throw` hands the thrown value, `rethrow`
// hands the caught exception on, a filter continues into its handler, and `leave` runs the
// finally blocks it exits before reaching its target. Every method of the fixture names what it
// owes: `_YES` a slice, `_NO` none. Each runs on a Debug and on a Release build, whose IL differs.
public sealed class Issue186ExceptionFlowTests
{
    private const string Source = """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Text.RegularExpressions;
        using System.Threading.Tasks;

        public static class Program
        {
            public static void Main() { }

            static void Lookup(string s) { throw new InvalidOperationException(s); }
            static bool Flag() => Environment.ProcessorCount > 2;
            static bool Run(string s) { Process.Start(s); return true; }
            static void Use(string s, int n) { }

            // Instructions that cannot put a value into an exception.
            static void BranchOnly_NO() { var t = Console.ReadLine(); var lit = t == "on"; try { if (lit) { Environment.ExitCode = 1; } } catch (Exception e) { Process.Start(e.Message); } }
            static void LoadBesideUnrelatedCall_NO() { var t = Console.ReadLine(); string k; try { k = t!; Flag(); } catch (Exception e) { Process.Start(e.Message); } }
            static void EqualityInTry_NO() { var t = Console.ReadLine(); try { if (t == "on") Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void InequalityInTry_NO() { var t = Console.ReadLine(); try { if (t != "on") Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void EqualsInTry_NO() { var t = Console.ReadLine(); try { if (t!.Equals("on")) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void IsNullOrEmptyInTry_NO() { var t = Console.ReadLine(); try { if (string.IsNullOrEmpty(t)) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void IsNullOrWhiteSpaceInTry_NO() { var t = Console.ReadLine(); try { if (string.IsNullOrWhiteSpace(t)) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void LengthInTry_NO() { var t = Console.ReadLine(); try { if (t!.Length > 3) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatInTry_NO() { var t = Console.ReadLine(); var x = "a"; try { x = t + "!"; } catch (Exception e) { Process.Start(e.Message); } }
            static void CallWithConstant_NO() { var t = Console.ReadLine(); try { Lookup("const"); } catch (Exception e) { Process.Start(e.Message); } }
            static void ThrowFixed_NO() { var t = Console.ReadLine(); try { throw new Exception("fixed" + (t == "x")); } catch (Exception) { Process.Start("ls"); } }
            static void ValueBelowTheCall_NO() { var t = Console.ReadLine(); var x = "a"; try { x = t + Environment.ProcessorCount; } catch (Exception e) { Process.Start(e.Message); } }

            // Calls and throws do.
            static void Throw_YES() { var t = Console.ReadLine(); try { throw new Exception(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void Parse_YES() { var t = Console.ReadLine(); try { Environment.ExitCode = int.Parse(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void VoidCall_YES() { var t = Console.ReadLine(); try { Lookup(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void Constructor_YES() { var t = Console.ReadLine(); try { using var f = new StreamReader(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void ReceiverAndArgument_YES() { var t = Console.ReadLine(); var u = new Uri("http://a"); try { u = new Uri(u, t); } catch (Exception e) { Process.Start(e.Message); } }
            static void Receiver_YES() { var t = Console.ReadLine(); try { t!.Substring(5); } catch (Exception e) { Process.Start(e.Message); } }
            static void ByReference_YES() { var t = Console.ReadLine(); try { Touch(ref t); } catch (Exception e) { Process.Start(e.Message); } }
            static void Touch(ref string? s) { throw new InvalidOperationException(s); }
            static void OwnEquals_YES() { var t = Console.ReadLine(); try { Guard.Equals(t!); } catch (Exception e) { Process.Start(e.Message); } }

            // Filters.
            static void Filter_YES() { var t = Console.ReadLine(); try { throw new Exception(t); } catch (Exception e) when (e.Message.Length > 2) { Process.Start(e.Message); } }
            static void FilterBodyPlain_YES() { var t = Console.ReadLine(); try { Flag(); } catch (Exception) when (Flag()) { Process.Start(t!); } }
            static void FilterRead_YES() { var t = Console.ReadLine(); try { Lookup(t!); } catch (InvalidOperationException e) when (Run(e.Message)) { } }
            static void FilterClean_NO() { var t = Console.ReadLine(); try { Lookup("c"); } catch (Exception e) when (Flag()) { Process.Start(e.Message); } }

            // Finally.
            static void FinallyAssign_YES() { var t = Console.ReadLine(); var x = "a"; try { Flag(); } finally { x = t; } Process.Start(x!); }
            static void FinallyClean_NO() { var t = Console.ReadLine(); var x = t; try { Flag(); } finally { x = "safe"; } Process.Start(x!); }
            static void NestedFinally_YES() { var t = Console.ReadLine(); var x = "a"; try { try { Flag(); } finally { x = t; } } finally { Flag(); } Process.Start(x!); }
            static void NestedFinallyOuterCleans_NO() { var t = Console.ReadLine(); var x = "a"; try { try { Flag(); } finally { x = t; } } finally { x = "safe"; } Process.Start(x!); }
            static void NestedFinallyInnerCleansFirst_YES() { var t = Console.ReadLine(); var x = "a"; try { try { Flag(); } finally { x = "safe"; } } finally { x = t; } Process.Start(x!); }
            static void TryInsideFinally_YES() { var t = Console.ReadLine(); var x = "a"; try { Flag(); } finally { try { Flag(); } finally { x = t; } Flag(); } Process.Start(x!); }
            static void TryInsideFinally_NO() { var t = Console.ReadLine(); var x = t; try { Flag(); } finally { try { Flag(); } finally { x = "safe"; } Flag(); } Process.Start(x!); }
            static void ReturnInTryFinally_YES() { var t = Console.ReadLine(); try { if (Flag()) return; } finally { Process.Start(t!); } }
            static void ReturnValueThroughFinally_YES() { var t = Console.ReadLine(); Process.Start(Keep(t!)); }
            static string Keep(string s) { try { return s; } finally { Flag(); } }
            static void BreakThroughFinally_YES() { var t = Console.ReadLine(); var x = "a"; for (var i = 0; i < 3; i++) { try { if (Flag()) break; } finally { x = t; } } Process.Start(x!); }
            static void ContinueThroughFinally_NO() { var t = Console.ReadLine(); var x = t; do { try { if (Flag()) continue; } finally { x = "safe"; } } while (Flag()); Process.Start(x!); }
            static void LeaveCatchThroughFinally_YES() { var t = Console.ReadLine(); var x = "a"; try { Flag(); } catch (Exception) { Flag(); } finally { x = t; } Process.Start(x!); }
            static void LeaveCatchThroughFinally_NO() { var t = Console.ReadLine(); var x = t; try { Flag(); } catch (Exception) { Flag(); } finally { x = "safe"; } Process.Start(x!); }
            static void FinallyAfterException_YES() { var t = Console.ReadLine(); var x = "a"; try { x = t; Flag(); } finally { Process.Start(x!); } }

            // What a catch or a later statement reads of a local.
            static void AfterTry_YES() { var t = Console.ReadLine(); var x = "a"; try { x = t; Flag(); } catch (Exception) { } Process.Start(x!); }
            static void CatchAssign_YES() { var t = Console.ReadLine(); var x = "a"; try { Flag(); } catch (Exception) { x = t; } Process.Start(x!); }

            // Rethrow.
            static void Rethrow_YES() { var t = Console.ReadLine(); try { try { throw new Exception(t); } catch (Exception) { throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void RethrowFromCall_YES() { var t = Console.ReadLine(); try { try { Lookup(t!); } catch (Exception) { Flag(); throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void RethrowAfterNestedCatch_YES() { var t = Console.ReadLine(); try { try { throw new Exception(t); } catch (Exception) { try { Lookup("c"); } catch (Exception) { } throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void RethrowOfFilter_YES() { var t = Console.ReadLine(); try { try { throw new Exception(t); } catch (Exception) when (Flag()) { throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void RethrowClean_NO() { var t = Console.ReadLine(); try { try { throw new Exception("c"); } catch (Exception) { var x = t; throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void RethrowInnerCatch_NO() { var t = Console.ReadLine(); try { throw new Exception(t); } catch (Exception) { try { try { throw new Exception("c"); } catch (Exception) { throw; } } catch (Exception e) { Process.Start(e.Message); } } }
            static void ThrowWrapped_YES() { var t = Console.ReadLine(); try { try { throw new Exception(t); } catch (Exception i) { throw new Exception("x", i); } } catch (Exception e) { Process.Start(e.ToString()); } }

            // What the thrown object holds in a field of its own.
            class Refused : Exception { public string? Path, Other; }
            static void ThrownField_YES() { var t = Console.ReadLine(); try { throw new Refused { Path = t }; } catch (Refused e) { Process.Start(e.Path!); } }
            static void ThrownOtherField_NO() { var t = Console.ReadLine(); try { throw new Refused { Path = t }; } catch (Refused e) { Process.Start(e.Other!); } }

            // A validator's branch inside a try.
            static void GuardedValidator_YES() { var t = Console.ReadLine(); try { if (Regex.IsMatch(t!, "a")) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void ValueBelowValidator_NO() { var t = Console.ReadLine(); var x = "a"; try { x = t + (Regex.IsMatch("x", "a") ? "y" : "z"); } catch (Exception e) { Process.Start(e.Message); } }

            // Async state machines.
            static async Task AsyncThrow_YES() { var t = Console.ReadLine(); try { await Task.Yield(); throw new Exception(t); } catch (Exception e) { Process.Start(e.Message); } }
            static async Task AsyncBranch_NO() { var t = Console.ReadLine(); var lit = t == "on"; try { await Task.Yield(); if (lit) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static async Task AsyncFinallyAssign_YES() { var t = Console.ReadLine(); var x = "a"; try { await Task.Yield(); } finally { x = t; } Process.Start(x!); }

            // The summary interpreter, through a wrapper.
            static void WrapBranch(string s) { try { if (s == "a") Environment.ExitCode = 2; } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryBranch_NO() { WrapBranch(Console.ReadLine()!); }
            static void WrapThrow(string s) { try { throw new Exception(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryThrow_YES() { WrapThrow(Console.ReadLine()!); }
            static void WrapCall(string s) { try { Lookup(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryCall_YES() { WrapCall(Console.ReadLine()!); }
            static void WrapFilter(string s) { try { Flag(); } catch (Exception) when (Flag()) { Process.Start(s); } }
            static void SummaryFilterBody_YES() { WrapFilter(Console.ReadLine()!); }
            static void WrapFilterRead(string s) { try { throw new Exception(s); } catch (Exception e) when (e.Message.Length > 1) { Process.Start(e.Message); } }
            static void SummaryFilterRead_YES() { WrapFilterRead(Console.ReadLine()!); }
            static void WrapFinally(string s) { var x = "a"; try { Flag(); } finally { x = s; } Process.Start(x); }
            static void SummaryFinally_YES() { WrapFinally(Console.ReadLine()!); }
            static void WrapFinallyClean(string s) { var x = s; try { Flag(); } finally { x = "safe"; } Process.Start(x); }
            static void SummaryFinallyClean_NO() { WrapFinallyClean(Console.ReadLine()!); }
            static void WrapRethrow(string s) { try { try { throw new Exception(s); } catch (Exception) { throw; } } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryRethrow_YES() { WrapRethrow(Console.ReadLine()!); }

            // An `out` argument's old value is not read by the method it is passed to; a `ref` one is.
            static void Refill(out string s) { s = "x"; }
            static void Check(ref string s) { if (s != "x") throw new ArgumentException(s); }
            static void Mixed(string kept, out string s) { s = "x"; throw new ArgumentException(kept); }
            static void OutOwnMethod_NO() { var t = Console.ReadLine()!;
                try { Refill(out t); } catch (Exception e) { Process.Start(e.Message); } }
            static void OutFrameworkMethod_NO() { var t = Console.ReadLine();
                var d = new System.Collections.Generic.Dictionary<string, string>();
                try { d.TryGetValue("key", out t); } catch (Exception e) { Process.Start(e.Message); } }
            static void OutBesideArgument_YES() { var t = Console.ReadLine()!; string s;
                try { Mixed(t, out s); } catch (Exception e) { Process.Start(e.Message); } }
            static void RefArgument_YES() { var t = Console.ReadLine()!;
                try { Check(ref t); } catch (Exception e) { Process.Start(e.Message); } }
            static void WrapOut(ref string s) {
                try { Refill(out s); } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryOut_NO() { var t = Console.ReadLine()!; WrapOut(ref t); }

            // [Out] on a parameter passed by value does not keep the callee from reading it.
            static void Inspect([System.Runtime.InteropServices.Out] string[] names) {
                throw new ArgumentException(names[0]); }
            static void OutAttributeByValue_YES() { var names = Console.ReadLine()!.Split(','); try { Inspect(names);
                } catch (Exception e) { Process.Start(e.Message); } }

            // `out` is read from the definition, also of a method on a generic type of this assembly.
            static void OutOfGenericType_NO() { var t = Console.ReadLine()!; try { new Box<string>().Fill(out t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void RefOfGenericType_YES() { var t = Console.ReadLine()!; try { new Box<string>().Read(ref t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void GenericMethodOfGenericType_NO() { var t = Console.ReadLine()!;
                try { new Box<string>().Both(1, out t); } catch (Exception e) { Process.Start(e.Message); } }
            static void GenericMethodRefOfGenericType_YES() { var t = Console.ReadLine()!;
                try { new Box<string>().Peek(1, ref t); } catch (Exception e) { Process.Start(e.Message); } }
            static void OutOfNestedGenericType_NO() { var t = Console.ReadLine()!;
                try { Box<string>.Inner<long>.Clear(out t); } catch (Exception e) { Process.Start(e.Message); } }
            static void ArrayOutOfGenericType_NO() { var t = Console.ReadLine()!.Split(',');
                try { new Box<string[]>().Fill(out t); } catch (Exception e) { Process.Start(e.Message); } }
            static void SameNameElsewhere_YES() { var t = Console.ReadLine()!;
                try { new Elsewhere.Box<string>().Fill(ref t); } catch (Exception e) { Process.Start(e.Message); } }
            static void SameNameNested_YES() { var t = Console.ReadLine()!;
                try { new Holder.Box<string>().Fill(ref t); } catch (Exception e) { Process.Start(e.Message); } }

            // A summary reads a parameter through its reference.
            static void WrapRef(ref string s) { try { Lookup(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryRef_YES() { var t = Console.ReadLine()!; WrapRef(ref t); }
            static void WrapIn(in string s) { try { Lookup(s); } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryIn_YES() { var t = Console.ReadLine()!; WrapIn(in t); }
            static void WrapRefBranch(ref bool b) {
                try { if (b) Environment.ExitCode = 1; } catch (Exception e) { Process.Start(e.Message); } }
            static void SummaryRefBranch_NO() { var t = Console.ReadLine() == "on"; WrapRefBranch(ref t); }
        }

        public class Box<T>
        {
            public void Fill(out T value) { value = default!; }
            public void Read(ref T value) { throw new InvalidOperationException(value!.ToString()); }
            public void Both<U>(U other, out T value) { value = default!; }
            public void Peek<U>(U other, ref T value) { throw new InvalidOperationException(value!.ToString()); }
            public class Inner<U> { public static void Clear(out T value) { value = default!; } }
        }

        public static class Holder
        {
            public class Box<T> { public void Fill(ref T value) {
                throw new InvalidOperationException(value!.ToString()); } }
        }

        public static class Guard
        {
            public static void Equals(string s) { throw new InvalidOperationException(s); }
        }

        namespace Elsewhere
        {
            public class Box<T> { public void Fill(ref T value) {
                throw new InvalidOperationException(value!.ToString()); } }
        }
        """;

    private const string FunctionPointerSource = """
        using System;
        using System.Diagnostics;

        public static unsafe class Program
        {
            public static void Main() { }

            static void Lookup(string s) { throw new InvalidOperationException(s); }

            static void Pointer_YES() { var t = Console.ReadLine(); delegate*<string, void> f = &Lookup; try { f(t!); } catch (Exception e) { Process.Start(e.Message); } }
            static void PointerWithConstant_NO() { var t = Console.ReadLine(); delegate*<string, void> f = &Lookup; try { f("c"); } catch (Exception e) { Process.Start(e.Message); } }
        }
        """;

    private const string IssueSource = """
        using System;
        using System.Diagnostics;

        class Program
        {
            static void Main(string[] args)
            {
                var lit = args[0] == "on";
                try
                {
                    if (lit)
                    {
                        Environment.ExitCode = 1;
                    }
                }
                catch (Exception e)
                {
                    Process.Start(e.Message);
                }
            }
        }
        """;

    private const string LookupSource = """
        using System;
        using System.Diagnostics;

        class Program
        {
            static void Lookup(string s) { throw new InvalidOperationException(s); }

            static void Main(string[] args)
            {
                try
                {
                    Lookup(args[0]);
                }
                catch (Exception ex)
                {
                    Process.Start(ex.Message);
                }
            }
        }
        """;

    private const string ControllerSource = """
        using System;
        using Microsoft.AspNetCore.Mvc;

        public static class Program { public static void Main() { } }
        public enum Color { Red }
        public struct Money { public override string ToString() => throw new Exception("money"); }

        [ApiController, Route("orders")]
        public class OrdersController : ControllerBase
        {
            [HttpGet("a")] public void GuidText_NO(Guid id) { try { var a = $"order {id}"; var b = "order " + id;
                } catch (Exception e) { System.Diagnostics.Process.Start(e.Message); } }
            [HttpGet("b")] public void DateText_NO(DateTime id) { try { var a = $"order {id}"; var b = "order " + id;
                } catch (Exception e) { System.Diagnostics.Process.Start(e.Message); } }
            [HttpGet("c")] public void EnumText_NO(Color id) { try { var a = $"order {id}"; var b = "order " + id;
                } catch (Exception e) { System.Diagnostics.Process.Start(e.Message); } }
            [HttpGet("d")] public void DayText_NO(DayOfWeek id) { try { var a = $"order {id}"; var b = "order " + id;
                } catch (Exception e) { System.Diagnostics.Process.Start(e.Message); } }
            [HttpGet("e")] public void NullableText_NO(int? id) { try { var a = $"order {id}"; var b = "order " + id;
                } catch (Exception e) { System.Diagnostics.Process.Start(e.Message); } }
            [HttpGet("f")] public void StructText_YES(Money id) { try { var a = "order " + id;
                } catch (Exception e) { System.Diagnostics.Process.Start(e.Message); } }
            [HttpGet("g")] public void ObjectText_YES(object id) { try { var a = $"order {id}";
                } catch (Exception e) { System.Diagnostics.Process.Start(e.Message); } }
        }

        namespace Microsoft.AspNetCore.Mvc
        {
            public abstract class ControllerBase { }
            public sealed class ApiControllerAttribute : Attribute { }
            public sealed class RouteAttribute : Attribute { public RouteAttribute(string template) { } }
            public sealed class HttpGetAttribute : Attribute { public HttpGetAttribute(string template) { } }
        }
        """;

    private static readonly ConcurrentDictionary<(OptimizationLevel, string), Lazy<DataFlowResult>> Results = new();

    private static DataFlowResult Analyze(OptimizationLevel optimization, string source, bool unsafeCode = false) =>
        Results.GetOrAdd((optimization, source), _ => new Lazy<DataFlowResult>(() =>
        {
            using var tree = new TempTree("issue186");
            var dll = Emit(tree, optimization, source, unsafeCode);
            return DataFlowAnalyzer.Analyze(dll);
        })).Value;

    private static string Emit(TempTree tree, OptimizationLevel optimization, string source, bool unsafeCode = false)
    {
        var document = Path.Combine(tree.Root, "Program.cs");
        var dll = Path.Combine(tree.Root, "App.dll");
        if (optimization == OptimizationLevel.Release)
        {
            return unsafeCode
                ? EmitFixture.EmitApplicationWithUnsafeCode(dll, "App", (document, source))
                : EmitFixture.EmitApplication(dll, "App", (document, source));
        }

        return unsafeCode
            ? EmitFixture.EmitWithUnsafeCode(tree.Root, "App", source, document)
            : EmitFixture.Emit(tree.Root, "App", source, document);
    }

    /// <summary>The fixture methods a slice starts in; an async method's source sits in its state machine's type.</summary>
    private static HashSet<string> SourceMethods(DataFlowResult result)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, node => node, StringComparer.Ordinal);
        return result.Slices
            .Select(slice => nodes[slice.SourceId])
            .Select(node => node.MethodName == "MoveNext" ? node.ClassName!.Split('<', '>')[1] : node.MethodName!)
            .ToHashSet(StringComparer.Ordinal);
    }

    public static TheoryData<OptimizationLevel, string> Cases(string source)
    {
        var data = new TheoryData<OptimizationLevel, string>();
        var names = System.Text.RegularExpressions.Regex.Matches(source, @"\b(\w+_(YES|NO))\(")
            .Select(match => match.Groups[1].Value).Distinct().ToList();
        foreach (var optimization in new[] { OptimizationLevel.Debug, OptimizationLevel.Release })
        {
            foreach (var name in names)
            {
                data.Add(optimization, name);
            }
        }

        return data;
    }

    public static TheoryData<OptimizationLevel, string> ExceptionCases => Cases(Source);

    public static TheoryData<OptimizationLevel, string> FunctionPointerCases => Cases(FunctionPointerSource);

    [Theory]
    [MemberData(nameof(ExceptionCases))]
    public void DataFlows_ExceptionRegions_ReportWhatCanArrive(OptimizationLevel optimization, string method) =>
        AssertCase(Analyze(optimization, Source), method);

    [Theory]
    [MemberData(nameof(FunctionPointerCases))]
    public void DataFlows_FunctionPointerCall_HandsItsArgumentsToTheHandler(OptimizationLevel optimization, string method) =>
        AssertCase(Analyze(optimization, FunctionPointerSource, unsafeCode: true), method);

    private static void AssertCase(DataFlowResult result, string method)
    {
        var found = SourceMethods(result).Contains(method);
        Assert.True(found == method.EndsWith("_YES", StringComparison.Ordinal), found ? $"{method} has a slice and owes none." : $"{method} owes a slice.");
    }

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_IssueProgram_BranchInTryReachesNoCatchVariable(OptimizationLevel optimization) =>
        Assert.Empty(Analyze(optimization, IssueSource).Slices);

    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_VoidCallThatThrows_HandsItsArgumentToTheCatchVariable(OptimizationLevel optimization) =>
        Assert.Contains(Analyze(optimization, LookupSource).Slices, slice => slice.SourceCategory == "cli" && slice.SinkCategory == "command");

    // Only the definition of a method says that a parameter is `out`. It is looked up in the calling
    // assembly and the framework; a library beside the application may read the old value, as
    // Visual Basic allows, so that argument is still handed over.
    [Fact]
    public void DataFlows_OutArgumentOfALibrary_IsHandedToTheCatchVariable()
    {
        const string library =
            "namespace Lib { public static class Filler { public static void Fill(out string s) { s = \"x\"; } } }";
        const string source = """
            using System;
            using System.Diagnostics;

            public static class Program
            {
                public static void Main()
                {
                    var t = Console.ReadLine()!;
                    try { Lib.Filler.Fill(out t); }
                    catch (Exception e) { Process.Start(e.Message); }
                }
            }
            """;
        using var tree = new TempTree("issue186-library");
        var lib = EmitFixture.Emit(tree.Root, "Lib", library, Path.Combine(tree.Root, "Lib.cs"));
        var dll = EmitFixture.Emit(tree.Root, "App", source, Path.Combine(tree.Root, "Program.cs"), lib);

        Assert.Single(DataFlowAnalyzer.Analyze(dll).Slices);
    }

    public static TheoryData<OptimizationLevel, string> ControllerCases => Cases(ControllerSource);

    [Theory]
    [MemberData(nameof(ControllerCases))]
    public void DataFlows_ActionParameter_HandsOverWhatItsTextCanRaise(OptimizationLevel optimization, string method) =>
        AssertCase(Analyze(optimization, ControllerSource), method);

    // Visual Basic writes [Out] as an attribute on ByRef or ByVal parameters.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_VisualBasicOutByValue_IsHandedToTheCatchVariable(bool build)
    {
        const string source = """
            Imports System
            Imports System.Diagnostics
            Imports System.Runtime.InteropServices

            Public Module Program
                Public Sub Main()
                End Sub

                Sub Inspect(<Out> name As String)
                    Throw New ArgumentException(name)
                End Sub

                Sub Caller()
                    Dim name = Console.ReadLine()
                    Try
                        Inspect(name)
                    Catch e As Exception
                        Process.Start(e.Message)
                    End Try
                End Sub
            End Module
            """;
        using var tree = new TempTree("issue186-vb-out");
        var dll = Path.Combine(tree.Root, "App.dll");
        if (build) EmitFixture.EmitApplicationVisualBasic(dll, "App", ("Program.vb", source));
        else File.WriteAllText(Path.Combine(tree.Root, "Program.vb"), source);

        Assert.Single(DataFlowAnalyzer.Analyze(tree.Root, null).Slices);
    }

    // A parameter name outside the string heap must cost only itself: the flow through a caller of
    // the damaged method stays, as does the one through a caller of the method beside it, and the
    // damaged method's `out` parameter is still known to be one.
    [Fact]
    public void DataFlows_UnreadableParameterName_LeavesItsCallersAnalyzed()
    {
        const string source = """
            using System;
            using System.Diagnostics;

            public static class Program
            {
                public static void Main() { }
                static void Damaged(string damaged) { throw new InvalidOperationException(damaged); }
                static void Good(string good) { throw new InvalidOperationException(good); }
                static void Filled(out string filled) { filled = "x"; }
                static void CallsDamaged_YES() { var t = Console.ReadLine()!; try { Damaged(t);
                    } catch (Exception e) { Process.Start(e.Message); } }
                static void CallsGood_YES() { var t = Console.ReadLine()!; try { Good(t);
                    } catch (Exception e) { Process.Start(e.Message); } }
                static void CallsFilled_NO() { var t = Console.ReadLine()!; try { Filled(out t);
                    } catch (Exception e) { Process.Start(e.Message); } }
            }
            """;
        using var tree = new TempTree("issue186-name");
        var dll = EmitFixture.Emit(tree.Root, "App", source, Path.Combine(tree.Root, "Program.cs"));
        DamageParameterNames(dll, "damaged", "filled");

        var result = DataFlowAnalyzer.Analyze(dll);

        AssertCase(result, "CallsDamaged_YES");
        AssertCase(result, "CallsGood_YES");
        AssertCase(result, "CallsFilled_NO");
        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Contains("Calls", StringComparison.Ordinal));
    }

    /// <summary>Points the name of each listed parameter past the end of the string heap.</summary>
    private static void DamageParameterNames(string dll, params string[] names)
    {
        var bytes = File.ReadAllBytes(dll);
        var offsets = new List<(int Offset, int Size)>();
        using (var peReader = new PEReader(new MemoryStream(bytes)))
        {
            var reader = peReader.GetMetadataReader();
            var table = peReader.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.Param);
            var rowSize = reader.GetTableRowSize(TableIndex.Param);
            var parameters = reader.MethodDefinitions
                .SelectMany(method => reader.GetMethodDefinition(method).GetParameters());
            foreach (var handle in parameters)
            {
                if (!names.Contains(reader.GetString(reader.GetParameter(handle).Name))) continue;
                // A row is its flags, its sequence number and the index of its name.
                offsets.Add((table + (MetadataTokens.GetRowNumber(handle) - 1) * rowSize + 4, rowSize - 4));
            }
        }

        Assert.Equal(names.Length, offsets.Count);
        foreach (var (offset, size) in offsets)
        {
            for (var i = 0; i < size; i++) bytes[offset + i] = 0xFF;
        }

        File.WriteAllBytes(dll, bytes);
    }

    // Inspected assemblies are untrusted: exception clauses whose offsets overlap, miss an
    // instruction boundary, run past the body or nest into each other must end the pass as any
    // other body does. Every clause field of every method is rewritten with each of the values in
    // turn, from a fixed seed, and the report is written each time.
    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_MalformedExceptionRegions_EndWithAReport(OptimizationLevel optimization)
    {
        using var tree = new TempTree("issue186");
        var dll = Emit(tree, optimization, Source);
        var original = File.ReadAllBytes(dll);
        var clauses = ExceptionClauses(original);
        Assert.NotEmpty(clauses);

        var random = new Random(186);
        for (var round = 0; round < 12; round++)
        {
            var bytes = (byte[])original.Clone();
            foreach (var (offset, fat) in clauses)
            {
                // Flags, try offset, try length, handler offset, handler length, class token or
                // filter offset: 2/2/1/2/1/4 bytes in a small clause, 4 each in a fat one.
                (int Offset, int Size)[] fields = fat
                    ? [(0, 4), (4, 4), (8, 4), (12, 4), (16, 4), (20, 4)]
                    : [(0, 2), (2, 2), (4, 1), (5, 2), (7, 1), (8, 4)];
                for (var field = 0; field < fields.Length; field++)
                {
                    if (random.Next(3) != 0) continue;
                    var value = field == 0 ? new[] { 0, 1, 2, 4 }[random.Next(4)] : random.Next(8) == 0 ? int.MaxValue : random.Next(0, 80);
                    for (var i = 0; i < fields[field].Size; i++)
                    {
                        bytes[offset + fields[field].Offset + i] = (byte)(value >> (8 * i));
                    }
                }
            }

            File.WriteAllBytes(dll, bytes);
            var result = DataFlowAnalyzer.Analyze(dll);
            Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.StartsWith("Could not analyze IL body", StringComparison.Ordinal));
        }
    }

    /// <summary>The file offset of every exception clause of every method body, and whether it is a fat one (ECMA-335 II.25.4.5).</summary>
    private static List<(int Offset, bool Fat)> ExceptionClauses(byte[] image)
    {
        var clauses = new List<(int, bool)>();
        using var peReader = new PEReader(new MemoryStream(image));
        var reader = peReader.GetMetadataReader();
        foreach (var handle in reader.MethodDefinitions)
        {
            var address = reader.GetMethodDefinition(handle).RelativeVirtualAddress;
            if (address == 0) continue;
            var section = peReader.PEHeaders.SectionHeaders.First(header => address >= header.VirtualAddress && address < header.VirtualAddress + header.VirtualSize);
            var start = address - section.VirtualAddress + section.PointerToRawData;
            // A fat header (low bits 3) with the more-sections flag (8).
            if ((image[start] & 0x3) != 0x3 || (image[start] & 0x8) == 0) continue;
            var headerSize = (image[start + 1] >> 4) * 4;
            var codeSize = BitConverter.ToInt32(image, start + 4);
            var table = (start + headerSize + codeSize + 3) & ~3;
            var fat = (image[table] & 0x40) != 0;
            var dataSize = fat ? image[table + 1] | image[table + 2] << 8 | image[table + 3] << 16 : image[table + 1];
            var clauseSize = fat ? 24 : 12;
            for (var i = 0; i < (dataSize - 4) / clauseSize; i++)
            {
                clauses.Add((table + 4 + i * clauseSize, fat));
            }
        }

        return clauses;
    }
}
