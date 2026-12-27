using Depscan.DataFlow;
using Depscan.References;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using System.Text;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #158: a flow through a package's async or iterator method lost its body. The
///     compiler puts the body in the state machine the stub's attribute names, and nothing in
///     the assembly names MoveNext, so the reachable-mode reach walk stopped at the stub. The
///     tests hold every form the variant fixture sweeps, in a Debug and a Release package
///     build (class against struct state machines), against the sink set of each single-variant
///     application: the forms the report lists as lost must keep their flow under
///     <c>reachable</c>, and no application may pick up another variant's sink through a field
///     key that names a nested type by its own name alone.
/// </summary>
public sealed class Issue158StateMachineFlowTests
{
    private const string PackageSource = """
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Runtime.CompilerServices;
        using System.Threading.Tasks;
        namespace ReproVariants;

        public static class SyncBaseline { public static void Run(string p) { Process.Start(p); } }
        public static class AsyncTaskV { public static async Task RunAsync(string p) { await Task.Yield(); Process.Start(p); } }
        public static class AsyncTaskTV { public static async Task<int> RunAsync(string p) { await Task.Yield(); Process.Start(p); return 1; } }
        public static class AsyncValueTaskV { public static async ValueTask RunAsync(string p) { await Task.Yield(); Process.Start(p); } }
        public static class AsyncVoidV { public static async void Run(string p) { await Task.Yield(); Process.Start(p); } }
        public static class AsyncNoAwaitV { public static async Task RunAsync(string p) { Process.Start(p); } }
        public static class AsyncIterV
        {
            public static async IAsyncEnumerable<string> ItemsAsync(string p) { await Task.Yield(); Process.Start(p); yield return p; }
        }
        public static class SyncIterV
        {
            public static IEnumerable<string> Items(string p) { Process.Start(p); yield return p; }
        }
        public static class AsyncLambdaV
        {
            public static Task RunAsync(string p) { Func<string, Task> f = async s => { await Task.Yield(); Process.Start(s); }; return f(p); }
        }
        public static class AsyncLocalFuncV
        {
            public static Task RunAsync(string p) { return Local(p); static async Task Local(string s) { await Task.Yield(); Process.Start(s); } }
        }
        public static class TaskRunAsyncLambdaV
        {
            public static Task RunAsync(string p) => Task.Run(async () => { await Task.Yield(); Process.Start(p); });
        }
        public static class TaskRunInsideAsyncV
        {
            public static async Task RunAsync(string p) { await Task.Run(async () => { await Task.Yield(); Process.Start(p); }); }
        }
        public class GenericOuter<T>
        {
            public static async Task<U> RunAsync<U>(string p, U u) { await Task.Yield(); Process.Start(p); return u; }
        }
        public static class AsyncChainV
        {
            public static async Task RunAsync(string p) { await Task.Yield(); await Inner(p); }
            private static async Task Inner(string s) { await Task.Yield(); Process.Start(s); }
        }
        public static class ClosureDelegateV
        {
            public static Action Make(string p) => () => Process.Start(p);
        }
        public static class CallbackV
        {
            public static void Register(string p) { AppDomain.CurrentDomain.ProcessExit += (s, e) => Process.Start(p); }
        }
        """;

    /// <summary>One application per variant, as the fixture's cases.txt gives them, with the sinks the flow reaches.</summary>
    public static TheoryData<OptimizationLevel, string, string, string[]> FlowCases() => new()
    {
        // Lost under reachable on main (issue #158's report): the stub's body is a state machine.
        { OptimizationLevel.Release, "async-task", "await AsyncTaskV.RunAsync(t);", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "async-task", "await AsyncTaskV.RunAsync(t);", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Release, "async-task-t", "Console.WriteLine(await AsyncTaskTV.RunAsync(t));", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "async-task-t", "Console.WriteLine(await AsyncTaskTV.RunAsync(t));", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Release, "async-valuetask", "await AsyncValueTaskV.RunAsync(t);", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "async-valuetask", "await AsyncValueTaskV.RunAsync(t);", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Release, "async-void", "AsyncVoidV.Run(t); await Task.Delay(100);", ["<Run>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "async-void", "AsyncVoidV.Run(t); await Task.Delay(100);", ["<Run>d__0.MoveNext"] },
        { OptimizationLevel.Release, "async-noawait", "await AsyncNoAwaitV.RunAsync(t);", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "async-noawait", "await AsyncNoAwaitV.RunAsync(t);", ["<RunAsync>d__0.MoveNext"] },
        { OptimizationLevel.Release, "async-localfunc", "await AsyncLocalFuncV.RunAsync(t);", ["<<RunAsync>g__Local|0_0>d.MoveNext"] },
        { OptimizationLevel.Debug, "async-localfunc", "await AsyncLocalFuncV.RunAsync(t);", ["<<RunAsync>g__Local|0_0>d.MoveNext"] },
        { OptimizationLevel.Release, "taskrun-async-lambda", "await TaskRunAsyncLambdaV.RunAsync(t);", ["<<RunAsync>b__0>d.MoveNext"] },
        { OptimizationLevel.Debug, "taskrun-async-lambda", "await TaskRunAsyncLambdaV.RunAsync(t);", ["<<RunAsync>b__0>d.MoveNext"] },
        { OptimizationLevel.Release, "taskrun-inside-async", "await TaskRunInsideAsyncV.RunAsync(t);", ["<<RunAsync>b__0>d.MoveNext"] },
        { OptimizationLevel.Debug, "taskrun-inside-async", "await TaskRunInsideAsyncV.RunAsync(t);", ["<<RunAsync>b__0>d.MoveNext"] },
        { OptimizationLevel.Release, "async-chain", "await AsyncChainV.RunAsync(t);", ["<Inner>d__1.MoveNext"] },
        { OptimizationLevel.Debug, "async-chain", "await AsyncChainV.RunAsync(t);", ["<Inner>d__1.MoveNext"] },
        { OptimizationLevel.Release, "sync-iter-count", "Console.WriteLine(SyncIterV.Items(t).Count());", ["<Items>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "sync-iter-count", "Console.WriteLine(SyncIterV.Items(t).Count());", ["<Items>d__0.MoveNext"] },
        { OptimizationLevel.Release, "sync-iter-tolist", "Console.WriteLine(SyncIterV.Items(t).ToList().Count);", ["<Items>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "sync-iter-tolist", "Console.WriteLine(SyncIterV.Items(t).ToList().Count);", ["<Items>d__0.MoveNext"] },
        { OptimizationLevel.Release, "async-iter-tolistasync", "Console.WriteLine((await AsyncIterV.ItemsAsync(t).ToListAsync()).Count);", ["<ItemsAsync>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "async-iter-tolistasync", "Console.WriteLine((await AsyncIterV.ItemsAsync(t).ToListAsync()).Count);", ["<ItemsAsync>d__0.MoveNext"] },

        // A generic async method in a generic class (the machine and its fields are closed over
        // two parameters): the flow was lost in every mode.
        { OptimizationLevel.Release, "generic-nested", "Console.WriteLine(await GenericOuter<int>.RunAsync<string>(t, \"u\"));", ["<RunAsync>d__0`1.MoveNext"] },
        { OptimizationLevel.Debug, "generic-nested", "Console.WriteLine(await GenericOuter<int>.RunAsync<string>(t, \"u\"));", ["<RunAsync>d__0`1.MoveNext"] },

        // A delegate the package builds and invokes itself: the argument of Invoke never
        // reached the ldftn target's parameter.
        { OptimizationLevel.Release, "async-lambda", "await AsyncLambdaV.RunAsync(t);", ["<<RunAsync>b__0_0>d.MoveNext"] },
        { OptimizationLevel.Debug, "async-lambda", "await AsyncLambdaV.RunAsync(t);", ["<<RunAsync>b__0_0>d.MoveNext"] },

        // Controls: the foreach forms the interface dispatch keys already reach must not regress.
        { OptimizationLevel.Release, "sync-iter-foreach", "foreach (var x in SyncIterV.Items(t)) Console.WriteLine(x);", ["<Items>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "sync-iter-foreach", "foreach (var x in SyncIterV.Items(t)) Console.WriteLine(x);", ["<Items>d__0.MoveNext"] },
        { OptimizationLevel.Release, "async-iter-awaitforeach", "await foreach (var x in AsyncIterV.ItemsAsync(t)) Console.WriteLine(x);", ["<ItemsAsync>d__0.MoveNext"] },
        { OptimizationLevel.Debug, "async-iter-awaitforeach", "await foreach (var x in AsyncIterV.ItemsAsync(t)) Console.WriteLine(x);", ["<ItemsAsync>d__0.MoveNext"] },
    };

    [Theory]
    [MemberData(nameof(FlowCases))]
    public void DataFlows_VariantApplication_KeepsItsFlowUnderReachableAndAll(OptimizationLevel optimization, string name, string body, string[] expectedSinks)
    {
        using var fixture = new FlowFixture(optimization, body);
        foreach (var mode in new[] { DependencyFlowMode.Reachable, DependencyFlowMode.All })
        {
            DataFlowResult result;
            using (DependencyFlowScope.Apply(mode))
            {
                result = DataFlowAnalyzer.Analyze(fixture.Output);
            }

            var sinks = SinkLabels(result);
            Assert.True(expectedSinks.Order().SequenceEqual(sinks, StringComparer.Ordinal),
                $"{name} ({optimization}, {mode}): expected [{string.Join(", ", expectedSinks)}], got [{string.Join(", ", sinks)}]");
        }
    }

    /// <summary>
    ///     Two state machines and two display classes of one assembly that share field names:
    ///     a stored field taint must not cross between them (every application above also pins
    ///     its exact sink set, which is where the crossing showed).
    /// </summary>
    [Theory]
    [InlineData(OptimizationLevel.Release)]
    [InlineData(OptimizationLevel.Debug)]
    public void DataFlows_SameNamedFieldsOfDifferentNestedTypes_StayApart(OptimizationLevel optimization)
    {
        const string source = """
            using System;
            using System.Diagnostics;
            using System.Threading.Tasks;
            namespace ReproFields;

            public static class One
            {
                public static async Task RunAsync(string payload) { await Task.Yield(); Process.Start(payload); }
            }

            public static class Two
            {
                private static string? held;
                public static async Task RunAsync(string payload)
                {
                    await Task.Yield();
                    held = payload;
                }
                public static void Release() { if (held is not null) Process.Start(held); }
            }
            """;
        using var fixture = new FlowFixture(optimization, "await Two.RunAsync(t); Two.Release();", source.Replace("ReproFields", "ReproVariants", StringComparison.Ordinal));
        foreach (var mode in new[] { DependencyFlowMode.Reachable, DependencyFlowMode.All })
        {
            DataFlowResult result;
            using (DependencyFlowScope.Apply(mode))
            {
                result = DataFlowAnalyzer.Analyze(fixture.Output);
            }

            // One calls Two, whose Release reads the field Two.RunAsync's machine stored; the
            // sink is Release alone, and One's machine, which shares every machine field name
            // with Two's, must give no slice of its own.
            var sinks = SinkLabels(result);
            Assert.True(sinks.Order().SequenceEqual(["Two.Release"], StringComparer.Ordinal),
                $"fields ({optimization}, {mode}): got [{string.Join(", ", sinks)}]");
        }
    }

    private static List<string> SinkLabels(DataFlowResult result)
    {
        var nodesById = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices
            .Where(slice => nodesById.TryGetValue(slice.SourceId, out var source) && (source.Code ?? string.Empty).Contains("ReadLine", StringComparison.Ordinal))
            .Select(slice => nodesById.TryGetValue(slice.SinkId, out var sink) ? sink : null)
            .Where(sink => sink is not null && sink.Properties.TryGetValue("assembly", out var assembly) && assembly == "Vendor.dll")
            .Select(sink => $"{sink!.ClassName}.{sink.MethodName}")
            .Distinct(StringComparer.Ordinal)
            .Order()
            .ToList();
    }

    /// <summary>A build output with no source beside it: Vendor (a package, per its deps.json) and App.</summary>
    private sealed class FlowFixture : IDisposable
    {
        public FlowFixture(OptimizationLevel optimization, string body, string? packageSource = null)
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-issue158-" + Guid.NewGuid().ToString("N"));
            Output = System.IO.Path.Combine(Path, "out");
            Directory.CreateDirectory(Output);
            File.WriteAllText(System.IO.Path.Combine(Output, "App.deps.json"), """
                {
                  "runtimeTarget": { "name": ".NETCoreApp,Version=v11.0", "signature": "" },
                  "targets": {
                    ".NETCoreApp,Version=v11.0": {
                      "App/1.0.0": { "dependencies": { "Vendor": "1.0.0" }, "runtime": { "App.dll": {} } },
                      "Vendor/1.0.0": { "runtime": { "Vendor.dll": { "assemblyVersion": "1.0.0.0", "fileVersion": "1.0.0.0" } } }
                    }
                  },
                  "libraries": {
                    "App/1.0.0": { "type": "project", "serviceable": false, "sha512": "" },
                    "Vendor/1.0.0": { "type": "package", "serviceable": true, "sha512": "sha512-x", "path": "vendor/1.0.0", "hashPath": "vendor.1.0.0.nupkg.sha512" }
                  }
                }
                """);
            var vendor = Emit(Output, "Vendor", packageSource ?? PackageSource, optimization);
            Emit(Output, "App",
                $$"""
                using System;
                using System.Linq;
                using System.Threading.Tasks;
                using ReproVariants;
                public static class Program
                {
                    public static async Task Main()
                    {
                        var t = Console.ReadLine() ?? "";
                        {{body}}
                    }
                }
                """, OptimizationLevel.Release, vendor);
        }

        public string Path { get; }

        public string Output { get; }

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

        private static string Emit(string outputDirectory, string assemblyName, string source, OptimizationLevel optimization, string? reference = null)
        {
            var metadata = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference).ToList();
            if (reference is not null)
            {
                metadata.Add(MetadataReference.CreateFromFile(reference));
            }

            var compilation = CSharpCompilation.Create(assemblyName,
                [CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: $"{assemblyName}.cs")],
                metadata,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimization, nullableContextOptions: NullableContextOptions.Enable));
            var dllPath = System.IO.Path.Combine(outputDirectory, $"{assemblyName}.dll");
            using (var dll = File.Create(dllPath))
            using (var pdb = File.Create(System.IO.Path.ChangeExtension(dllPath, ".pdb")))
            {
                var emit = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
                Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
            }

            return dllPath;
        }
    }
}
