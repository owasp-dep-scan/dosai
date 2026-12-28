using System.Reflection;
using System.Reflection.Emit;
using Depscan.DataFlow;
using Depscan;
using Xunit;

namespace Dosai.Tests;

// A method with more states than the IL pass's budget is finished with the states of different paths
// joined where the paths meet. Its flows stay, and a value that every path overwrites stays clean.
public sealed class StateBudgetJoinTests
{
    // Independent branches that each may or may not read through the reference: exponentially
    // many states for the summary.
    private static string ReferenceReads(int count) =>
        string.Concat(Enumerable.Range(0, count).Select(index => $"var p{index} = 0;\n")) +
        string.Concat(Enumerable.Range(0, count).Select(index => $"if (Flag({index})) p{index} = position;\n")) +
        "Console.WriteLine(0" + string.Concat(Enumerable.Range(0, count).Select(index => $" + p{index}")) + ");";

    // The same for the body: each branch may or may not copy the tainted value.
    private static string Copies(int count) => string.Concat(Enumerable.Range(0, count).Select(index =>
        $"string v{index} = \"\"; if (Flag({index})) v{index} = t; Use(v{index});\n"));

    private static string Program(string methods) => $$"""
        using System;
        using System.Diagnostics;

        public static class Program
        {
            public static void Main() { }
            static bool Flag(int n) => Environment.ProcessorCount > n;
            static void Use(string s) { }

        {{methods}}
        }
        """;

    [Theory]
    [InlineData(4)]
    [InlineData(60)]
    [InlineData(120)]
    public void DataFlows_ManyReferenceReads_KeepsTheFlowOfAnotherParameter(int branches)
    {
        var result = Analyze(Program($$"""
                static void Many(string command, ref int position)
                {
                    {{ReferenceReads(branches)}}
                    Process.Start(command);
                }

                static void Caller() { var i = 0; Many(Console.ReadLine(), ref i); }
            """));

        Assert.Contains("Caller", SourceMethods(result));
        Assert.DoesNotContain(result.Diagnostics, IsBudgetDiagnostic);
    }

    [Fact]
    public void DataFlows_BodyOverTheStateBudget_IsFinishedWithItsHandlersAndOverwrites()
    {
        var copies = Copies(16);
        var result = Analyze(Program($$"""
                static void Kept()
                {
                    var t = Console.ReadLine();
                    {{copies}}
                    var command = t;
                    if (Flag(1)) command = "ls";
                    Process.Start(command);
                }

                static void Replaced()
                {
                    var t = Console.ReadLine();
                    {{copies}}
                    var command = t;
                    if (Flag(1)) command = "ls"; else command = "cd";
                    Process.Start(command);
                }

                static void Caught()
                {
                    var t = Console.ReadLine();
                    {{copies}}
                    try { try { throw new InvalidOperationException(t); } finally { Use("x"); } }
                    catch (Exception e) { Process.Start(e.Message); }
                }
            """));

        Assert.Equal(["Caught", "Kept"], SourceMethods(result));
        Assert.DoesNotContain(result.Diagnostics, IsBudgetDiagnostic);
    }

    [Theory]
    [InlineData("Action<string> d = Run; if (Flag(4096)) d = Use; d(t);")]
    [InlineData("var a = \"\"; var b = \"\"; ref var r = ref (Flag(4096) ? ref a : ref b); r = t; Process.Start(b);")]
    [InlineData("var a = t; var box = new Box(); ref var r = ref a; if (Flag(0)) r = ref box.Text; r = \"ls\"; " +
                "Process.Start(a);")]
    [InlineData("Action<string> d = Use; if (Flag(0)) d = Run; d(t);")]
    [InlineData("var a = \"\"; var b = \"\"; ref var r = ref (Flag(0) ? ref a : ref b); r = t; Process.Start(a);")]
    public void DataFlows_PlacesThatDifferOverTheStateBudget_AreKeptApart(string body)
    {
        var result = Analyze(Program($$"""
                class Box { public string Text = ""; }
                static void Run(string s) { Process.Start(s); }

                static void Choose()
                {
                    var t = Console.ReadLine();
                    {{Copies(16)}}
                    {{body}}
                }
            """));

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        Assert.Contains(result.Slices, slice => nodes[slice.SinkId].MethodName == "Choose");
        Assert.DoesNotContain(result.Diagnostics, IsBudgetDiagnostic);
    }

    [Fact]
    public void DataFlows_JoinedRunOverItsWorkLimit_SaysItIsIncomplete()
    {
        var copies = string.Concat(Enumerable.Range(0, 1000).Select(index => $"var v{index} = \"\";\n")) +
            "while (Flag(0)) {\n" +
            string.Concat(Enumerable.Range(0, 999).Select(index => $"if (Flag({index})) v{index} = v{index + 1};\n")) +
            "v999 = Console.ReadLine(); }\nProcess.Start(v0);";

        var result = Analyze(Program($$"""
                static void Large()
                {
                    {{copies}}
                }
            """));

        Assert.Contains(result.Diagnostics, diagnostic =>
            diagnostic.Contains("joined-run limit", StringComparison.Ordinal) &&
            diagnostic.Contains("incomplete", StringComparison.Ordinal));
    }

    [Fact]
    public void DataFlows_LoopThatPushesOnEveryPass_Ends()
    {
        using var tree = new TempTree("il-stack-depth");
        var dll = Path.Combine(tree.Root, "Broken.dll");
        // The loop leaves one more value on the stack each time round.
        EmitMethod(dll, [typeof(string), typeof(bool)], il =>
        {
            var again = il.DefineLabel();
            il.MarkLabel(again);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, again);
            il.Emit(OpCodes.Ret);
        });

        var result = DataFlowAnalyzer.Analyze(dll);

        Assert.DoesNotContain(result.Diagnostics, IsBudgetDiagnostic);
    }

    [Fact]
    public void DataFlows_LoopThatConvertsItsOwnResult_Ends()
    {
        using var tree = new TempTree("il-conversion-loop");
        var dll = Path.Combine(tree.Root, "Broken.dll");
        // The value written through the reference comes from the conversion, which reads itself.
        EmitMethod(dll, [typeof(long).MakeByRefType(), typeof(bool)], il =>
        {
            var again = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldc_I4_0);
            il.MarkLabel(again);
            il.Emit(OpCodes.Conv_I8);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Brtrue, again);
            il.Emit(OpCodes.Stind_I8);
            il.Emit(OpCodes.Ret);
        });

        var result = DataFlowAnalyzer.Analyze(dll);

        Assert.Empty(result.Slices);
    }

    /// <summary>Writes a dll whose only method has the given IL, which a compiler need not produce.</summary>
    private static void EmitMethod(string path, Type[] parameters, Action<ILGenerator> body)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName("Broken"), typeof(object).Assembly);
        var type = assembly.DefineDynamicModule("Broken").DefineType("Loop", TypeAttributes.Public);
        var method = type.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void),
            parameters);
        body(method.GetILGenerator());
        type.CreateType();
        assembly.Save(path);
    }

    private static DataFlowResult Analyze(string source)
    {
        using var tree = new TempTree("il-state-join");
        var dll = Path.Combine(tree.Root, "App.dll");
        EmitFixture.EmitApplication(dll, "App", ("Program.cs", source));
        return DataFlowAnalyzer.Analyze(dll);
    }

    private static string[] SourceMethods(DataFlowResult result)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices.Select(slice => nodes[slice.SourceId].MethodName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsBudgetDiagnostic(string diagnostic) =>
        diagnostic.Contains("state budget", StringComparison.Ordinal) ||
        diagnostic.Contains("joined-run limit", StringComparison.Ordinal);
}
