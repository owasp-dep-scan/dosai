using Depscan;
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
}
