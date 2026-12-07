using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using Depscan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     The post-merge review of the routing, binding and IL pull request: the defects the
///     review and the reporter found in the IL data-flow pass, each against a fixture built at
///     test time and, where the defect needs one, a byte edit over the emitted assembly (the
///     review's patch programs did the same to the compiled DLLs). The report must survive
///     damaged metadata: an <c>ldftn</c> whose token resolves to no member and a TypeRef whose
///     ResolutionScope names the row itself are both shapes the runtime itself refuses, and
///     neither may take the scan down.
/// </summary>
public sealed class AssemblyDataFlowReviewTests
{
    private const string VendorSource = """
        using System.Diagnostics;
        using System.Threading.Tasks;
        namespace Vendor;
        public static class Runner
        {
            public static async Task<string> RunAsync(string p)
            {
                await Task.Yield();
                Process.Start(p);
                return p;
            }
        }
        """;

    /// <summary>
    ///     The call's <c>ldftn</c> target token is rewritten to a TypeDef token, which resolves
    ///     to no member. The delegate construction then wrapped a null target, and the Invoke
    ///     dereferenced it: the run exited 1 with no report. The method is skipped or its body
    ///     analyzed cleanly, the report is written, and the vendor flow is untouched.
    /// </summary>
    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_UnresolvedLdftnTarget_WritesTheReportAndKeepsOtherFlows(OptimizationLevel optimization)
    {
        using var fixture = new IlFixture();
        var vendor = fixture.Emit("Vendor", VendorSource, OptimizationLevel.Release);
        var app = fixture.Emit("App", """
            using System;
            using System.Threading.Tasks;
            public static class Program
            {
                public static async Task Main()
                {
                    var t = Console.ReadLine() ?? "";
                    var mark = "wrapped:";
                    // A capturing lambda: the delegate is constructed in this method, over an
                    // ldftn the patch below rewrites to a token that resolves to no member.
                    Func<string, string> wrap = s => mark + s.Trim();
                    Console.Write(await Vendor.Runner.RunAsync(wrap(t)));
                }
            }
            """, optimization, vendor);
        IlPatch.PointLdftnAtAnUnresolvableToken(app);
        fixture.AddDepsJson();

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        Assert.Contains("<RunAsync>d__0.MoveNext", VendorSinkLabels(result));
    }

    /// <summary>
    ///     The AsyncStateMachineAttribute TypeRef's ResolutionScope is rewritten to name the row
    ///     itself. The scope walk behind the state-machine member list recursed through it until
    ///     the stack overflowed: dataflows exited with a crash and no report. The walk is
    ///     bounded, the run completes, and the vendor state machine keeps its flow.
    /// </summary>
    [Fact]
    public void DataFlows_SelfScopedTypeReference_BoundedWalkWritesTheReport()
    {
        using var fixture = new IlFixture();
        var vendor = fixture.Emit("Vendor", VendorSource, OptimizationLevel.Release);
        var app = fixture.Emit("App", """
            using System;
            using System.Threading.Tasks;
            public static class Program
            {
                public static async Task Main()
                {
                    var t = Console.ReadLine() ?? "";
                    Console.Write(await Vendor.Runner.RunAsync(t));
                }
            }
            """, OptimizationLevel.Release, vendor);
        // The state-machine member map is built over dependency assemblies, whose reached
        // async stubs carry the attribute; the vendor's own TypeRef row is the poisoned one.
        IlPatch.ScopeTypeReferenceToItself(vendor, "AsyncStateMachineAttribute");
        fixture.AddDepsJson();

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        Assert.Contains("<RunAsync>d__0.MoveNext", VendorSinkLabels(result));
    }

    /// <summary>
    ///     The app was built against a facade that declared <c>Lib.Shell</c>; the file beside it
    ///     now forwards the type to the assembly that implements it. Summaries live under the
    ///     implementing assembly, so the scoped lookup followed the forwarder or lost the flow
    ///     into <c>Echo</c>'s own sink: the summary sink at the call site is the pin.
    /// </summary>
    [Fact]
    public void DataFlows_CallThroughTypeForwarder_KeepsTheCalleeSummary()
    {
        using var fixture = new IlFixture();
        var impl = fixture.Emit("Impl", """
            using System.Diagnostics;
            namespace Lib;
            public class Shell
            {
                public static string Echo(string s)
                {
                    Process.Start(s);
                    return s;
                }
            }
            """, OptimizationLevel.Release);
        // The facade that declares the type is built first and kept aside; the file in the
        // output is the forwarder of the same assembly name.
        var facade1 = fixture.Emit("Facade", """
            using System.Diagnostics;
            namespace Lib;
            public class Shell
            {
                public static string Echo(string s)
                {
                    Process.Start(s);
                    return s;
                }
            }
            """, OptimizationLevel.Release);
        var facade1Impl = System.IO.Path.Combine(fixture.Path, "facade1-impl.dll");
        File.Copy(facade1, facade1Impl, overwrite: true);
        fixture.Emit("Facade", """
            [assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Lib.Shell))]
            """, OptimizationLevel.Release, impl);
        fixture.Emit("App", """
            using System;
            public static class Program
            {
                public static void Main()
                {
                    var input = Console.ReadLine();
                    Console.WriteLine(Lib.Shell.Echo(input));
                }
            }
            """, OptimizationLevel.Release, facade1Impl);
        fixture.AddDepsJson(["Facade", "Impl"]);

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        Assert.Contains("Lib.Shell.Echo(string):string", SummarySinkMethods(result));
    }

    /// <summary>
    ///     The same facade swap for a field: the app stores into <c>Lib.Settings.Template</c>
    ///     through the facade it was built against, and <c>Fire</c> in the implementing assembly
    ///     reads it into <c>Process.Start</c>. The store's key follows the forwarder in the facade
    ///     beside the app (not the app's own metadata, which holds none), so the writer's and the
    ///     reader's keys meet and the sink in <c>Fire</c> is reached.
    /// </summary>
    [Fact]
    public void DataFlows_FieldThroughTypeForwarder_MeetsTheImplementingAssemblysKey()
    {
        const string library = """
            using System.Diagnostics;
            namespace Lib;
            public static class Settings
            {
                public static string Template = "";
                public static void Fire() => Process.Start(Template);
            }
            """;
        using var fixture = new IlFixture();
        var impl = fixture.Emit("Impl", library, OptimizationLevel.Release);
        var facade1 = fixture.Emit("Facade", library, OptimizationLevel.Release);
        var facade1Impl = System.IO.Path.Combine(fixture.Path, "facade1-impl.dll");
        File.Copy(facade1, facade1Impl, overwrite: true);
        fixture.Emit("Facade", """
            [assembly: System.Runtime.CompilerServices.TypeForwardedTo(typeof(Lib.Settings))]
            """, OptimizationLevel.Release, impl);
        fixture.Emit("App", """
            using System;
            public static class Program
            {
                public static void Main()
                {
                    var input = Console.ReadLine() ?? "";
                    Lib.Settings.Template = input;
                    Lib.Settings.Fire();
                }
            }
            """, OptimizationLevel.Release, facade1Impl);
        fixture.AddDepsJson(["Facade", "Impl"]);

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Contains(result.Slices, slice => slice.SinkCategory == "command" &&
                                                nodes[slice.SinkId].MethodName == "Fire" &&
                                                nodes[slice.SinkId].Properties.TryGetValue("assembly", out var assembly) && assembly == "Impl.dll");
    }

    /// <summary>
    ///     A delegate read from a static field (<c>Hook</c>) and one this method built over its
    ///     own <c>ldftn</c> (<c>own</c>) sit in the same body. The summary pass rewrote the
    ///     field delegate's Invoke into a call to <c>Exec</c>, so the field delegate's argument
    ///     was reported as reaching <c>Exec</c>'s sink. Only a receiver the method's own
    ///     delegate construction produced may be rewritten.
    /// </summary>
    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_InvokeThroughAFieldDelegate_IsNotTheMethodsOwnTarget(OptimizationLevel optimization)
    {
        using var fixture = new IlFixture();
        fixture.Emit("Runner", """
            using System;
            using System.Diagnostics;
            public class Runner
            {
                public static Func<string, string> Hook = v => v.ToUpperInvariant();

                public static void Main()
                {
                    var input = Console.ReadLine();
                    Console.WriteLine(Run(input));
                }

                public static string Run(string text)
                {
                    Func<string, string> own = Exec;
                    Keep(own);
                    return Hook(text);
                }

                private static string Exec(string value) => Process.Start(value).ProcessName;
                private static void Keep(object value) { }
            }
            """, optimization);

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        // The field delegate wraps a lambda that never sinks; Exec is never invoked. No
        // interprocedural sink may name Run or Exec, and the WriteLine sink stays.
        Assert.DoesNotContain("Runner.Run(string):string", SummarySinkMethods(result));
        Assert.DoesNotContain("Runner.Exec(string):string", SummarySinkMethods(result));
        var sinks = result.Nodes.Where(node => node.IsSink).Select(node => node.Symbol ?? string.Empty).ToList();
        Assert.Contains("System.Console.WriteLine(string)", sinks);
    }

    /// <summary>
    ///     Two overloads over <c>Tuple&lt;string&gt;</c> and <c>Tuple&lt;object&gt;</c>: the
    ///     object overload is abstract in the base and implemented without a sink in the derived
    ///     class. The open-symbol fallback stripped the generic arguments inside the parameter
    ///     types, so the object-overload call answered with the string overload's summary and
    ///     reported a sink the call cannot reach; with two bodied overloads the winner depended
    ///     on settle order. The exact answer only, and the closed-generic call site
    ///     (<c>Box&lt;int&gt;.Open</c>) keeps meeting its open definition.
    /// </summary>
    [Fact]
    public void DataFlows_OpenSymbolFallback_AnswersTheExactOverloadOnly()
    {
        using var fixture = new IlFixture();
        fixture.Emit("Overloads", """
            using System;
            using System.Diagnostics;
            public abstract class Base
            {
                public string Over(System.Func<string> v) => Process.Start(v.Method.Name + v.Target).ProcessName;
                public string Over2(System.Tuple<string> v) => Process.Start(v.Item1).ProcessName;
                public abstract string Over2(System.Tuple<object> v);
            }
            public class Impl : Base
            {
                public override string Over2(System.Tuple<object> v) => v.ToString();
            }
            public class Box<T>
            {
                public static string Open(string s)
                {
                    Process.Start(s);
                    return s;
                }
            }
            public static class Program
            {
                public static void Main()
                {
                    var input = Console.ReadLine();
                    Console.Write(Call(new Impl(), input));
                    Console.Write(CallStr(new Impl(), input));
                    Console.Write(Box<int>.Open(input));
                }
                static string Call(Base b, string s) => b.Over2(System.Tuple.Create((object)s));
                static string CallStr(Base b, string s) => b.Over2(System.Tuple.Create(s));
            }
            """, OptimizationLevel.Release);

        DataFlowResult first;
        DataFlowResult second;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            first = DataFlowAnalyzer.Analyze(fixture.Output);
        }
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            second = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        // The abstract object overload has no summary; its call site answers with nothing,
        // so Call keeps no sink. The string overload sinks its tuple argument, and that
        // propagation to CallStr's parameter is the one Over2 sink in the report.
        Assert.DoesNotContain(SummarySinkPairs(first), pair => pair.Symbol == "Program.Call(Base,string):string");
        Assert.Contains(("Program.CallStr(Base,string):string", "Program.CallStr(Base,string):string"), SummarySinkPairs(first));
        Assert.Equal(SummarySinkPairs(first), SummarySinkPairs(second));

        // The closed-generic call site still meets the open definition through the open key.
        Assert.Contains(("Box`1<int>.Open(string):string", "Box`1.Open(string):string"), SummarySinkPairs(first));
    }

    /// <summary>
    ///     An Invoke on a delegate this method built must keep the bound receiver: an instance
    ///     target's <c>this</c> is the display class the delegate was built over, and a captured
    ///     variable is a member of that class. The captured taint reaches the lambda body's sink
    ///     through the receiver binding, which the rewrite used to drop along with the delegate
    ///     object itself.
    /// </summary>
    [Fact]
    public void DataFlows_InvokeOnCapturedDelegate_BindsTheBoundReceiver()
    {
        using var fixture = new IlFixture();
        fixture.Emit("Captured", """
            using System;
            using System.Diagnostics;
            public static class Captured
            {
                public static void Run()
                {
                    var input = Console.ReadLine();
                    Func<string> f = () => "x" + Process.Start(input ?? "").ProcessName;
                    Console.WriteLine(f());
                }
            }
            """, OptimizationLevel.Debug);

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        var receiverMemberSinks = result.Slices
            .Select(slice => result.Nodes.FirstOrDefault(node => node.Id == slice.SinkId))
            .Where(node => node is not null && node.Properties.ContainsKey("receiverMember"))
            .Select(node => (Symbol: node.Symbol ?? string.Empty, Member: node.Properties["receiverMember"]))
            .Distinct()
            .Order()
            .ToList();
        Assert.Contains(receiverMemberSinks, pair => pair.Symbol.Contains("<Run>b__0", StringComparison.Ordinal) && pair.Member.Contains("input", StringComparison.Ordinal));
    }

    /// <summary>
    ///     A static method group and a non-capturing lambda compile to a cached delegate
    ///     (<c>ldsfld; dup; brtrue; ...; newobj; dup; stsfld</c>), and <c>Exec</c> comes after
    ///     its callers in metadata, so the first summary round of each caller sees only the
    ///     <c>Console.Write</c> log sink. Each call site from <c>Main</c> also reaches
    ///     <c>Process.Start</c>: the slice takes the highest-severity category its callee
    ///     summary holds, whichever round added it first.
    /// </summary>
    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_CachedDelegateShapes_KeepTheCommandCategory(OptimizationLevel optimization)
    {
        using var fixture = new IlFixture();
        fixture.Emit("W", """
            using System;
            using System.Diagnostics;
            public class Box<T> { public static string Open(string s) { Process.Start(s); return s; } }
            public static class Runner
            {
                public static string S1(string text) { Func<string, string> d = Exec; return d(text); }
                public static string S2(string text) { Func<string, string> d = v => Process.Start(v).ProcessName; return d(text); }
                public static string S3(string text) { var k = text.Length; Func<string, string> d = v => Process.Start(v + k).ProcessName; return d(text); }
                private static string Exec(string value) => Process.Start(value).ProcessName;
            }
            public static class Program
            {
                public static void Main(string[] args) { var input = Console.ReadLine(); A(input); B1(input); B2(input); B3(input); }
                static void A(string s) => Console.Write(Box<int>.Open(s));
                static void B1(string s) => Console.Write(Runner.S1(s));
                static void B2(string s) => Console.Write(Runner.S2(s));
                static void B3(string s) => Console.Write(Runner.S3(s));
            }
            """, optimization);

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        foreach (var caller in new[] { "Program.A(string)", "Program.B1(string)", "Program.B2(string)", "Program.B3(string)" })
        {
            var slices = result.Slices.Where(slice => nodes[slice.SinkId].Symbol == caller).ToList();
            Assert.NotEmpty(slices);
            Assert.All(slices, slice =>
            {
                Assert.Equal("command", slice.SinkCategory);
                Assert.Equal("high", slice.Severity);
            });
        }

        Assert.DoesNotContain(result.WeaknessCandidates, weakness => weakness.SinkCategory == "log");
    }

    /// <summary>
    ///     <c>Box&lt;T&gt;.Open</c> and <c>Box&lt;T1, T2&gt;.Open</c> share a name and a parameter list
    ///     and differ only in their type's arity. The open key keeps the arity marker, so the
    ///     two definitions do not claim one key (which answers nothing), and the closed call
    ///     <c>Box&lt;int&gt;.Open(input)</c> keeps the sink of the one-parameter type.
    /// </summary>
    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_OpenKey_KeepsGenericArity(OptimizationLevel optimization)
    {
        using var fixture = new IlFixture();
        fixture.Emit("V", """
            using System;
            using System.Diagnostics;
            public class Box<T> { public static string Open(string s) { Process.Start(s); return s; } }
            public class Box<T1, T2> { public static string Open(string s) => s; }
            public static class Program
            {
                public static void Main(string[] args) { var input = Console.ReadLine(); A(input); A2(input); }
                static void A(string s) => Console.Write(Box<int>.Open(s));
                static void A2(string s) => Console.Write(Box<int, int>.Open(s));
            }
            """, optimization);

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        // A reaches Process.Start through Box`1.Open; A2's callee only returns its argument.
        var categories = result.MethodSummaries.ToDictionary(summary => summary.Method, summary => summary.SinkCategories, StringComparer.Ordinal);
        Assert.Contains("command", categories["Program.A(string)"]);
        Assert.DoesNotContain("command", categories["Program.A2(string)"]);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Contains(result.Slices, slice => slice.SinkCategory == "command" && nodes[slice.SinkId].Symbol == "Program.A(string)");
    }

    /// <summary>
    ///     The delegate a method built over its own <c>ldftn</c> reaches the Invoke through a
    ///     <c>dup</c>, a cast, or a branch that joins a path holding a field delegate. The
    ///     summary interpreter carries the construction site through each of them and keeps the
    ///     two paths of a join apart, so every shape summarizes the sink in <c>Exec</c>,
    ///     whichever path the worklist visits first.
    /// </summary>
    [Theory]
    [InlineData(OptimizationLevel.Debug)]
    [InlineData(OptimizationLevel.Release)]
    public void DataFlows_OwnDelegateThroughDupCastAndJoin_KeepsTheTargetsSink(OptimizationLevel optimization)
    {
        using var fixture = new IlFixture();
        fixture.Emit("Shapes", """
            using System;
            using System.Diagnostics;
            public static class Runner
            {
                public static Func<string, string> Hook = v => v.ToUpperInvariant();
                public static string ExecFirst(string text, bool c) { Func<string, string> d = Exec; if (c) d = Hook; return d(text); }
                public static string HookFirst(string text, bool c) { Func<string, string> d = Hook; if (c) d = Exec; return d(text); }
                public static string Ternary(string text, bool c) { Func<string, string> d = c ? Hook : Exec; return d(text); }
                public static string Cast(string text) { object o = (Func<string, string>)Exec; return ((Func<string, string>)o)(text); }
                public static string Chained(string text) { Func<string, string> a, b; a = b = Exec; return b(text); }
                private static string Exec(string value) => Process.Start(value).ProcessName;
            }
            """, optimization);

        DataFlowResult result;
        using (DependencyFlowScope.Apply(DependencyFlowMode.Reachable))
        {
            result = DataFlowAnalyzer.Analyze(fixture.Output);
        }

        var sinks = result.MethodSummaries.ToDictionary(summary => summary.Method, summary => summary.SinkParameterIndexes, StringComparer.Ordinal);
        foreach (var method in new[] { "Runner.ExecFirst(string,bool):string", "Runner.HookFirst(string,bool):string", "Runner.Ternary(string,bool):string", "Runner.Cast(string):string", "Runner.Chained(string):string" })
        {
            Assert.True(sinks.TryGetValue(method, out var indexes) && indexes.Contains(0), $"{method} does not sink its text parameter");
        }
    }

    /// <summary>
    ///     A lookup with no declaring assembly falls back to the bare symbol. When two assemblies
    ///     hold a summary of the same symbol, the bare key cannot tell them apart and answers
    ///     nothing, in either insertion order; the scoped lookup still finds each one.
    /// </summary>
    [Fact]
    public void SummaryLookup_SymbolInTwoAssemblies_IsAmbiguousWithoutScope()
    {
        const string symbol = "<>c.<Run>b__0_0(string):string";
        foreach (var order in new[] { new[] { "A", "B" }, new[] { "B", "A" } })
        {
            var lookup = SummaryLookupProbe.Create();
            foreach (var assembly in order)
            {
                lookup.Set($"{assembly}\u001f{symbol}", SummaryLookupProbe.Summary(symbol));
            }

            Assert.False(lookup.TryGetScoped(null, symbol));
            Assert.True(lookup.TryGetScoped("A", symbol));
            Assert.True(lookup.TryGetScoped("B", symbol));
        }

        var single = SummaryLookupProbe.Create();
        single.Set($"A\u001f{symbol}", SummaryLookupProbe.Summary(symbol));
        Assert.True(single.TryGetScoped(null, symbol));
    }

    /// <summary>Reaches the IL pass's private summary lookup, which no public entry point lets a test fill directly.</summary>
    private sealed class SummaryLookupProbe(object lookup)
    {
        private static readonly Type LookupType = typeof(DataFlowAnalyzer).GetNestedType("AssemblySummaryLookup", System.Reflection.BindingFlags.NonPublic)!;
        private static readonly Type SummaryType = typeof(DataFlowAnalyzer).GetNestedType("AssemblyMethodSummary", System.Reflection.BindingFlags.NonPublic)!;

        public static SummaryLookupProbe Create()
        {
            var dictionary = Activator.CreateInstance(typeof(Dictionary<,>).MakeGenericType(typeof(string), SummaryType), StringComparer.Ordinal)!;
            return new SummaryLookupProbe(Activator.CreateInstance(LookupType, dictionary)!);
        }

        public static object Summary(string method) => Activator.CreateInstance(SummaryType, method)!;

        public void Set(string key, object summary) => LookupType.GetMethod("Set")!.Invoke(lookup, [key, summary]);

        public bool TryGetScoped(string? assembly, string symbol) =>
            (bool)LookupType.GetMethod("TryGetScoped")!.Invoke(lookup, [assembly, symbol, false, null])!;
    }

    /// <summary>The sink call sites a report reaches through a callee summary: (call symbol, summarized callee).</summary>
    private static List<(string Symbol, string Summary)> SummarySinkPairs(DataFlowResult result) =>
        result.Slices
            .Select(slice => result.Nodes.FirstOrDefault(node => node.Id == slice.SinkId))
            .Where(node => node is not null && node.Properties.ContainsKey("summaryMethod"))
            .Select(node => (node.Symbol ?? string.Empty, node.Properties["summaryMethod"]))
            .Distinct()
            .Order()
            .ToList();

    private static List<string> SummarySinkMethods(DataFlowResult result) =>
        SummarySinkPairs(result).Select(pair => pair.Summary).Distinct().Order().ToList();

    /// <summary>The vendor assembly's sink members, named the way the issue #158 test names them.</summary>
    private static List<string> VendorSinkLabels(DataFlowResult result) =>
        result.Slices
            .Select(slice => result.Nodes.FirstOrDefault(node => node.Id == slice.SinkId))
            .Where(node => node is not null && node.Properties.TryGetValue("assembly", out var assembly) && assembly == "Vendor.dll")
            .Select(node => $"{node.ClassName}.{node.MethodName}")
            .Distinct()
            .Order()
            .ToList();

    /// <summary>Byte edits over an emitted assembly, the way the review's patch programs prepared their fixtures.</summary>
    private static class IlPatch
    {
        /// <summary>Every <c>ldftn</c> over a compiler-generated method takes a token that resolves to no member.</summary>
        public static void PointLdftnAtAnUnresolvableToken(string path)
        {
            WritePatched(path, bytes =>
            {
                using var pe = new PEReader(new MemoryStream(bytes));
                var reader = pe.GetMetadataReader();
                var patched = false;
                foreach (var methodHandle in reader.MethodDefinitions)
                {
                    var method = reader.GetMethodDefinition(methodHandle);
                    if (method.RelativeVirtualAddress == 0)
                    {
                        continue;
                    }

                    // Load sites of compiler-generated methods: the FE 06 pair is read as an
                    // instruction only where its operand names one, so operand bytes elsewhere
                    // in the body are left alone.
                    var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                    var il = body.GetILReader();
                    var ilBytes = new byte[il.RemainingBytes];
                    for (var index = 0; index < ilBytes.Length; index++)
                    {
                        ilBytes[index] = il.ReadByte();
                    }

                    for (var index = 0; index + 6 <= ilBytes.Length; index++)
                    {
                        if (ilBytes[index] != 0xfe || ilBytes[index + 1] != 0x06)
                        {
                            continue;
                        }

                        var targetToken = BitConverter.ToInt32(ilBytes, index + 2);
                        var targetName = MetadataTokens.EntityHandle(targetToken).Kind switch
                        {
                            HandleKind.MethodDefinition => reader.GetString(reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(targetToken)).Name),
                            HandleKind.MemberReference => reader.GetString(reader.GetMemberReference(MetadataTokens.MemberReferenceHandle(targetToken)).Name),
                            _ => string.Empty
                        };
                        if (!targetName.StartsWith("<", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        // A TypeDef token (row 2: the first type; row 1 is <Module>) names no
                        // member an ldftn can load.
                        ilBytes[index + 2] = 0x02;
                        ilBytes[index + 3] = 0x00;
                        ilBytes[index + 4] = 0x00;
                        ilBytes[index + 5] = 0x02;
                        var bodyOffset = RvaToFileOffset(pe, method.RelativeVirtualAddress);
                        var headerSize = (bytes[bodyOffset] & 3) == 2 ? 1 : 12; // tiny, else fat header
                        var ilOffset = bodyOffset + headerSize + index + 2;
                        Buffer.BlockCopy(ilBytes, index + 2, bytes, ilOffset, 4);
                        patched = true;
                    }
                }

                Assert.True(patched, "no ldftn instruction found to patch");
                return bytes;
            });
        }

        /// <summary>The named TypeRef's ResolutionScope becomes the row itself: a scope cycle.</summary>
        public static void ScopeTypeReferenceToItself(string path, string typeName) =>
            WritePatched(path, bytes =>
            {
                int row = -1;
                int fileOffset;
                using (var pe = new PEReader(new MemoryStream(bytes)))
                {
                    var reader = pe.GetMetadataReader();
                    foreach (var handle in reader.TypeReferences)
                    {
                        var type = reader.GetTypeReference(handle);
                        if (reader.GetString(type.Name) == typeName)
                        {
                            row = MetadataTokens.GetRowNumber(handle);
                        }
                    }

                    Assert.True(row > 0, $"no TypeReference row named {typeName}");
                    // The fixture assemblies hold few rows, so the ResolutionScope coded index
                    // is two bytes wide and sits first in the row.
                    fileOffset = pe.PEHeaders.MetadataStartOffset + reader.GetTableMetadataOffset(TableIndex.TypeRef)
                        + (row - 1) * reader.GetTableRowSize(TableIndex.TypeRef);
                }

                int coded = (row << 2) | 3; // tag 3: a TypeReference handle
                bytes[fileOffset] = (byte)(coded & 0xff);
                bytes[fileOffset + 1] = (byte)(coded >> 8);
                return bytes;
            });

        private static void WritePatched(string path, Func<byte[], byte[]> patch) => File.WriteAllBytes(path, patch(File.ReadAllBytes(path)));

        private static int RvaToFileOffset(PEReader pe, int rva)
        {
            foreach (var section in pe.PEHeaders.SectionHeaders)
            {
                if (rva >= section.VirtualAddress && rva < section.VirtualAddress + section.SizeOfRawData)
                {
                    return rva - section.VirtualAddress + section.PointerToRawData;
                }
            }

            throw new InvalidOperationException($"rva {rva} is in no section");
        }
    }

    /// <summary>A build output with no source beside it, modeled on the issue #158 fixture.</summary>
    private sealed class IlFixture : IDisposable
    {
        public IlFixture()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-assembly-review-" + Guid.NewGuid().ToString("N"));
            Output = System.IO.Path.Combine(Path, "out");
            Directory.CreateDirectory(Output);
        }

        public string Path { get; }

        public string Output { get; }

        /// <summary>The application's own build output, replaced by another file of the same name (a swapped facade).</summary>
        public void ReplaceDll(string dllPath) => File.Copy(dllPath, System.IO.Path.Combine(Output, System.IO.Path.GetFileName(dllPath)), overwrite: true);

        /// <summary>Every other assembly in the output is a dependency of the App project.</summary>
        public void AddDepsJson(params string[] dependencies)
        {
            var names = dependencies.Length > 0 ? dependencies : ["Vendor"];
            var targets = string.Join(",\n", names.Select(name => $$"""
                "{{name}}/1.0.0": { "runtime": { "{{name}}.dll": { "assemblyVersion": "1.0.0.0", "fileVersion": "1.0.0.0" } } }
                """));
            var libraries = string.Join(",\n", names.Select(name => $$"""
                "{{name}}/1.0.0": { "type": "package", "serviceable": true, "sha512": "sha512-x", "path": "{{name.ToLowerInvariant()}}/1.0.0", "hashPath": "{{name.ToLowerInvariant()}}.1.0.0.nupkg.sha512" }
                """));
            File.WriteAllText(System.IO.Path.Combine(Output, "App.deps.json"), $$"""
                {
                  "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0", "signature": "" },
                  "targets": {
                    ".NETCoreApp,Version=v11.0": {
                      "App/1.0.0": { "dependencies": { {{string.Join(", ", names.Select(name => $"\"{name}\": \"1.0.0\""))}} }, "runtime": { "App.dll": {} } },
                      {{targets}}
                    }
                  },
                  "libraries": {
                    "App/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                    {{libraries}}
                  }
                }
                """);
        }

        public string Emit(string assemblyName, string source, OptimizationLevel optimization, params string[] referencePaths)
        {
            var references = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference)
                .Concat(referencePaths.Select(path => MetadataReference.CreateFromFile(path)))
                .ToList();
            var compilation = CSharpCompilation.Create(assemblyName,
                [CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: $"{assemblyName}.cs")],
                references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization, nullableContextOptions: NullableContextOptions.Enable, deterministic: true));
            var dllPath = System.IO.Path.Combine(Output, $"{assemblyName}.dll");
            using (var dll = File.Create(dllPath))
            using (var pdb = File.Create(System.IO.Path.ChangeExtension(dllPath, ".pdb")))
            {
                var emit = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
                Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
            }

            return dllPath;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
