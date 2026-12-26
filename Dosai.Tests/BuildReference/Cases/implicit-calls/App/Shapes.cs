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
public class Controller : Microsoft.AspNetCore.Mvc.ControllerBase { }
public record Derived(int Y) : Rec(Y);
public class Sized { public Sized() { } public Sized(int x) { } }
public partial class PartialWritten : Base { public partial PartialWritten(); }
public partial class PartialWritten { public partial PartialWritten() { } }
public partial class PartialExplicit : Sized { public partial PartialExplicit(); }
public partial class PartialExplicit { public partial PartialExplicit() : base(1) { } }
public partial class PartialChained : Base { public partial PartialChained(); public PartialChained(int x) { } }
public partial class PartialChained { public partial PartialChained() : this(1) { } }
public class OfExtern : Base { [MethodImpl(MethodImplOptions.InternalCall)] public extern OfExtern(); }
