using Depscan.DataFlow;
using Depscan;
using Microsoft.CodeAnalysis;
using Xunit;

namespace Dosai.Tests;

// A write through a by-reference parameter replaces what it points at, on the path that writes, in
// the method itself and for the caller that passed the variable. Methods named T_ have a flow when
// the program runs, the F_ ones have none.
public sealed class ByReferenceWriteTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Runtime.CompilerServices;
        using System.Threading;

        class Base { public virtual void Wipe(ref string s) { s = ""; } }
        class Keeps : Base { public override void Wipe(ref string s) { } }
        interface IWipe { void Wipe(ref string s) { s = ""; } }
        class KeepsToo : IWipe { public void Wipe(ref string s) { } }
        interface ISet { void Set(out string s, string u); }
        class Setter : ISet { public void Set(out string s, string u) { s = u; } }

        struct Pair { public string A; public string B; }

        static class Extensions
        {
            extension(ref long number)
            {
                public void Fill() => number = Console.ReadLine()!.Length;
                public void Wipe() => number = 0;
            }

            extension(ref int number)
            {
                public void Load() { number = Console.ReadLine()!.Length; }
            }
        }

        class Program
        {
            static bool Flag => Environment.ProcessorCount > 1;
            static bool Rare => Environment.ProcessorCount > 4096;

            static void Out(out string s) { s = "ls"; Process.Start(s); }
            static void RefClean(ref string s) { s = "ls"; Process.Start(s); }
            static void ReadThenWrite(ref string s) { Process.Start(s); s = "ls"; }
            static void OnePath(ref string s) { if (Flag) s = "ls"; Process.Start(s); }
            static void BothPaths(ref string s) { if (Flag) s = "ls"; else s = "cd"; Process.Start(s); }
            static void Conditional(ref string s) { s = Flag ? "a" : "b"; Process.Start(s); }
            static void Value(string s) { s = "ls"; Process.Start(s); }
            static void Appends(ref string s) { s = s + "x"; Process.Start(s); }
            static void Use(ref string s) { Process.Start(s); }
            static void Clear(out string s) { s = ""; }
            static void Fill(out string s) { s = Console.ReadLine(); }
            static void FillOn(out string s) { Fill(out s); }
            static void Measure(out long n) { n = Console.ReadLine()!.Length; }
            static void Parse(out int n) { n = int.Parse(Console.ReadLine()!); }
            static void ParseLocal(out int n) { var typed = int.Parse(Console.ReadLine()!); n = typed; }
            static void ParseOn(out int n) { Parse(out n); }
            static void NameOnly(out string s) { s = System.IO.Path.GetFileName(Console.ReadLine())!; }
            static void Compare(out bool same) { same = Console.ReadLine() == "yes"; }
            static void CompareText(out string s) { s = (Console.ReadLine() == "yes").ToString(); }
            static void Longer(out bool longer) { longer = Console.ReadLine() is { } typed && typed.Length > 3; }
            static void Choose(out string s) { s = Console.ReadLine() == "fast" ? "-f" : string.Empty; }
            static void ChooseLocal(out string s)
            {
                var typed = Console.ReadLine();
                var mode = typed == "fast" ? "-f" : "-s";
                s = mode;
            }
            static void ChooseBySwitch(out string s) { s = Console.ReadLine() switch { "fast" => "-f", _ => "-s" }; }
            static void NameOrAll(out string s)
            {
                var t = Console.ReadLine()!;
                s = Flag ? System.IO.Path.GetFileName(t) : t;
            }
            static void ModeOrAll(out string s) { var t = Console.ReadLine()!; s = t == "fast" ? "-f" : t; }
            static void OneLine(out string s) { s = Console.ReadLine()!.Replace("\n", " "); }
            static void ReadInCondition(out string s) { s = Console.ReadLine() is { } typed ? typed : ""; }
            static void ReadInSwitch(out string s) { s = Console.ReadLine()! switch { "fast" => "-f", var t => t }; }
            static void Copy(string from, out string to) { to = from; }
            static void Maybe(ref string s) { if (Flag) s = "ls"; }
            static void Throws(out string s) { if (Flag) throw new Exception(); s = "ls"; }
            static ref string Same(ref string s) => ref s;
            static void SetA(ref Pair pair) { pair.A = "ls"; }
            static void Refuse(ref string s) { throw new InvalidOperationException(s); }
            static void RefuseIn(in string s) { throw new InvalidOperationException(s); }

            static void TryRef(string s)
            {
                try { Refuse(ref s); }
                catch (Exception e) { Process.Start(e.Message); }
            }

            static void TryIn(string s)
            {
                try { RefuseIn(in s); }
                catch (Exception e) { Process.Start(e.Message); }
            }

            static void LocalSetInTry(string s)
            {
                string copy;
                try { copy = s; Refuse(ref copy); }
                catch (Exception e) { Process.Start(e.Message); }
            }

            static void LocalSetBeforeTry(string s)
            {
                var copy = s;
                try { Refuse(ref copy); }
                catch (Exception e) { Process.Start(e.Message); }
            }

            static void F_Out() { var t = Console.ReadLine(); Out(out t); }
            static void F_RefClean() { var t = Console.ReadLine(); RefClean(ref t); }
            static void T_ReadThenWrite() { var t = Console.ReadLine(); ReadThenWrite(ref t); }
            static void T_OnePath() { var t = Console.ReadLine(); OnePath(ref t); }
            static void F_BothPaths() { var t = Console.ReadLine(); BothPaths(ref t); }
            static void F_Conditional() { var t = Console.ReadLine(); Conditional(ref t); }
            static void F_Value() { var t = Console.ReadLine(); Value(t); }
            static void T_Appends() { var t = Console.ReadLine(); Appends(ref t); }
            static void T_Use() { var t = Console.ReadLine(); Use(ref t); }
            static void T_Filled() { var t = ""; Fill(out t); Process.Start(t); }
            static void T_FilledOn() { var t = ""; FillOn(out t); Process.Start(t); }
            static void T_Measured() { long n = 0; Measure(out n); Process.Start(n.ToString()); }
            static void F_Parsed() { Parse(out var n); Process.Start(n.ToString()); }
            static void F_ParsedLocal() { ParseLocal(out var n); Process.Start(n.ToString()); }
            static void F_ParsedOn() { ParseOn(out var n); Process.Start(n.ToString()); }
            static void F_NameOnly() { NameOnly(out var t); Process.Start(t); }
            static void F_Compared() { Compare(out var same); Process.Start(same.ToString()); }
            static void F_ComparedText() { CompareText(out var t); Process.Start(t); }
            static void F_Longer() { Longer(out var longer); Process.Start(longer.ToString()); }
            static void F_Chosen() { Choose(out var t); Process.Start(t); }
            static void F_ChosenLocal() { ChooseLocal(out var t); Process.Start(t); }
            static void F_ChosenBySwitch() { ChooseBySwitch(out var t); Process.Start(t); }
            static void T_NameOrAll() { NameOrAll(out var t); Process.Start(t); }
            static void T_ModeOrAll() { ModeOrAll(out var t); Process.Start(t); }
            static void T_OneLine() { OneLine(out var t); Process.Start(t); }
            static void T_ReadInCondition() { ReadInCondition(out var t); Process.Start(t); }
            static void T_ReadInSwitch() { ReadInSwitch(out var t); Process.Start(t); }
            static void T_Copy() { var t = Console.ReadLine(); Copy(t, out var u); Process.Start(u); }
            static void T_Maybe() { var t = Console.ReadLine(); Maybe(ref t); Process.Start(t); }
            static void T_Catch()
            {
                var t = Console.ReadLine();
                try { Throws(out t); }
                catch (Exception) { Process.Start(t); }
            }
            static void T_RefReturn() { var t = Console.ReadLine(); Process.Start(Same(ref t)); }
            static void T_OtherField()
            {
                var pair = new Pair { B = Console.ReadLine() };
                SetA(ref pair);
                Process.Start(pair.B);
            }
            static void T_Receiver() { int n = 0; n.Load(); Process.Start(n.ToString()); }
            static void T_Static() { long n = 0; Extensions.Fill(ref n); Process.Start(n.ToString()); }
            static void T_TryRef() { var t = Console.ReadLine(); TryRef(t); }
            static void T_TryIn() { var t = Console.ReadLine(); TryIn(t); }
            static void T_LocalSetInTry() { var t = Console.ReadLine(); LocalSetInTry(t); }
            static void T_LocalSetBeforeTry() { var t = Console.ReadLine(); LocalSetBeforeTry(t); }
            static void T_LocalFunction()
            {
                void Keep(ref string s) { Process.Start(s); s = "ls"; }
                var t = Console.ReadLine();
                Keep(ref t);
            }
            static void F_LocalFunction()
            {
                void Drop(out string s) { s = "ls"; Process.Start(s); }
                var t = Console.ReadLine();
                Drop(out t);
            }

            // A call never takes the taint from the caller's variable.
            static void Wipe(ref string s) { s = ""; }
            static void T_ConditionalClear() { var t = Console.ReadLine(); if (Rare) Wipe(ref t); Process.Start(t); }
            static void T_LambdaClear() { var t = Console.ReadLine(); Action a = () => Wipe(ref t); Process.Start(t); }
            static void T_Virtual()
            {
                Base b = new Keeps();
                var t = Console.ReadLine();
                b.Wipe(ref t);
                Process.Start(t);
            }
            static void T_Interface()
            {
                IWipe w = new KeepsToo();
                var t = Console.ReadLine();
                w.Wipe(ref t);
                Process.Start(t);
            }
            static void SetTry(out string s, Dictionary<int, string> d) { s = null; d.TryGetValue(0, out s); }
            static void T_TryGetValue()
            {
                var d = new Dictionary<int, string> { [0] = Console.ReadLine() };
                SetTry(out var t, d);
                Process.Start(t);
            }
            static void Exchange(ref string s, string u) { s = ""; Interlocked.Exchange(ref s, u); }
            static void T_Exchange() { var t = ""; Exchange(ref t, Console.ReadLine()); Process.Start(t); }
            static void Cast(ref string s, string u) { s = ""; Unsafe.As<string, object>(ref s) = u; }
            static void T_UnsafeAs() { var t = ""; Cast(ref t, Console.ReadLine()); Process.Start(t); }
            static void ViaInterface(out string s, ISet set, string u) { s = ""; set.Set(out s, u); }
            static void T_ViaInterface()
            {
                ViaInterface(out var t, new Setter(), Console.ReadLine());
                Process.Start(t);
            }
            static string Slot = "";
            static void Reseat(ref string s) { s = ref Slot; s = ""; }
            static void T_Reseated() { var t = Console.ReadLine(); Reseat(ref t); Process.Start(t); }
            static void Three(ref string a, ref string b, ref string c, string u)
            {
                a = ""; b = ""; c = "";
                ref var r = ref (Rare ? ref a : ref (Environment.ProcessorCount > 4095 ? ref b : ref c));
                r = u;
                Process.Start(c);
            }
            static void T_OneOfThree()
            {
                string a = "", b = "", c = "";
                Three(ref a, ref b, ref c, Console.ReadLine());
            }
            static void ThrowOrClear(ref string s, string u)
            {
                if (Flag) { s = u; throw new Exception(); }
                s = "";
            }
            static void T_WriteThenThrow()
            {
                var t = "";
                try { ThrowOrClear(ref t, Console.ReadLine()); }
                catch (Exception) { Process.Start(t); }
            }
            static void Load(ref string s) { if (Flag) throw new Exception(); s = ""; }
            static void T_ThrowBeforeWrite()
            {
                var t = Console.ReadLine();
                try { Load(ref t); } catch (Exception) { }
                Process.Start(t);
            }
            static void T_ThrowThenFinally()
            {
                var t = Console.ReadLine();
                try { Load(ref t); } finally { Process.Start(t); }
            }
            static void TwoOut(out string a, out string b) { a = ""; b = Console.ReadLine(); }
            static void T_SameVariableTwice() { string t; TwoOut(out t, out t); Process.Start(t); }
            static void Two(ref string x, ref string y, string u) { x = ""; y = u; }
            static void T_AliasedArguments() { var t = ""; Two(ref t, ref t, Console.ReadLine()); Process.Start(t); }

            // A write inside the method does not clear what another name may bring back.
            static void Returned(ref string s, string u)
            {
                s = "";
                ref var r = ref Same(ref s);
                r = u;
                Process.Start(s);
            }
            static void T_ReferenceReturned()
            {
                var t = Console.ReadLine();
                Returned(ref t, Console.ReadLine());
            }
            static void Aliased(ref string s, string u)
            {
                ref var r = ref s;
                s = "";
                r = u;
                Process.Start(s);
            }
            static void T_RefLocal() { var t = Console.ReadLine(); Aliased(ref t, Console.ReadLine()); }

            static void Main() { }
        }
        """;

    private const string VisualBasicSource = """
        Imports System
        Imports System.Diagnostics
        Imports System.Runtime.CompilerServices
        Imports System.Runtime.InteropServices

        Class Box
            Private _name As String = ""
            Public Property Name As String
                Get
                    Return _name
                End Get
                Set(value As String)
                    If value <> "" Then _name = value
                End Set
            End Property
        End Class

        Module Extensions
            <Extension>
            Sub ReadInto(ByRef text As String)
                text = Console.ReadLine()
            End Sub
            <Extension>
            Sub Show(ByRef text As String)
                Process.Start(text)
            End Sub
        End Module

        Module Program
            Sub Out(<Out> ByRef s As String)
                s = "ls"
                Process.Start(s)
            End Sub
            Sub F_Out()
                Dim t = Console.ReadLine()
                Out(t)
            End Sub
            Sub T_Show()
                Dim t = Console.ReadLine()
                t.Show()
            End Sub
            Sub T_ReceiverWritten()
                Dim t = ""
                t.ReadInto()
                Process.Start(t)
            End Sub
            Sub T_ArgumentWritten()
                Dim t = ""
                Extensions.ReadInto(t)
                Process.Start(t)
            End Sub
            Sub Wipe(ByRef s As String)
                s = ""
            End Sub
            Sub T_PropertyKept()
                Dim b As New Box
                b.Name = Console.ReadLine()
                Wipe(b.Name)
                Process.Start(b.Name)
            End Sub
            Sub MidWrite(ByRef s As String, u As String)
                s = "     "
                Mid(s, 1) = u
            End Sub
            Sub T_Mid()
                Dim t = ""
                MidWrite(t, Console.ReadLine())
                Process.Start(t)
            End Sub
            Function Fail() As String
                Throw New Exception()
            End Function
            Sub Resumed(s As String)
                On Error Resume Next
                s = Fail()
                Process.Start(s)
            End Sub
            Sub T_Resumed()
                Resumed(Console.ReadLine())
            End Sub
            Sub Main()
            End Sub
        End Module
        """;

    public enum Pass { Source, Debug, Release }

    [Theory]
    [InlineData(Pass.Source)]
    [InlineData(Pass.Debug)]
    [InlineData(Pass.Release)]
    public void DataFlows_WriteThroughReference_ReplacesTheTaint(Pass pass)
    {
        using var tree = new TempTree("by-reference-writes");
        var path = tree.Root;
        if (pass == Pass.Source)
        {
            File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), Source);
        }
        else
        {
            path = Path.Combine(tree.Root, "App.dll");
            _ = pass == Pass.Release
                ? EmitFixture.EmitApplication(path, "App", ("Program.cs", Source))
                : EmitFixture.Emit(tree.Root, "App", Source, "Program.cs");
        }

        Assert.Equal(Methods(Source, "static void T_"), MethodsWithFlows(path));
    }

    [Theory]
    [InlineData(Pass.Source)]
    [InlineData(Pass.Release)]
    public void DataFlows_VisualBasicByRef_WritesTheReceiverAsTheArgument(Pass pass)
    {
        using var tree = new TempTree("by-reference-writes-vb");
        var path = tree.Root;
        if (pass == Pass.Source)
        {
            File.WriteAllText(Path.Combine(tree.Root, "Program.vb"), VisualBasicSource);
        }
        else
        {
            path = Path.Combine(tree.Root, "App.dll");
            EmitFixture.EmitApplicationVisualBasic(path, "App", ("Program.vb", VisualBasicSource));
        }

        Assert.Equal(Methods(VisualBasicSource, "Sub T_"), MethodsWithFlows(path));
    }

    private static string[] Methods(string source, string declaration) => source.Split(declaration)[1..]
        .Select(rest => "T_" + rest[..rest.IndexOf('(')])
        .Order(StringComparer.Ordinal)
        .ToArray();

    private static string[] MethodsWithFlows(string path)
    {
        var result = DataFlowAnalyzer.Analyze(path);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices.Select(slice => nodes[slice.SourceId].MethodName!)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }
}
