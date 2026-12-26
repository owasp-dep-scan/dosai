using System.Reflection;
using System.Text.Json;
using Depscan;
using Depscan.DataFlow;
using Depscan.Frameworks;
using Depscan.Model;
using Dosai.Tests.Roadmap;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Depscan.Tests;

/// <summary>Review regressions for the delegate and state-machine handling added for issues #142 and #158.</summary>
public class StateMachineFlowReviewTests
{
    // A method that loads one function pointer and invokes a delegate a caller passed in: the
    // Invoke is the caller's callback, not the method's own lambda, so the lambda's sink must
    // not be charged to the argument.
    private const string CallbackSource = """
using System;
using System.Diagnostics;

public static class Program
{
    public static void Main()
    {
        var input = Console.ReadLine()!;
        Console.WriteLine(Run(value => value.Trim(), input));
    }

    public static string Run(Func<string, string> callback, string text)
    {
        Func<string, string> own = value => Process.Start(value)!.ProcessName;
        Keep(own);
        return callback(text);
    }

    private static void Keep(object value) { }
}
""";

    [Fact]
    public void AssemblyOnlyInput_ACallersCallbackIsNotTheMethodsOwnLambda()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, CallbackSource, outputKind: OutputKind.ConsoleApplication);

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.DoesNotContain(result.Slices, slice => slice.SinkCategory == "command");
    }

    // The same method body invoking the delegate it built itself keeps the flow.
    private const string OwnDelegateSource = """
using System;
using System.Diagnostics;

public static class Program
{
    public static void Main()
    {
        var input = Console.ReadLine()!;
        Console.WriteLine(Run(input));
    }

    public static string Run(string text)
    {
        Func<string, string> own = value => Process.Start(value)!.ProcessName;
        return own(text);
    }
}
""";

    [Fact]
    public void AssemblyOnlyInput_AMethodsOwnDelegateStillCarriesItsFlow()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, OwnDelegateSource, outputKind: OutputKind.ConsoleApplication);

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Slices, slice => slice.SinkCategory == "command");
    }

    // ldvirtftn consumes the object whose slot it reads. Leaving it on the abstract stack grew
    // the stack on every pass round the loop until the method ran into its state budget.
    private const string VirtualPointerLoopSource = """
using System;
using System.Diagnostics;

public static class Program
{
    public static void Main()
    {
        var input = Console.ReadLine()!;
        object holder = input;
        var pointers = new Func<string>[64];
        for (var index = 0; index < pointers.Length; index++)
        {
            pointers[index] = holder.ToString;
        }

        Process.Start(input);
    }
}
""";

    [Fact]
    public void AssemblyOnlyInput_LdvirtftnInALoopKeepsTheFlowAfterIt()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        IlDataFlowParityTests.EmitAssembly(fixture.Path, VirtualPointerLoopSource, outputKind: OutputKind.ConsoleApplication);

        var result = DataFlowAnalyzer.Analyze(fixture.Path);

        Assert.Contains(result.Slices, slice => slice.SinkCategory == "command");
        Assert.DoesNotContain(result.Diagnostics ?? [], diagnostic => diagnostic.Contains("Program.Main", StringComparison.Ordinal) && diagnostic.Contains("budget", StringComparison.OrdinalIgnoreCase));
    }

    // The MVC provider is a process-wide singleton: its per-controller action table must not
    // outlive the run, or every scanned compilation stays reachable through its symbols.
    [Fact]
    public void Methods_MvcActionTableIsReleasedWithTheRun()
    {
        using var fixture = new IlDataFlowParityTests.TempDir();
        File.WriteAllText(Path.Combine(fixture.Path, "Controllers.cs"), """
            namespace Microsoft.AspNetCore.Mvc
            {
                public abstract class ControllerBase { }
                public sealed class HttpGetAttribute : System.Attribute { public HttpGetAttribute(string template) { } }
            }

            public class ItemsController : Microsoft.AspNetCore.Mvc.ControllerBase
            {
                [Microsoft.AspNetCore.Mvc.HttpGet("items")]
                public string List() => "items";
            }
            """);

        var slice = JsonSerializer.Deserialize<MethodsSlice>(Depscan.Dosai.GetMethods(fixture.Path), RoadmapTemporaryDirectory.JsonOptions)!;
        Assert.Contains(slice.ApiEndpoints ?? [], endpoint => endpoint.MethodName == "List");

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var providers = (IEnumerable<IFrameworkProvider>)typeof(FrameworkRegistry).GetField("Providers", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var mvc = providers.Single(provider => provider.GetType().Name == "AspNetCoreMvcProvider");
        var tables = mvc.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance)
            .Select(field => field.GetValue(mvc))
            .OfType<System.Collections.IEnumerable>()
            .Where(value => value.GetType().Name.StartsWith("ConditionalWeakTable", StringComparison.Ordinal) || value.GetType().Name.StartsWith("ConcurrentDictionary", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(tables);
        // Other tests run at the same time and hold their own runs' entries, so only this
        // run's context (keyed by its base path, which the run may resolve through /private)
        // must be gone.
        var runDirectory = Path.GetFileName(fixture.Path);
        Assert.All(tables, table => Assert.DoesNotContain(table.Cast<object>(), entry => RunBasePath(entry)?.EndsWith(runDirectory, StringComparison.Ordinal) == true));
    }

    private static string? RunBasePath(object entry)
    {
        var key = entry.GetType().GetProperty("Key")?.GetValue(entry);
        return key?.GetType().GetProperty("BasePath")?.GetValue(key) as string;
    }
}
