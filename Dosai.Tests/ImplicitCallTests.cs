using Depscan;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     The source call graph lists the calls the compiler adds (base constructors, disposal,
///     enumeration and awaiter members, operators, deconstruction, patterns, copy constructors
///     and collection builders), reads nothing inside <c>nameof</c>, runs both accessors of a
///     compound assignment, and keeps static constructors and what they call out of
///     <c>DeadCode</c>.
/// </summary>
public sealed class ImplicitCallTests
{
    private const string Project = """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <OutputType>Exe</OutputType>
            <TargetFramework>net11.0</TargetFramework>
          </PropertyGroup>
        </Project>
        """;

    private const string CSharpTypes = """
        using System;
        using System.Collections;
        using System.Collections.Generic;
        using System.Runtime.CompilerServices;
        using System.Threading.Tasks;

        namespace Shapes;

        public class Base { public Base() { } }
        public class Generated : Base { }
        public class Written : Base { public Written(int x) { } }
        public class Chained : Base { public Chained() : this(1) { } public Chained(int x) { } }
        public class Explicit : Base { public Explicit() : base() { } }
        public class Unmade : Base { }
        public abstract class Hidden { protected Hidden() { } }
        public class OfProtected : Hidden { }
        public class Primary(int x) : Base { public int X => x; }
        public record Parent { public Parent() { } }
        public record Child : Parent;
        public class OptionalBase { public OptionalBase(int a = 1) { } }
        public class OfOptional : OptionalBase { }
        public class OfException : Exception { }
        public class OfObject { public OfObject() { } }
        public partial class Split : Base { }
        public partial class Split { }

        public class Res : IDisposable { public void Dispose() { } }
        public class Plain { public void Dispose() { } }
        public ref struct Duck { public void Dispose() { } }
        public class ARes : IAsyncDisposable { public ValueTask DisposeAsync() => default; }
        public class DuckAsync { public ValueTask DisposeAsync() => default; }
        public class Items { public Enumerator GetEnumerator() => new(); }
        public class Enumerator : IDisposable { public bool MoveNext() => false; public int Current => 0; public void Dispose() { } }
        public class AsyncItems { public AsyncEnumerator GetAsyncEnumerator() => new(); }
        public class AsyncEnumerator { public ValueTask<bool> MoveNextAsync() => default; public int Current => 0; public ValueTask DisposeAsync() => default; }
        public class Awaitable { public Awaiter GetAwaiter() => new(); }
        public class Awaiter : INotifyCompletion { public bool IsCompleted => true; public void OnCompleted(Action a) { } public int GetResult() => 1; }
        public struct Number
        {
            public static implicit operator Number(int x) => default;
            public static explicit operator int(Number n) => 0;
            public static Number operator +(Number a, Number b) => a;
            public static Number operator -(Number a) => a;
            public static Number operator ++(Number a) => a;
            public static Number operator &(Number a, Number b) => a;
            public static bool operator true(Number a) => true;
            public static bool operator false(Number a) => false;
            public static Number operator *(Number a, Number b) => a;
        }
        public class Point { public void Deconstruct(out int a, out Inner b) { a = 1; b = new(); } }
        public class Inner { public void Deconstruct(out int a, out int b) { a = b = 1; } }
        public class Other { }
        public static class OtherExtensions { public static void Deconstruct(this Other o, out int a, out int b) { a = b = 1; } }
        public class Seq { public int Length => 3; public int this[int i] { get => i; set { } } public Seq Slice(int a, int b) => this; }
        public class Counted { public int Count => 1; public int this[int i] => i; }
        public record Rec(int X) { protected Rec(Rec o) { X = o.X; Copied(); } static void Copied() { } }
        public struct Value { public int X { get; set; } }
        [CollectionBuilder(typeof(Built), "Create")]
        public class Made : IEnumerable<int> { public IEnumerator<int> GetEnumerator() { yield break; } IEnumerator IEnumerable.GetEnumerator() => GetEnumerator(); }
        public static class Built { public static Made Create(ReadOnlySpan<int> items) => new(); }
        public class Filled : IEnumerable<int> { public void Add(int x) { } public IEnumerator<int> GetEnumerator() { yield break; } IEnumerator IEnumerable.GetEnumerator() => GetEnumerator(); }
        public class Pinned { static int value; public ref int GetPinnableReference() => ref value; }
        public class Holder { public string Name { get; set; } = ""; public int N { get; set; } public int[] Items { get; } = []; }
        public class Lazy1 { static Lazy1() { Init(); } static void Init() { Deeper(); } static void Deeper() { } public static int Read() => 1; }
        public class Never { static Never() { Setup(); } static void Setup() { } public void Unused() { } }
        public interface IClosable : IDisposable { }
        public class Closable : IClosable { public virtual void Dispose() { } }
        public abstract class Stream1 : IDisposable { public abstract void Dispose(); }
        public sealed class Stream2 : Stream1 { public override void Dispose() { } }
        """;

    private const string CSharpProgram = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;
        using Shapes;

        public static class Program
        {
            public static async Task Main()
            {
                Disposals(); Enumerations(); Operators(); Patterns(); Accessors();
                using (var res = new Res()) { }
                await using (var asynchronous = new ARes()) { }
                await using var duck = new DuckAsync();
                await foreach (var item in new AsyncItems()) { }
                _ = await new Awaitable();
                _ = new Generated(); _ = new Written(1); _ = new Chained(); _ = new Explicit(); _ = new Primary(1);
                _ = new Child(); _ = new OfOptional(); _ = new OfException(); _ = new OfObject(); _ = new Split();
                _ = Lazy1.Read();
            }

            static void Disposals()
            {
                using var one = new Res();
                using Duck two = new();
                using var framework = new MemoryStream();
                using (Stream1 virtually = new Stream2()) { }
                var plain = new Plain();
                lock (plain) { }
            }

            static void Enumerations()
            {
                foreach (var item in new Items()) { }
                foreach (var (a, b) in new List<Point>()) { }
                foreach (var framework in new List<int>()) { }
                foreach (var element in new[] { 1 }) { }
            }

            static unsafe void Patterns()
            {
                var (a, b) = new Point();
                int c, d;
                (c, (d, _)) = new Point();
                var (e, f) = new Other();
                if (new Point() is (1, _)) { }
                _ = new Seq()[^1];
                new Seq()[^2] = 1;
                _ = new Seq()[0..1];
                if (new Seq() is [1, .. var rest]) { }
                if (new Counted() is [1, 2]) { }
                _ = new Rec(1) with { X = 2 };
                _ = new Value() with { X = 2 };
                Made made = [1, 2];
                Filled filled = [1];
                List<int> list = [1];
                fixed (int* p = new Pinned()) { }
            }

            static void Operators()
            {
                Number n = 5;
                var m = n + n;
                m = -m;
                m++;
                if (m && n) { }
                m *= n;
                var i = (int)m;
                decimal money = 1m + 2;
                DateTime later = DateTime.Now + TimeSpan.Zero;
            }

            static void Accessors()
            {
                var holder = new Holder();
                _ = nameof(holder.Name);
                _ = nameof(Holder.N);
                holder.N += 1;
                holder.N++;
                holder.Name ??= "x";
                Writes(holder);
            }

            static void Writes(Holder holder) => (holder.Name, holder.N) = ("a", 1);
        }
        """;

    private static readonly Lazy<MethodsSlice> CSharpSlice = new(() => Slice(("App.csproj", Project), ("Types.cs", CSharpTypes), ("Program.cs", CSharpProgram)));

    private static MethodsSlice Slice(params (string Name, string Text)[] files)
    {
        using var tree = new TempTree("implicit-calls");
        foreach (var (name, text) in files)
        {
            File.WriteAllText(Path.Combine(tree.Root, name), text);
        }

        return Depscan.Dosai.GetMethodsSlice(tree.Root);
    }

    /// <summary>A target id without its return type, namespace or spaces.</summary>
    private static string Short(string? id)
    {
        var text = id ?? "";
        var end = text.LastIndexOf("):", StringComparison.Ordinal);
        return (end < 0 ? text : text[..(end + 1)]).Replace("Shapes.", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
    }

    private static bool Calls(MethodsSlice slice, string caller, string target) =>
        slice.MethodCalls!.Any(call => call.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect && Short(call.SourceId) == caller && Short(call.TargetId) == target);

    private static string[] Targets(MethodsSlice slice, string caller) =>
        slice.MethodCalls!
            .Where(call => Short(call.SourceId) == caller)
            .Select(call => Short(call.TargetId))
            .Order()
            .ToArray();

    private static string[] Callers(MethodsSlice slice, string target) =>
        slice.MethodCalls!
            .Where(call => Short(call.TargetId) == target)
            .Select(call => Short(call.SourceId))
            .Order()
            .ToArray();

    [Theory]
    [InlineData("Generated..ctor()", "Base..ctor()")]
    [InlineData("OfProtected..ctor()", "Hidden..ctor()")]
    [InlineData("Written..ctor(int)", "Base..ctor()")]
    [InlineData("Chained..ctor(int)", "Base..ctor()")]
    [InlineData("Explicit..ctor()", "Base..ctor()")]
    [InlineData("Primary..ctor(int)", "Base..ctor()")]
    [InlineData("Split..ctor()", "Base..ctor()")]
    [InlineData("Child..ctor()", "Parent..ctor()")]
    [InlineData("OfOptional..ctor()", "OptionalBase..ctor(int)")]
    [InlineData("OfException..ctor()", "System.Exception..ctor()")]
    [InlineData("Program.Main()", "Res.Dispose()")]
    [InlineData("Program.Main()", "ARes.DisposeAsync()")]
    [InlineData("Program.Main()", "DuckAsync.DisposeAsync()")]
    [InlineData("Program.Main()", "AsyncItems.GetAsyncEnumerator()")]
    [InlineData("Program.Main()", "AsyncEnumerator.MoveNextAsync()")]
    [InlineData("Program.Main()", "AsyncEnumerator.get_Current()")]
    [InlineData("Program.Main()", "AsyncEnumerator.DisposeAsync()")]
    [InlineData("Program.Main()", "Awaitable.GetAwaiter()")]
    [InlineData("Program.Main()", "Awaiter.get_IsCompleted()")]
    [InlineData("Program.Main()", "Awaiter.GetResult()")]
    [InlineData("Program.Disposals()", "Res.Dispose()")]
    [InlineData("Program.Disposals()", "Duck.Dispose()")]
    [InlineData("Program.Disposals()", "Stream1.Dispose()")]
    [InlineData("Program.Enumerations()", "Items.GetEnumerator()")]
    [InlineData("Program.Enumerations()", "Enumerator.MoveNext()")]
    [InlineData("Program.Enumerations()", "Enumerator.get_Current()")]
    [InlineData("Program.Enumerations()", "Enumerator.Dispose()")]
    [InlineData("Program.Enumerations()", "Point.Deconstruct(int&,Inner&)")]
    [InlineData("Program.Patterns()", "Point.Deconstruct(int&,Inner&)")]
    [InlineData("Program.Patterns()", "Inner.Deconstruct(int&,int&)")]
    [InlineData("Program.Patterns()", "OtherExtensions.Deconstruct(Other,int&,int&)")]
    [InlineData("Program.Patterns()", "Seq.get_Length()")]
    [InlineData("Program.Patterns()", "Seq.get_Item(int)")]
    [InlineData("Program.Patterns()", "Seq.set_Item(int,int)")]
    [InlineData("Program.Patterns()", "Seq.Slice(int,int)")]
    [InlineData("Program.Patterns()", "Counted.get_Count()")]
    [InlineData("Program.Patterns()", "Counted.get_Item(int)")]
    [InlineData("Program.Patterns()", "Rec..ctor(Rec)")]
    [InlineData("Program.Patterns()", "Built.Create(System.ReadOnlySpan<int>)")]
    [InlineData("Program.Patterns()", "Filled..ctor()")]
    [InlineData("Program.Patterns()", "Filled.Add(int)")]
    [InlineData("Program.Patterns()", "Pinned.GetPinnableReference()")]
    [InlineData("Program.Operators()", "Number.op_Implicit(int)")]
    [InlineData("Program.Operators()", "Number.op_Addition(Number,Number)")]
    [InlineData("Program.Operators()", "Number.op_UnaryNegation(Number)")]
    [InlineData("Program.Operators()", "Number.op_Increment(Number)")]
    [InlineData("Program.Operators()", "Number.op_BitwiseAnd(Number,Number)")]
    [InlineData("Program.Operators()", "Number.op_False(Number)")]
    [InlineData("Program.Operators()", "Number.op_True(Number)")]
    [InlineData("Program.Operators()", "Number.op_Multiply(Number,Number)")]
    [InlineData("Program.Operators()", "Number.op_Explicit(Number)")]
    [InlineData("Program.Accessors()", "Holder.get_N()")]
    [InlineData("Program.Accessors()", "Holder.set_N(int)")]
    [InlineData("Program.Accessors()", "Holder.get_Name()")]
    [InlineData("Program.Accessors()", "Holder.set_Name(string)")]
    [InlineData("Program.Writes(Holder)", "Holder.set_Name(string)")]
    [InlineData("Program.Writes(Holder)", "Holder.set_N(int)")]
    public void Methods_ListTheCallTheCompilerAdds(string caller, string target) => Assert.True(Calls(CSharpSlice.Value, caller, target),
        $"{caller} -> {target}; rows of the caller: {string.Join("; ", CSharpSlice.Value.MethodCalls!.Where(call => Short(call.SourceId) == caller).Select(call => Short(call.TargetId)))}");

    [Fact]
    public void Methods_AddNoCallTheCompilerDoesNotMake()
    {
        var calls = CSharpSlice.Value.MethodCalls!;
        var targets = calls.Select(call => Short(call.TargetId)).ToList();
        Assert.DoesNotContain("Plain.Dispose()", targets);
        Assert.DoesNotContain(targets, target => target.StartsWith("System.Object..ctor", StringComparison.Ordinal));
        Assert.DoesNotContain(targets, target => target.StartsWith("System.IO.MemoryStream.Dispose", StringComparison.Ordinal) || target.StartsWith("System.IO.Stream.Dispose", StringComparison.Ordinal));
        Assert.DoesNotContain(targets, target => target.StartsWith("System.Collections.Generic.List<int>.GetEnumerator", StringComparison.Ordinal) || target.StartsWith("System.DateTime.op_Addition", StringComparison.Ordinal) || target.StartsWith("System.Decimal.op_", StringComparison.Ordinal));
        // `: this(...)` runs the base constructor through the constructor it chains to, a
        // written `: base()` has its own row only, and a struct's `with` copies bits.
        Assert.False(Calls(CSharpSlice.Value, "Chained..ctor()", "Base..ctor()"));
        Assert.Single(calls, call => Short(call.SourceId) == "Explicit..ctor()" && Short(call.TargetId) == "Base..ctor()");
        Assert.Single(calls, call => Short(call.SourceId) == "Split..ctor()" && Short(call.TargetId) == "Base..ctor()");
        Assert.DoesNotContain(targets, target => target.StartsWith("Value..ctor(Value)", StringComparison.Ordinal));
        // Nothing inside nameof is read, and an assignment alone reads nothing.
        Assert.DoesNotContain(calls, call => call.LineNumber == CSharpProgram.Split('\n').ToList().FindIndex(line => line.Contains("nameof(holder.Name)", StringComparison.Ordinal)) + 1 && call.CallType == CallType.PropertyGet);
        Assert.False(Calls(CSharpSlice.Value, "Program.Writes(Holder)", "Holder.get_Name()"));
        Assert.False(Calls(CSharpSlice.Value, "Program.Writes(Holder)", "Holder.get_N()"));
    }

    [Fact]
    public void Methods_PlaceImplicitBaseCallsAtTheConstructorOrTypeName()
    {
        var lines = CSharpTypes.Split('\n');
        foreach (var (caller, declared) in new[] { ("Generated..ctor()", "Generated : Base"), ("Written..ctor(int)", "public Written(int x)"), ("Primary..ctor(int)", "Primary(int x)") })
        {
            var row = Assert.Single(CSharpSlice.Value.MethodCalls!, call => Short(call.SourceId) == caller);
            var line = lines[row.LineNumber - 1];
            Assert.StartsWith(declared, line[(row.ColumnNumber - 1)..], StringComparison.Ordinal);
            Assert.Contains("compiler adds", row.Evidence[0].Description, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Methods_ReadAPartialConstructorsBaseCallFromItsImplementingPart()
    {
        var slice = Slice(
            ("App.csproj", Project)
            , ("Declared.cs", """
                namespace Shapes;

                public class Sized { public Sized() { } public Sized(int size) { } }
                public partial class Explicit : Sized { public partial Explicit(); }
                public partial class Implicit : Sized { public partial Implicit(); }
                """)
            , ("Implemented.cs", """
                namespace Shapes;

                public partial class Explicit { public partial Explicit() : base(5) { } }
                public partial class Implicit { public partial Implicit() { } }
                """)
        );

        Assert.Equal(new[] { "Sized..ctor(int)" }, Targets(slice, "Explicit..ctor()"));
        Assert.Equal(new[] { "Sized..ctor()" }, Targets(slice, "Implicit..ctor()"));
    }

    [Fact]
    public void Methods_GiveAFieldInitializersCallToTheConstructorAPartialConstructorChainsTo()
    {
        var slice = Slice(
            ("App.csproj", Project)
            , ("Declared.cs", """
                namespace Shapes;

                public static class Counter { public static int Next() => 1; }
                public partial class Chained
                {
                    private readonly int _number = Counter.Next();
                    public partial Chained();
                    public Chained(int number) { }
                }
                """)
            , ("Implemented.cs", """
                namespace Shapes;

                public partial class Chained { public partial Chained() : this(5) { } }
                """)
        );

        Assert.Equal(new[] { "Chained..ctor(int)" }, Callers(slice, "Counter.Next()"));
    }

    private const string RuntimeImplemented = "[MethodImpl(MethodImplOptions.InternalCall)]";

    [Theory]
    [InlineData("public Shape() { }", new[] { "Base..ctor()" })]
    [InlineData(RuntimeImplemented + " public Shape() { }", new[] { "Base..ctor()" })]
    [InlineData(RuntimeImplemented + " public extern Shape();", new string[0])]
    [InlineData("public extern Shape();", new string[0])]
    public void Methods_GiveAConstructorWithoutABodyNoBaseCall(string constructor, string[] calls)
    {
        var slice = Slice(
            ("App.csproj", Project)
            , ("Shape.cs", $$"""
                using System.Runtime.CompilerServices;

                namespace Shapes;

                public class Base { public Base() { } }
                public class Shape : Base { {{constructor}} }
                """)
        );

        Assert.Equal(calls, Targets(slice, "Shape..ctor()"));
    }

    [Fact]
    public void Methods_GiveAPartialConstructorWhoseImplementingPartIsExternNoBaseCall()
    {
        var slice = Slice(
            ("App.csproj", Project)
            , ("Declared.cs", """
                namespace Shapes;

                public class Base { public Base() { } }
                public partial class Shape : Base { public partial Shape(); }
                """)
            , ("Implemented.cs", $$"""
                using System.Runtime.CompilerServices;

                namespace Shapes;

                public partial class Shape { {{RuntimeImplemented}} public extern partial Shape(); }
                """)
        );

        Assert.Empty(Targets(slice, "Shape..ctor()"));
    }

    [Theory]
    [InlineData("", new[] { "Base..ctor()" })]
    [InlineData("<MethodImpl(MethodImplOptions.InternalCall)>", new string[0])]
    [InlineData("<MethodImpl(MethodCodeType:=MethodCodeType.Runtime)>", new string[0])]
    public void Methods_GiveAVisualBasicConstructorWithoutABodyNoBaseCall(string attribute, string[] calls)
    {
        var slice = Slice(
            ("App.vbproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Library</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <RootNamespace></RootNamespace>
                  </PropertyGroup>
                </Project>
                """)
            , ("Shape.vb", $$"""
                Imports System.Runtime.CompilerServices

                Public Class Base
                    Public Sub New()
                    End Sub
                End Class

                Public Class Shape
                    Inherits Base

                    {{attribute}}
                    Public Sub New()
                    End Sub
                End Class
                """)
        );

        Assert.Equal(calls, Targets(slice, "Shape..ctor()"));
    }

    [Fact]
    public void Methods_GiveAVirtualImplicitCallItsDispatchCandidates()
    {
        Assert.Contains(CSharpSlice.Value.MethodCalls!, call => call.EvidenceKind == AnalysisEvidenceKind.SourceRoslynVirtualCandidate
            && Short(call.SourceId) == "Program.Disposals()" && Short(call.TargetId) == "Stream2.Dispose()");
    }

    [Fact]
    public void DeadCode_KeepsOutWhatTheCompilerAndTheRuntimeRun()
    {
        var dead = CSharpSlice.Value.DeadCode!.Select(entry => Short(entry.NodeId)).ToList();
        foreach (var live in new[]
                 {
                     "Base..ctor()", "Res.Dispose()", "Items.GetEnumerator()", "Awaitable.GetAwaiter()", "Point.Deconstruct(int&,Inner&)",
                     "Rec..ctor(Rec)", "Rec.Copied()", "Lazy1.Init()", "Lazy1.Deeper()"
                 })
        {
            Assert.DoesNotContain(live, dead);
        }

        Assert.DoesNotContain(dead, id => id.Contains("..cctor()", StringComparison.Ordinal));
        // A type nothing uses does not run its static constructor, and a member nothing calls stays listed.
        Assert.Contains("Never.Setup()", dead);
        Assert.Contains("Never.Unused()", dead);
        Assert.Contains("Plain.Dispose()", dead);
        // A generated constructor is no written code, even one nothing creates.
        Assert.DoesNotContain("Unmade..ctor()", dead);
    }

    [Fact]
    public void Methods_ListTheCallsVisualBasicAdds()
    {
        var slice = Slice(
            ("App.vbproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <OutputType>Exe</OutputType>
                    <TargetFramework>net11.0</TargetFramework>
                    <RootNamespace></RootNamespace>
                  </PropertyGroup>
                </Project>
                """),
            ("Program.vb", """
                Imports System
                Imports System.Threading.Tasks

                Public Class Base
                    Public Sub New()
                    End Sub
                End Class

                Public Class Generated
                    Inherits Base
                End Class

                Public Class Written
                    Inherits Base
                    Public Sub New(x As Integer)
                        Console.WriteLine(x)
                    End Sub
                End Class

                Public Class Explicit1
                    Inherits Base
                    Public Sub New()
                        MyBase.New()
                    End Sub
                End Class

                Public Class Named
                    Inherits Base
                    Public Sub New(provider As IServiceProvider)
                    End Sub
                End Class

                Public Class Res
                    Implements IDisposable
                    Public Sub Close() Implements IDisposable.Dispose
                    End Sub
                End Class

                Public Class Items
                    Public Function GetEnumerator() As Enumerator
                        Return New Enumerator()
                    End Function
                End Class

                Public Class Enumerator
                    Public Function MoveNext() As Boolean
                        Return False
                    End Function
                    Public ReadOnly Property Current As Integer
                        Get
                            Return 0
                        End Get
                    End Property
                End Class

                Public Structure Number
                    Public Shared Widening Operator CType(x As Integer) As Number
                        Return Nothing
                    End Operator
                    Public Shared Operator +(a As Number, b As Number) As Number
                        Return a
                    End Operator
                End Structure

                Public Class Holder
                    Public Property N As Integer
                End Class

                Module Program
                    Sub Main()
                        Using r As New Res()
                        End Using
                        For Each item In New Items()
                        Next
                        Dim n As Number = 5
                        n = n + n
                        Dim holder As New Holder()
                        Console.WriteLine(NameOf(holder.N))
                        holder.N += 1
                        Dim g As New Generated()
                        Dim w As New Written(1)
                        Dim e As New Explicit1()
                    End Sub
                End Module
                """));

        // A constructor's calls hang on the node of its declaration, whatever its parameter types.
        Assert.Single(slice.CallGraph!.Nodes, node => node.Id.StartsWith("Named..ctor(", StringComparison.Ordinal));
        var missing = new[]
            {
                ("Generated..ctor()", "Base..ctor()"), ("Written..ctor(Integer)", "Base..ctor()"), ("Program.Main()", "Res.Close()"),
                ("Program.Main()", "Items.GetEnumerator()"), ("Program.Main()", "Enumerator.MoveNext()"), ("Program.Main()", "Enumerator.get_Current()"),
                ("Program.Main()", "Number.op_Implicit(Integer)"), ("Program.Main()", "Number.op_Addition(Number,Number)"),
                ("Program.Main()", "Holder.get_N()"), ("Program.Main()", "Holder.set_N(Integer)")
            }
            .Where(expected => !Calls(slice, expected.Item1, expected.Item2))
            .ToList();
        Assert.True(missing.Count == 0, $"missing {string.Join("; ", missing)}; rows: {string.Join("; ", slice.MethodCalls!.Select(call => $"{Short(call.SourceId)} -> {Short(call.TargetId)}"))}");
        Assert.Single(slice.MethodCalls!, call => Short(call.SourceId) == "Written..ctor(Integer)" && Short(call.TargetId) == "Base..ctor()");
        Assert.Single(slice.MethodCalls!, call => Short(call.SourceId) == "Explicit1..ctor()" && Short(call.TargetId) == "Base..ctor()");
        Assert.Single(slice.MethodCalls!, call => Short(call.TargetId) == "Holder.get_N()");
    }
}
