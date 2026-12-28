using Depscan.DataFlow;
using Depscan;
using Depscan.References;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Dosai.Tests;

// A catch clause takes what a call hands over also when the compiler adds the call: a using
// disposes, a with expression clones, a positional pattern on an object reads through ITuple,
// an interpolated string is written out, and Visual Basic converts and compares Objects by calls.
// Each method is named for whether its source must reach a sink (_YES) or must not (_NO), and
// the source pass and the scan of the build must give the same answer.
public sealed class CompilerAddedCallFlowTests
{
    private const string CSharpSource = """
        using System;
        using System.Diagnostics;
        using System.IO;
        using System.Runtime.CompilerServices;

        public class Key { public static implicit operator Key(string text) => new Key(); }

        [InterpolatedStringHandler]
        public class Handler
        {
            public Handler(int literals, int holes) { }
            public void AppendLiteral(string text) { }
            public void AppendFormatted<T>(T value) { }
        }

        public class Resource : IDisposable
        {
            private readonly string _name;
            public Resource(string name) { _name = name; }
            public void Dispose() => throw new InvalidOperationException(_name);
        }

        public class Holder { public Resource Field = null!; }
        public record Order(string Name);
        public record struct Point(string Name);
        public struct Box { public string Name { get; set; } public string Field; }

        public record Refusing(string Name)
        {
            protected Refusing(Refusing original) => throw new InvalidOperationException(original.Name);
        }
        public class Loud
        {
            public readonly string Name;
            public Loud(string name) { Name = name; }
            public static bool operator ==(Loud a, Loud b) => throw new InvalidOperationException(a.Name);
            public static bool operator !=(Loud a, Loud b) => true;
            public override bool Equals(object? other) => false;
            public override int GetHashCode() => 0;
        }
        public struct Amount
        {
            public readonly string Name;
            public Amount(string name) { Name = name; }
            public static bool operator ==(Amount a, Amount b) => throw new InvalidOperationException(a.Name);
            public static bool operator !=(Amount a, Amount b) => true;
            public override bool Equals(object? other) => false;
            public override int GetHashCode() => 0;
        }
        public struct Lease : IDisposable
        {
            private readonly string _name;
            public Lease(string name) { _name = name; }
            public void Dispose() => throw new InvalidOperationException(_name);
        }
        public class Sack : System.Collections.IEnumerable
        {
            public void Add(string name) => throw new InvalidOperationException(name);
            public System.Collections.IEnumerator GetEnumerator() => null!;
        }

        public static class Program
        {
            public static void Main() { }
            static object Read() => Console.ReadLine()!;
            static void Take(Handler handler) { }

            static void F01_ToOwnType_YES()
            {
                var v = Read();
                try { Key k = $"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F02_ToSpan_YES()
            {
                var v = Read();
                try { ReadOnlySpan<char> s = $"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F03_ToComparable_YES()
            {
                var v = Read();
                try { IComparable s = $"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F04_ToObjectThroughOwnType_YES()
            {
                var v = Read();
                try { object s = (Key)$"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F05_ToFormattableString_NO()
            {
                var v = Read();
                try { FormattableString s = $"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F06_ToFormattable_NO()
            {
                var v = Read();
                try { IFormattable s = $"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F07_CastChain_NO()
            {
                var v = Read();
                try { var s = (IComparable)(FormattableString)$"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F08_OwnHandler_YES()
            {
                var v = Read();
                try { Take($"got {v}"); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void Format(object v)
            {
                try { Key k = $"got {v}"; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F09_FormatHelper_YES() { Format(Read()); }

            static void F10_UsingExpression_YES()
            {
                var r = new Resource(Console.ReadLine()!);
                try { using (r) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F11_UsingDeclaration_YES()
            {
                var r = new Resource(Console.ReadLine()!);
                try { using var x = r; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F12_UsingVariable_YES()
            {
                var r = new Resource(Console.ReadLine()!);
                try { using (var x = r) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F13_UsingSecondVariable_YES()
            {
                var r = new Resource(Console.ReadLine()!);
                try { using (Resource a = new Resource("x"), b = r) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F14_UsingField_YES()
            {
                var h = new Holder { Field = new Resource(Console.ReadLine()!) };
                try { using (h.Field) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F15_UsingCast_YES()
            {
                object r = new Resource(Console.ReadLine()!);
                try { using ((IDisposable)r) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F16_UsingFrameworkType_YES()
            {
                var r = new StringReader(Console.ReadLine()!);
                try { using (r) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F17_UsingOtherResource_NO()
            {
                var t = Console.ReadLine(); var r = new Resource("x");
                try { using (r) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F18_UsingAroundTry_NO()
            {
                using (var r = new Resource(Console.ReadLine()!)) { try { Main(); }
                catch (Exception e) { Process.Start(e.Message); } }
            }
            static void Close(Resource r) { try { using var x = r; } catch (Exception e) { Process.Start(e.Message); } }
            static void F19_UsingHelper_YES() { Close(new Resource(Console.ReadLine()!)); }

            static void F20_WithRecord_YES()
            {
                var o = new Order(Console.ReadLine()!);
                try { var c = o with { }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F21_WithRecordStructCopy_NO()
            {
                var o = new Point(Console.ReadLine()!);
                try { var c = o with { }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F22_WithStructProperty_YES()
            {
                var o = new Box(); var t = Console.ReadLine()!;
                try { var c = o with { Name = t }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F23_WithStructField_NO()
            {
                var o = new Box { Field = Console.ReadLine()! };
                try { var c = o with { Field = "a" }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F24_WithAnonymous_NO()
            {
                var o = new { N = Console.ReadLine() };
                try { var c = o with { N = "a" }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void Copy(Order o) { try { var c = o with { }; } catch (Exception e) { Process.Start(e.Message); } }
            static void F25_WithHelper_YES() { Copy(new Order(Console.ReadLine()!)); }

            static void F32_WithStructOriginal_YES()
            {
                var o = new Box { Field = Console.ReadLine()! };
                try { var c = o with { Name = "x" }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F26_PositionalIs_YES()
            {
                var v = Read();
                try { if (v is (var a, _)) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F27_PositionalCase_YES()
            {
                var v = Read();
                try { switch (v) { case (var a, var b): break; } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F28_PositionalArm_YES()
            {
                var v = Read();
                try { var r = v switch { (1, _) => 1, _ => 2 }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F29_PositionalInProperty_YES()
            {
                var h = new { P = Read() };
                try { if (h is { P: (var a, _) }) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F30_PositionalDiscards_NO()
            {
                var v = Read();
                try { if (v is (_, _)) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void Match(object v)
            {
                try { if (v is (var a, _)) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F31_PositionalHelper_YES() { Match(Read()); }

            static void Clone<T>(T original) where T : Refusing
            {
                try { var c = original with { }; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F33_WithTypeParameter_YES() { Clone(new Refusing(Console.ReadLine()!)); }
            static void F34_TupleEquals_YES()
            {
                var v = new Loud(Console.ReadLine()!);
                try { var same = (v, 1) == (v, 1); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F35_NestedTupleDiffers_YES()
            {
                var v = (new Loud(Console.ReadLine()!), 1);
                try { var same = (1, v) != (1, v); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F36_NullableTupleEquals_YES()
            {
                (Loud, int)? v = (new Loud(Console.ReadLine()!), 1);
                try { var same = v == v; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F37_TupleOfTextEquals_NO()
            {
                var v = (Console.ReadLine()!, 1);
                try { var same = v == v; var other = (v, 2m) != (v, 2m); }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F38_CollectionAdd_YES()
            {
                var v = Console.ReadLine()!;
                try { Sack sack = [v]; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F39_FrameworkCollection_NO()
            {
                var v = Console.ReadLine()!;
                try { System.Collections.Generic.List<string> list = [v]; string[] array = [v]; }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F40_StructBuiltInPlaceDisposed_YES()
            {
                var lease = new Lease(Console.ReadLine()!);
                try { using (lease) { } }
                catch (Exception e) { Process.Start(e.Message); }
            }
            static void F41_StructBuiltInPlaceCompared_YES()
            {
                var amount = new Amount(Console.ReadLine()!);
                try { var same = amount == amount; }
                catch (Exception e) { Process.Start(e.Message); }
            }
        }
        """;

    private const string VisualBasicSource = """
        Imports System
        Imports System.Diagnostics

        Public Class Key
            Public Shared Widening Operator CType(text As String) As Key
                Return New Key()
            End Operator
        End Class

        Public Enum Color
            Red
        End Enum

        Public Module Program
            Sub Main()
            End Sub

            Sub F01_CInt_YES()
                Dim t = Console.ReadLine()
                Try
                    Dim n = CInt(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F02_CDate_YES()
                Dim t = Console.ReadLine()
                Try
                    Dim n = CDate(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F03_Implicit_YES()
                Dim t = Console.ReadLine()
                Try
                    Dim n As Color = t
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F04_Nullable_YES()
                Dim t = Console.ReadLine()
                Try
                    Dim n As Decimal? = t
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub Take(n As Integer)
            End Sub
            Sub F05_Argument_YES()
                Dim t = Console.ReadLine()
                Try
                    Take(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F06_ObjectToString_YES()
                Dim v As Object = Console.ReadLine()
                Try
                    Dim s = CStr(v)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F07_NumberToNumber_NO()
                Dim n As Double = Console.ReadLine().Length
                Try
                    Dim a = CInt(n)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F08_DirectCast_NO()
                Dim v As Object = Console.ReadLine()
                Try
                    Dim s = DirectCast(v, String)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F09_Add_YES()
                Dim v As Object = Console.ReadLine()
                Try
                    Dim a = v + v
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F10_Compare_YES()
                Dim v As Object = Console.ReadLine()
                Try
                    Dim a = v = v
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F11_Negate_YES()
                Dim v As Object = Console.ReadLine()
                Try
                    Dim a = -v
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F12_Compound_YES()
                Dim v As Object = Console.ReadLine()
                Try
                    v += v
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F13_Select_YES()
                Dim v As Object = Console.ReadLine()
                Try
                    Select Case v
                        Case 1
                    End Select
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F14_IsNothing_NO()
                Dim v As Object = Console.ReadLine()
                Try
                    If v IsNot Nothing Then Environment.ExitCode = 1
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F15_Interpolated_YES()
                Dim v As Object = Console.ReadLine()
                Try
                    Dim k As Key = $"got {v}"
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F16_Formattable_NO()
                Dim v As Object = Console.ReadLine()
                Try
                    Dim s As FormattableString = $"got {v}"
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F17_Using_YES()
                Dim r = New IO.StringReader(Console.ReadLine())
                Try
                    Using r
                    End Using
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F19_CharOfText_NO()
                Dim v = Console.ReadLine()
                Try
                    Dim c = CChar(v)
                    Dim maybe As Char? = v
                    Dim all As Char() = v
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F20_SByteOfText_YES()
                Dim v = Console.ReadLine()
                Try
                    Dim n = CSByte(v)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub Parse(t As String)
                Try
                    Dim n = CInt(t)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
            Sub F18_Helper_YES()
                Parse(Console.ReadLine())
            End Sub
        End Module
        """;

    [Fact]
    public void DataFlows_CSharp_CompilerAddedCallsHandOver() =>
        Assert.Equal(Expected(CSharpSource), Source("Program.cs", CSharpSource));

    // The scan of the build does not follow a value a struct holds into the copy.
    [Fact]
    public void DataFlows_CSharpBuild_GivesTheSameFlows()
    {
        using var tree = new TempTree("compiler-added-built");
        var dll = EmitFixture.EmitApplication(Path.Combine(tree.Root, "app.dll"), "app", ("Program.cs", CSharpSource));

        var expected = Expected(CSharpSource).Where(name => name != "F32_WithStructOriginal_YES");
        Assert.Equal(expected, Reached(dll, CSharpSource));
    }

    // A Debug build keeps the struct in a local and constructs it there, in a helper as well, where
    // only the helper's summary carries the value to the sink.
    [Fact]
    public void DataFlows_DebugBuild_FollowsAStructConstructedInPlaceInAHelper()
    {
        const string source = """
            using System;
            using System.Diagnostics;

            public struct Amount { public readonly string Name; public Amount(string name) { Name = name; } }

            public static class Program
            {
                public static void Main() { }
                static void Held(string text) { var amount = new Amount(text); Process.Start(amount.Name); }
                static void First() { Held(Console.ReadLine()!); }
                static void Second() { Held(Console.ReadLine()!); }
            }
            """;
        using var tree = new TempTree("struct-in-place");
        var dll = EmitFixture.Emit(tree.Root, "app", source, Path.Combine(tree.Root, "Program.cs"));

        var result = DataFlowAnalyzer.Analyze(dll, null);

        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var callers = result.Slices.Select(slice => nodes[slice.SourceId].MethodName).Distinct();
        Assert.Equal(["First", "Second"], callers.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DataFlows_VisualBasic_CompilerAddedCallsHandOver() =>
        Assert.Equal(Expected(VisualBasicSource), Source("Program.vb", VisualBasicSource));

    [Fact]
    public void DataFlows_VisualBasicBuild_GivesTheSameFlows()
    {
        using var tree = new TempTree("compiler-added-built-vb");
        var dll = EmitFixture.EmitApplicationVisualBasic(
            Path.Combine(tree.Root, "app.dll"), "app", ("Program.vb", VisualBasicSource));

        Assert.Equal(Expected(VisualBasicSource), Reached(dll, VisualBasicSource));
    }

    [Fact]
    public async Task HasRaisingEquality_TupleHoldingTheLevelBelowTwice_VisitsEachLevelOnce()
    {
        const int Levels = 28;
        var compilation = CSharpCompilation.Create("tuples",
            references: FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference));
        ITypeSymbol type = compilation.GetSpecialType(SpecialType.System_Int32);
        for (var level = 0; level < Levels; level++)
        {
            type = compilation.CreateTupleTypeSymbol([type, type]);
        }

        var answer = Task.Run(() => DataFlowAnalyzer.HasRaisingEquality(type));

        Assert.False(await answer.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static List<string> Named(string source) =>
        System.Text.RegularExpressions.Regex.Matches(source, @"F\d\d\w+?_(?:YES|NO)(?=\()")
            .Select(match => match.Value).Distinct().Order(StringComparer.Ordinal).ToList();

    private static List<string> Expected(string source) =>
        Named(source).Where(name => name.EndsWith("_YES", StringComparison.Ordinal)).ToList();

    private static List<string> Source(string fileName, string source)
    {
        using var tree = new TempTree("compiler-added");
        File.WriteAllText(Path.Combine(tree.Root, fileName), source);
        return Reached(tree.Root, source);
    }

    private static List<string> Reached(string path, string source)
    {
        var result = DataFlowAnalyzer.Analyze(path, null);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var reached = result.Slices.Select(slice => nodes[slice.SourceId].MethodName).ToHashSet(StringComparer.Ordinal);
        return Named(source).Where(reached.Contains).ToList();
    }
}
