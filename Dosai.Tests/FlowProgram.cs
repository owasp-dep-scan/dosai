using System.Reflection;
using System.Runtime.Loader;
using Depscan.DataFlow;

namespace Dosai.Tests;

/// <summary>
///     A program whose flows are known because it is run. Each entry method, <c>Case1</c> and so on in the class
///     <c>Cases</c>, may read a line from <c>Console</c>, write to it and start a <c>Process</c>, and asks
///     <c>Flag()</c> which way to go. <see cref="Run" /> gives the cases where the line reaches the process on some
///     path. <see cref="Scan(Pass)" /> gives the cases where Dosai reports a flow of the line to any sink, the
///     console included, which the run does not see. A flow goes by the method that reads the line, so a case that
///     reads it in a method of another class gives that method its own name.
/// </summary>
internal sealed class FlowProgram(string members)
{
    public enum Pass { Source, Debug, Release }

    private const int RunsPerCase = 300;

    private const string Usings = "using System;\nusing System.Collections.Generic;\nusing System.Text;";

    private const string Host = """
        using System;
        using System.IO;

        static class Console
        {
            public static string ReadLine() => "TYPED";
            public static void WriteLine(string text) { }
        }

        static class Process
        {
            public static bool Reached;
            public static void Start(string text) => Reached |= text?.Contains("TYPED") == true;
        }

        static partial class Cases
        {
            static Random random = new Random(0);
            static double bias;
            static int fuel;

            // A run ends after some answers, since a loop around `text += text` doubles it every time.
            static bool Flag() => --fuel > 0 && random.NextDouble() < bias;

            static bool Reaches(Action entry, int run)
            {
                (random, bias, fuel) = (new Random(run), 0.2 + run % 7 * 0.1, 24);
                Process.Reached = false;
                try { entry(); } catch (Exception) { }
                return Process.Reached;
            }

            static void Main() { }
        }
        """;

    private const string ScannedFlag = """
        static partial class Cases
        {
            static bool Flag() => System.Environment.TickCount % 2 == 0;
            static void Main() { }
        }
        """;

    private string Cases(string usings) => $"{usings}\nstatic partial class Cases\n{{\n{members}\n}}\n";

    public string[] Run()
    {
        using var tree = new TempTree("flow-program-run");
        var path = EmitFixture.EmitApplication(Path.Combine(tree.Root, "Run.dll"), "Run",
            ("Cases.cs", Cases(Usings)), ("Host.cs", Host));
        var loaded = new AssemblyLoadContext("flow-program", isCollectible: true);
        try
        {
            using var image = new MemoryStream(File.ReadAllBytes(path));
            var cases = loaded.LoadFromStream(image).GetType("Cases")!;
            var methods = cases.GetMethods(BindingFlags.Static | BindingFlags.NonPublic);
            var reaches = methods.Single(method => method.Name == "Reaches")
                .CreateDelegate<Func<Action, int, bool>>();
            var fields = cases.GetFields(BindingFlags.Static | BindingFlags.NonPublic)
                .Where(field => field.Name.StartsWith("Field", StringComparison.Ordinal)).ToList();
            return Sorted(methods.Where(method => method.Name.StartsWith("Case", StringComparison.Ordinal))
                .Where(method => ReachesOnSomePath(method.CreateDelegate<Action>(), reaches, fields))
                .Select(method => method.Name));
        }
        finally
        {
            loaded.Unload();
        }
    }

    private static bool ReachesOnSomePath(Action entry, Func<Action, int, bool> reaches, List<FieldInfo> fields)
    {
        for (var run = 0; run < RunsPerCase; run++)
        {
            foreach (var field in fields) field.SetValue(null, "");
            if (reaches(entry, run)) return true;
        }

        return false;
    }

    public string[] Scan(Pass pass) => Scan(pass, (name, _) => name);

    /// <summary>The cases a flow starts in, each with the category of its sink.</summary>
    public string[] ScanCategories(Pass pass) => Scan(pass, (name, slice) => $"{name} {slice.SinkCategory}");

    private string[] Scan(Pass pass, Func<string, DataFlowSlice, string> row)
    {
        using var tree = new TempTree("flow-program-scan");
        var cases = Cases($"{Usings}\nusing System.Diagnostics;");
        var path = tree.Root;
        if (pass == Pass.Source)
        {
            File.WriteAllText(Path.Combine(tree.Root, "Cases.cs"), cases);
            File.WriteAllText(Path.Combine(tree.Root, "Flag.cs"), ScannedFlag);
        }
        else if (pass == Pass.Release)
        {
            path = EmitFixture.EmitApplication(Path.Combine(tree.Root, "App.dll"), "App",
                ("Cases.cs", cases), ("Flag.cs", ScannedFlag));
        }
        else
        {
            path = EmitFixture.Emit(tree.Root, "App", cases + ScannedFlag, "Cases.cs");
        }

        var result = DataFlowAnalyzer.Analyze(path);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return Sorted(result.Slices.Select(slice => (Method: nodes[slice.SourceId].MethodName!, Slice: slice))
            .Where(flow => flow.Method.StartsWith("Case", StringComparison.Ordinal))
            .Select(flow => row(flow.Method, flow.Slice)).Distinct());
    }

    /// <summary>The names of the cases with these numbers, in the order that a run and a scan give them.</summary>
    public static string[] Names(IEnumerable<int> cases) => Sorted(cases.Select(number => $"Case{number}"));

    private static string[] Sorted(IEnumerable<string> names) => [.. names.Order(StringComparer.Ordinal)];
}
