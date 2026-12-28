using System.Text.RegularExpressions;
using Depscan.DataFlow;
using Depscan;
using Xunit;

namespace Dosai.Tests;

// The calls that hand nothing to a catch because no exception they raise holds their operands,
// most of them written by the compiler. Every _NO method passes input to one of them inside a try,
// and every _YES method is a neighbour that does raise what it is given. One source is analyzed as
// source, as a Release build and as a Debug build.
public sealed partial class OperandSafeMemberTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.Diagnostics;
        using System.Globalization;
        using System.Runtime.CompilerServices;
        using System.Runtime.InteropServices;
        using System.Text;
        using System.Text.Unicode;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.VisualBasic;
        using Microsoft.VisualBasic.CompilerServices;

        public enum Color { Red }
        public struct Money { public int Cents; public Money(int cents) { Cents = cents;
            } public override string ToString() => throw new Exception(Cents.ToString()); }
        public struct Item : IEquatable<Item> { public string Name; public Item(string name) { Name = name;
            } public bool Equals(Item other) => throw new Exception(Name); }
        public struct Rate
        {
            public int Value;
            public Rate(int value) { Value = value; }
            public static Rate operator +(Rate left, Rate right) => throw new Exception(left.Value.ToString());
            public static bool operator >(Rate left, int right) => throw new Exception(left.Value.ToString());
            public static bool operator <(Rate left, int right) => false;
        }
        public struct Factor
        {
            public static System.Numerics.BigInteger operator *(System.Numerics.BigInteger left, Factor right) =>
                throw new Exception(left.ToString());
            public static TimeSpan operator -(DateTime left, Factor right) => throw new Exception(left.ToString());
        }
        [InterpolatedStringHandler] public ref struct Own
        {
            public Own(int literalLength, int formattedCount) { }
            public void AppendLiteral(string text) { }
            public void AppendFormatted<T>(T value) => throw new Exception(value!.ToString());
        }
        public class Loud
        {
            private readonly string _name;
            public Loud(string name) { _name = name; }
            public override string ToString() => throw new Exception(_name);
        }
        public class Telling : IFormatProvider, ICustomFormatter
        {
            public object? GetFormat(Type? type) => type == typeof(ICustomFormatter) ? this : null;
            public string Format(string? format, object? value, IFormatProvider? provider) =>
                throw new Exception($"{value}");
        }
        public class Named : IFormatProvider
        {
            private readonly string _name;
            public Named(string name) { _name = name; }
            public object? GetFormat(Type? type) => throw new Exception(_name);
        }
        public class Report(IFormatProvider? provider)
        {
            public void OwnProviderInConstructor_YES() { var t = Console.ReadLine(); try {
                var a = string.Format(provider, "{0}", t); } catch (Exception e) { Process.Start(e.Message); } }
            public void OwnProviderOrDefault_YES() { var t = Console.ReadLine();
                provider ??= CultureInfo.InvariantCulture; try { var a = string.Format(provider, "{0}", t);
                } catch (Exception e) { Process.Start(e.Message); } }
            private void Restore(IFormatProvider given) => provider = given;
            public void OwnProviderFromAnotherMethod_YES(IFormatProvider given) { var t = Console.ReadLine();
                provider = CultureInfo.InvariantCulture; Restore(given); try {
                var a = string.Format(provider, "{0}", t); } catch (Exception e) { Process.Start(e.Message); } }
        }
        [InlineArray(2)] public struct Pair { private string _first; }

        public static class Program
        {
            public static void Main() { }
            static string Input() => Console.ReadLine()!;
            static void Own([InterpolatedStringHandlerArgument] Own text) { }

            static void DecimalOperator_NO() { decimal total = Input().Length;
                try { if (total > 100) Environment.ExitCode = 1; var sum = total + 1m; var minus = -total;
                var back = (int)total; total++; } catch (Exception e) { Process.Start(e.Message); } }
            static void DecimalArithmetic_NO() { decimal d = Input().Length; try { var a = decimal.Add(d, d);
                var b = decimal.Subtract(d, d); var c = decimal.Multiply(d, d); var f = decimal.Divide(d, d);
                var g = decimal.Remainder(d, d); var h = decimal.Negate(d); var i = decimal.Compare(d, d);
                var j = new decimal((double)d); } catch (Exception e) { Process.Start(e.Message); } }
            static void DecimalParse_YES() { var t = Input(); try { var d = decimal.Parse(t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void ConvertNumber_NO() { decimal d = Input().Length; try { var i = Convert.ToInt32(d);
                var b = Convert.ToByte(i); } catch (Exception e) { Process.Start(e.Message); } }
            static void ConvertText_YES() { var t = Input(); try { var i = Convert.ToInt32(t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void MathRounding_NO() { double d = Input().Length; try { var a = Math.Round(d);
                var b = Math.Floor(d); var c = Math.Ceiling(d); var f = Math.Truncate(d); var g = Math.Pow(d, 2);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void MathClamp_YES() { var n = Input().Length; try { var a = Math.Clamp(1, n, 2);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void DateOperator_NO() { var day = new DateTime(Input().Length); var span = day - day;
                try { var a = day + span; var b = day > day; var c = DateTime.Compare(day, day); var d = span + span;
                DateTimeOffset o = day; var f = o - o; } catch (Exception e) { Process.Start(e.Message); } }
            static void DateOnlyOperator_NO() { var day = DateOnly.FromDayNumber(Input().Length);
                var time = new TimeOnly((long)Input().Length); try { var a = day > day; var b = time > time;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void ValueOperator_NO() { var t = Input(); var g = new Guid(t); var day = new DateTime(t.Length);
                Int128 wide = t.Length;
                UInt128 more = (uint)t.Length; Half half = (Half)t.Length;
                try { var negated = -(day - day); wide++; var narrow = (int)half; var whole = (long)wide;
                var a = g == g; var b = wide + wide;
                var c = more + more; var d = half + half; } catch (Exception e) { Process.Start(e.Message); } }
            static void TypeAndDelegate_NO() { var t = Input(); var type = t.GetType();
                Func<string> one = t.ToString; try { var a = type == typeof(int); Func<string> other = t.Trim;
                var b = one == other; } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnOperator_YES(Rate request) { var r = request; try { var sum = r + r;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnComparison_YES(Rate request) { var r = request; try { if (r > 1) Environment.ExitCode = 1;
                } catch (Exception e) { Process.Start(e.Message); } }

            static void AnonymousType_NO() { var t = Input(); try { var row = new { Name = t, Count = t.Length };
                } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatChar_NO() { var letter = Input()[0]; try { var line = "got " + letter;
                var both = letter + "x" + letter; } catch (Exception e) { Process.Start(e.Message); } }
            static void SpanIsText_NO() { var t = Input(); try { if (t.AsSpan() is "a") Environment.ExitCode = 1;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void SpanSlices_NO() { var t = Input(); var n = t.Length; var array = t.ToCharArray();
                try { var a = t.AsSpan(n); var b = t.AsSpan(n, n); var c = a.Slice(n); var d = a[n];
                var f = new ReadOnlySpan<char>(array); var g = new Span<char>(array); var h = g.Slice(n);
                ref var i = ref g[n]; } catch (Exception e) { Process.Start(e.Message); } }
            static void SpanEquality_NO() { var t = Input(); var chars = t.ToCharArray();
                try { var a = MemoryExtensions.SequenceEqual<char>(chars.AsSpan(), t.AsSpan());
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnElementEquality_YES(Item[] request) { var items = request;
                try { var a = items.AsSpan().SequenceEqual(items.AsSpan());
                } catch (Exception e) { Process.Start(e.Message); } }
            static void IndexAndRange_NO() { var n = Input().Length; try { var i = new Index(n, true);
                var j = Index.FromStart(n); var k = Index.FromEnd(n); var r = new Range(i, j);
                var s = Range.StartAt(k); var u = Range.EndAt(k); var o = i.GetOffset(n);
                var p = r.GetOffsetAndLength(n); } catch (Exception e) { Process.Start(e.Message); } }
            static void InlineArray_NO() { var t = Input(); var n = t.Length; try { var pair = new Pair();
                pair[0] = t; var x = pair[n]; Span<string> all = pair;
                foreach (var item in pair) { } } catch (Exception e) { Process.Start(e.Message); } }
            static void MemoryHelpers_NO() { var t = Input(); var list = new List<string> { t };
                try { ref var same = ref Unsafe.As<string, object>(ref t); ref var again = ref Unsafe.AsRef(in t);
                ref var next = ref Unsafe.Add(ref t, 0); var a = MemoryMarshal.CreateSpan(ref t, 1);
                var b = MemoryMarshal.CreateReadOnlySpan(ref t, 1); var c = CollectionsMarshal.AsSpan(list);
                CollectionsMarshal.SetCount(list, t.Length);
                var d = RuntimeHelpers.GetObjectValue(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void Locks_NO() { object t = Input();
                try { var taken = false; Monitor.Enter(t, ref taken); Monitor.Exit(t); var again = Monitor.TryEnter(t);
                lock (t) { Environment.ExitCode = 1; } } catch (Exception e) { Process.Start(e.Message); } }
            static void Nullables_NO() { int? m = Input().Length; try { var a = m.GetValueOrDefault(); int? b = m;
                var c = new int?(a); var d = m + 1; } catch (Exception e) { Process.Start(e.Message); } }

            static void EnumText_NO() { var day = (DayOfWeek)Input().Length; var color = (Color)Input().Length;
                try { var a = $"on {day} in {color}"; var b = "on " + day; var c = color.ToString();
                var d = "in " + color; } catch (Exception e) { Process.Start(e.Message); } }
            static void NullableText_NO() { int? m = Input().Length; Color? color = (Color)Input().Length;
                try { var a = $"got {m} {color}"; var b = "got " + m; var c = m.ToString(); var d = "in " + color;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void GuidText_NO() { var id = new Guid(Input()); try { var a = $"order {id}";
                var b = "order " + id; var c = id.ToString(); } catch (Exception e) { Process.Start(e.Message); } }
            static void FormattedText_NO() { var id = new Guid(Input()); var n = Input().Length;
                var day = new DateTime(n); DateTimeOffset o = day; var only = DateOnly.FromDateTime(day);
                try { var a = id.ToString("N"); var b = day.ToString("yyyy-MM-dd"); var c = n.ToString("D5");
                var d = ((Color)n).ToString("G"); var f = o.ToString("o", CultureInfo.InvariantCulture);
                var g = only.ToString(CultureInfo.InvariantCulture);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void FormattedTextParsed_YES() { var t = Input(); try { var a = int.Parse(t).ToString("D5");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void DateText_NO() { var day = new DateTime(Input().Length); var span = day - day;
                DateTimeOffset o = day; var only = DateOnly.FromDateTime(day); var time = TimeOnly.FromDateTime(day);
                try { var a = $"{day} {span} {o} {only} {time}"; var b = "on " + day; var c = "for " + span;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void NativeText_NO() { nint a = Input().Length; nuint b = (uint)Input().Length;
                try { var x = $"{a} {b}"; var y = "at " + a; var z = b.ToString();
                } catch (Exception e) { Process.Start(e.Message); } }
            static void WideText_NO() { Int128 a = Input().Length; UInt128 b = (uint)Input().Length;
                Half c = (Half)Input().Length; System.Numerics.BigInteger d = Input().Length;
                var f = new System.Text.Rune(Input()[0]); try { var x = $"{a} {b} {c} {d} {f}";
                } catch (Exception e) { Process.Start(e.Message); } }
            static void PrimitiveText_NO() { var t = Input(); sbyte a = (sbyte)t.Length; byte b = (byte)t.Length;
                short c = (short)t.Length; ushort d = (ushort)t.Length; uint f = (uint)t.Length; long g = t.Length;
                ulong h = (ulong)t.Length; float i = t.Length; double j = t.Length; decimal k = t.Length;
                char l = t[0]; var on = t == "on";
                try { var x = $"{a} {b} {c} {d} {f} {g} {h} {i} {j} {k} {l} {on} {t.Length}";
                } catch (Exception e) { Process.Start(e.Message); } }
            static void StructText_YES(Money request) { var money = request; try { var a = $"paid {money}";
                } catch (Exception e) { Process.Start(e.Message); } }
            static void StructConcat_YES(Money request) { var money = request; try { var a = "paid " + money;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void NullableStructText_YES(Money? request) { var money = request; try { var a = $"paid {money}";
                } catch (Exception e) { Process.Start(e.Message); } }
            static void NullableStructConcat_YES(Money? request) { var money = request;
                try { var a = "paid " + money; } catch (Exception e) { Process.Start(e.Message); } }

            static void CreatedText_NO() { var on = Input() == "on"; Span<char> buffer = stackalloc char[64];
                try { var a = string.Create(CultureInfo.InvariantCulture, $"is it on? {on}");
                var b = string.Create(CultureInfo.InvariantCulture, buffer, $"is it on? {on}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void BuilderText_NO() { var n = Input().Length; var line = new StringBuilder();
                try { line.Append($"got {n}"); line.AppendLine($"got {n}");
                line.Append(CultureInfo.InvariantCulture, $"got {n}"); line.Append($"again {n}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void SpanWriters_NO() { var n = Input().Length; var chars = Input().ToCharArray();
                var bytes = new byte[64]; bytes[0] = (byte)n;
                try { var a = chars.AsSpan().TryWrite($"got {n}", out var written);
                var b = Utf8.TryWrite(bytes, $"got {n}", out var more);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void FormatObjectLater_NO() { object t = Input();
                try { var a = FormattableStringFactory.Create("{0}", t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void BuilderObject_YES(Money request) { var money = request; var line = new StringBuilder();
                try { line.Append($"paid {money}"); } catch (Exception e) { Process.Start(e.Message); } }
            static void CreatedObject_YES(Money request) { var money = request;
                try { var a = string.Create(CultureInfo.InvariantCulture, $"paid {money}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnHandler_YES() { var n = Input().Length; try { Own($"got {n}");
                } catch (Exception e) { Process.Start(e.Message); } }

            static void ConcatObject_YES() { var loud = new Loud(Input());
                try { var a = string.Concat((object)loud); } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatObjects_YES() { var loud = new Loud(Input());
                try { var a = string.Concat((object)loud, 1); } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatSequence_YES() { var all = new List<Loud> { new Loud(Input()) };
                try { var a = string.Concat(all); } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatTexts_NO(string[] request) { var all = request; var t = Input();
                try { var a = string.Concat(all); var b = string.Concat(t, t, t, t, t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void ConcatPlain_NO() { var t = Input(); var n = t.Length; var day = (DayOfWeek)n;
                try { var a = string.Concat((object)n, t); var b = string.Concat((object)day, (object)n, t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void FormatPlain_NO() { var t = Input(); var n = t.Length; int? maybe = n;
                try { var a = string.Format("{0}", n); var b = string.Format("{0} {1}", t, maybe);
                var c = string.Format("{0} {1} {2}", (Color)n, t, n);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void FormatObject_YES() { var loud = new Loud(Input());
                try { var a = string.Format("{0}", loud); } catch (Exception e) { Process.Start(e.Message); } }
            static void FormatProvided_YES(IFormatProvider provider) { var n = Input().Length;
                try { var a = string.Format(provider, "{0}", n); } catch (Exception e) { Process.Start(e.Message); } }
            static void FrameworkProvider_NO(CultureInfo culture) { var n = Input().Length;
                try { var a = string.Format(CultureInfo.InvariantCulture, "{0}", n);
                var b = string.Format((IFormatProvider?)null, "{0}", n);
                var c = string.Create(NumberFormatInfo.InvariantInfo, $"got {n}"); var d = Convert.ToString(n, culture);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderCreate_YES() { var t = Input(); try {
                var a = string.Create(new Telling(), $"got {t}"); } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderAppend_YES() { var t = Input(); var line = new StringBuilder(); try {
                line.Append(new Telling(), $"got {t}"); } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderWrite_YES() { var t = Input(); var chars = new char[64]; try {
                var a = chars.AsSpan().TryWrite(new Telling(), $"got {t}", out var written);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void AnyProviderCreate_YES(IFormatProvider provider) { var t = Input(); try {
                var a = string.Create(provider, $"got {t}"); } catch (Exception e) { Process.Start(e.Message); } }
            static void ChosenProviderCreate_YES(CultureInfo culture) { var t = Input(); try {
                var a = string.Create(t.Length > 3 ? culture : new Telling(), $"got {t}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void ProviderThatRaises_YES() { var named = new Named(Input()); try { var a = 5.ToString(named);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderHandler_YES() { var t = Input(); try {
                var handler = new DefaultInterpolatedStringHandler(4, 1, new Telling()); handler.AppendFormatted(t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void StringAfterOwnProvider_NO() { var t = Input(); var n = t.Length;
                var a = string.Create(new Telling(), $"{1}"); try { var b = $"got {t} {n}";
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderFound_YES(Dictionary<string, IFormatProvider> known) { var t = Input();
                if (!known.TryGetValue("own", out var provider)) provider = CultureInfo.InvariantCulture;
                try { var a = string.Create(provider, $"got {t}"); } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderInCatch_YES(IFormatProvider given) { var t = Input(); var own = given; try { try {
                int.Parse("a"); } catch (FormatException) { var a = string.Create(own, $"got {t}"); }
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnThenFrameworkProvider_NO() { var t = Input(); var line = new StringBuilder();
                line.Append(new Telling(), $"{1}"); try { line.Append(CultureInfo.InvariantCulture, $"got {t}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void FrameworkProviderManyParts_NO() { var line = new StringBuilder(Input()); try {
                line.Append(CultureInfo.InvariantCulture, $"{0} {1} {2} {3} {4} {5} {6} {7} {8} {9} {10} {11} {12}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static IEnumerable<string> OwnProviderOverYield_YES() { var t = Input();
                IFormatProvider own = new Telling(); yield return "a"; try { var a = string.Format(own, "{0}", t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static IEnumerable<string> OwnOrFrameworkProviderOverYield_YES() { var t = Input();
                IFormatProvider own = new Telling(); yield return "a";
                if (t.Length > 9) own = CultureInfo.InvariantCulture; try { var a = string.Format(own, "{0}", t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static async Task OwnProviderAwaited_YES() { var t = Input(); var line = new StringBuilder(); try {
                line.Append(new Telling(), $"got {t} {await Task.FromResult(1)}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static async Task FrameworkProviderAwaited_NO() { var t = Input(); var line = new StringBuilder(); try {
                line.Append(CultureInfo.InvariantCulture, $"got {t} {await Task.FromResult(1)}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderSetInFinally_YES(IFormatProvider given) { var t = Input();
                IFormatProvider own = CultureInfo.InvariantCulture;
                try { Environment.ExitCode = 1; } finally { own = given; }
                try { var a = string.Format(own, "{0}", t); } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderBehindAnAlias_YES() { var t = Input(); IFormatProvider own = new Telling();
                ref var alias = ref own; own = CultureInfo.InvariantCulture; alias = new Telling(); try {
                var a = string.Format(own, "{0}", t); } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnProviderLongPart_YES() { var t = Input(); var n = t.Length; try {
                var a = string.Create(new Telling(), $"{(n > 11 ? t + "a" : n > 10 ? t + "b" : n > 9 ? t + "c"
                : n > 8 ? t + "d" : n > 7 ? t + "e" : n > 6 ? t + "f" : n > 5 ? t + "g" : n > 4 ? t + "h"
                : n > 3 ? t + "i" : n > 2 ? t + "j" : n > 1 ? t + "k" : t)}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void FrameworkProviderLongPart_NO() { var t = Input(); var n = t.Length; try {
                var a = string.Create(CultureInfo.InvariantCulture, $"{(n > 11 ? t + "a" : n > 10 ? t + "b"
                : n > 9 ? t + "c" : n > 8 ? t + "d" : n > 7 ? t + "e" : n > 6 ? t + "f" : n > 5 ? t + "g"
                : n > 4 ? t + "h" : n > 3 ? t + "i" : n > 2 ? t + "j" : n > 1 ? t + "k" : t)}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void HandlerFromAnotherMethod_YES(ref DefaultInterpolatedStringHandler handler) { var t = Input();
                var a = string.Create(CultureInfo.InvariantCulture, $"{1}"); try { handler.AppendFormatted(t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void HandlerBehindAnAlias_YES() { var t = Input();
                var handler = new DefaultInterpolatedStringHandler(0, 1, CultureInfo.InvariantCulture);
                ref var alias = ref handler; alias = new DefaultInterpolatedStringHandler(0, 1, new Telling()); try {
                handler.AppendFormatted(t); } catch (Exception e) { Process.Start(e.Message); } }
            static void EitherHandler_YES(bool isOwn) { var t = Input();
                var own = new DefaultInterpolatedStringHandler(0, 1, new Telling());
                var plain = new DefaultInterpolatedStringHandler(0, 1, CultureInfo.InvariantCulture); try {
                (isOwn ? ref own : ref plain).AppendFormatted(t); } catch (Exception e) { Process.Start(e.Message); } }
            static async Task AnyProviderAwaited_YES(IFormatProvider provider) { var t = Input();
                var line = new StringBuilder(); try { line.Append(provider, $"got {t} {await Task.FromResult(1)}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static async Task OwnProviderFoundAwaited_YES(Dictionary<string, IFormatProvider> known) { var t = Input();
                if (!known.TryGetValue("own", out var provider)) provider = CultureInfo.InvariantCulture;
                await Task.Yield(); try { var a = string.Format(provider, "{0}", t);
                } catch (Exception e) { Process.Start(e.Message); } }
            static async Task OwnProviderAroundAnotherString_YES() { var t = Input(); var line = new StringBuilder();
                var inner = new StringBuilder(); try { line.Append(new Telling(),
                $"{await Task.FromResult(inner.Append(CultureInfo.InvariantCulture,
                $"{await Task.FromResult(1)}"))} {t}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static async Task OwnThenFrameworkProviderAwaited_NO() { var t = Input(); var line = new StringBuilder();
                line.Append(new Telling(), $"{1} {await Task.FromResult(1)}"); try {
                line.Append(CultureInfo.InvariantCulture, $"got {t} {await Task.FromResult(1)}");
                } catch (Exception e) { Process.Start(e.Message); } }
            static void TryEnterTimeout_YES() { var n = Input().Length; var gate = new object();
                try { Monitor.TryEnter(gate, n); } catch (Exception e) { Process.Start(e.Message); } }
            static void TryEnterTimeSpan_YES() { var span = TimeSpan.FromTicks(Input().Length); var gate = new object();
                var taken = false;
                try { Monitor.TryEnter(gate, span, ref taken); } catch (Exception e) { Process.Start(e.Message); } }
            static void BigAndRuneOperator_NO() { System.Numerics.BigInteger d = Input().Length;
                var rune = new System.Text.Rune(Input()[0]);
                try { var a = d / 1; var b = d * d; var c = (int)d; var f = rune == rune;
                } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnAfterBigOperators_YES() { System.Numerics.BigInteger count = Input().Length;
                try { var cost = (count + 1 + 2) * new Factor(); } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnAfterLaterOperand_YES() { System.Numerics.BigInteger one = 1; var n = Input().Length;
                try { var cost = (one + 2 + n) * new Factor(); } catch (Exception e) { Process.Start(e.Message); } }
            static void OwnAfterDateOperators_YES() { var day = new DateTime(Input().Length);
                var hour = TimeSpan.FromHours(1); try { var gap = day + hour + hour - new Factor();
                } catch (Exception e) { Process.Start(e.Message); } }
            static void VisualBasicHelpers_NO() { var t = Input(); decimal d = t.Length; double x = t.Length;
                object boxed = t; Array from = new[] { t }; var failure = new Exception(t);
                try { var a = Operators.CompareString(t, "a", false);
                var b = LikeOperator.LikeString(t, "a*", CompareMethod.Binary);
                ObjectFlowControl.CheckForSyncLockOnValueType(boxed); ProjectData.SetProjectError(failure);
                StringType.MidStmtStr(ref t, 1, 1, "z");
                var c = Utils.CopyArray(from, new string[1]); var f = Conversions.ToString(d);
                var g = Conversion.Int(d); var h = Conversion.Fix(x);
                } catch (Exception e) { Process.Start(e.Message); } }
            static void VisualBasicConversion_YES() { var t = Input(); try { var a = Conversions.ToInteger(t);
                } catch (Exception e) { Process.Start(e.Message); } }
        }
        """;

    private const string VisualBasicSource = """
        Imports System
        Imports System.Diagnostics

        Public Structure Money
            Public Cents As Integer
            Public Sub New(cents As Integer)
                Me.Cents = cents
            End Sub
            Public Overrides Function ToString() As String
                Throw New Exception(Cents.ToString())
            End Function
        End Structure

        Public Structure Rate
            Public Value As Integer
            Public Sub New(value As Integer)
                Me.Value = value
            End Sub
            Public Shared Operator +(left As Rate, right As Rate) As Rate
                Throw New Exception(left.Value.ToString())
            End Operator
        End Structure

        Public Module Program
            Public Sub Main()
            End Sub

            Sub TextEquals_NO()
                Dim t = Console.ReadLine()
                Try
                    If t = "a" OrElse t < "b" Then Environment.ExitCode = 1
                    Select Case t
                        Case "a", "b"
                            Environment.ExitCode = 2
                    End Select
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub TextLike_NO()
                Dim t = Console.ReadLine()
                Try
                    If t Like "a*" Then Environment.ExitCode = 1
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub LockObject_NO()
                Dim gate As Object = Console.ReadLine()
                Try
                    SyncLock gate
                        Environment.ExitCode = 1
                    End SyncLock
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub AnonymousType_NO()
                Dim t = Console.ReadLine()
                Try
                    Dim row = New With {.Name = t}
                    row.Name = t
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub NumberOperators_NO()
                Dim total As Decimal = Console.ReadLine().Length
                Dim day As New DateTime(Console.ReadLine().Length)
                Try
                    If total > 100 AndAlso day > day Then Environment.ExitCode = 1
                    Dim sum = total + 1D
                    Dim whole = CInt(total)
                    Dim real = CDbl(total)
                    Dim power = total ^ 2
                    Dim rounded = CInt(real * 2)
                    Dim exact = CDec(real)
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub NumberText_NO()
                Dim n = Console.ReadLine().Length
                Dim day As New DateTime(n)
                Dim total As Decimal = n
                Try
                    Dim a = "got " & n & total & day
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub ValueText_NO()
                Dim id = New Guid(Console.ReadLine())
                Dim color = CType(Console.ReadLine().Length, DayOfWeek)
                Try
                    Dim a = id.ToString() & color.ToString()
                    Dim b = "on " & color
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub OwnOperator_YES(request As Rate)
                Dim r = request
                Try
                    Dim sum = r + r
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub InterpolatedPlain_NO()
                Dim t = Console.ReadLine()
                Try
                    Dim a = $"got {t.Length}"
                    Dim b = $"got {t} at {t.Length}"
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub InterpolatedStructure_YES(request As Money)
                Dim money = request
                Try
                    Dim a = $"got {money}"
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub

            Sub StructText_YES(request As Money)
                Dim money = request
                Try
                    Dim a = money.ToString()
                Catch e As Exception
                    Process.Start(e.Message)
                End Try
            End Sub
        End Module
        """;

    public static TheoryData<string> Passes => new("source", "release", "debug");

    [Theory]
    [MemberData(nameof(Passes))]
    public void DataFlows_CSharp_HandsOverOnlyWhatACallCanRaise(string pass)
    {
        using var tree = new TempTree("operand-safe");
        var program = Path.Combine(tree.Root, "Program.cs");
        if (pass == "source") File.WriteAllText(program, Source);
        else if (pass == "release")
            EmitFixture.EmitApplicationWithUnsafeCode(Path.Combine(tree.Root, "app.dll"), "app",
                ("Program.cs", Source));
        else EmitFixture.EmitWithUnsafeCode(tree.Root, "app", Source, program);

        AssertNamedMethods(Source, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    [Theory]
    [InlineData("source")]
    [InlineData("release")]
    public void DataFlows_VisualBasic_HandsOverOnlyWhatACallCanRaise(string pass)
    {
        using var tree = new TempTree("operand-safe-vb");
        if (pass == "source") File.WriteAllText(Path.Combine(tree.Root, "Program.vb"), VisualBasicSource);
        else
            EmitFixture.EmitApplicationVisualBasic(Path.Combine(tree.Root, "app.dll"), "app",
                ("Program.vb", VisualBasicSource));

        AssertNamedMethods(VisualBasicSource, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    // The build calls ToString() through object there, so only the source pass knows it is a string.
    [Fact]
    public void DataFlows_Source_ToStringOfTextHandsOverNothing()
    {
        const string source = """
            using System;
            using System.Diagnostics;

            public static class Program
            {
                static void TextToString_NO() { var t = Console.ReadLine()!; try { var a = t.ToString(); }
                    catch (Exception e) { Process.Start(e.Message); } }
                static void TextParsed_YES() { var t = Console.ReadLine()!; try { var a = int.Parse(t); }
                    catch (Exception e) { Process.Start(e.Message); } }
            }
            """;
        using var tree = new TempTree("operand-safe-text");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), source);
        AssertNamedMethods(source, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    // The IL pass follows neither a reference into the span nor the value of a nullable struct.
    [Fact]
    public void DataFlows_Source_LinkOfAChainHandsOverWhatNoLinkBeforeItHas()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Diagnostics;

            public sealed class Shelf
            {
                private readonly string _name;
                public Shelf(string name) { _name = name; }
                public string this[string key] => throw new Exception(_name);
                public void Refuse() => throw new Exception(_name);
            }
            public sealed class Room
            {
                public Room(string name) { Shelf = new Shelf(name); }
                public Shelf Shelf { get; }
            }
            public struct Order
            {
                private readonly string _name;
                public Order(string name) { _name = name; }
                public void Refuse() => throw new Exception(_name);
            }
            public struct Rate
            {
                public static int operator *(Shelf left, Rate right) => throw new Exception(left["a"]);
            }
            public sealed class Door
            {
                public Shelf Typed => new Shelf(Console.ReadLine()!);
                public Shelf ReadShelf() => new Shelf(Console.ReadLine()!);
                public Door Next() => this;
            }

            public static class Program
            {
                static Order? Load() => new Order(Console.ReadLine()!);
                static void OrderInNullable_YES() { try { Load().GetValueOrDefault().Refuse();
                    } catch (Exception e) { Process.Start(e.Message); } }
                static void NullableAlone_NO() { try { var a = Load().GetValueOrDefault();
                    } catch (Exception e) { Process.Start(e.Message); } }
                static void ShelfInSpan_YES() { Span<Room> rooms = new[] { new Room(Console.ReadLine()!) };
                    try { var a = rooms[0].Shelf["a"]; } catch (Exception e) { Process.Start(e.Message); } }
                static void PropertyOfElement_YES() { var doors = new List<Door> { new Door() };
                    try { doors[0].Typed.Refuse(); } catch (Exception e) { Process.Start(e.Message); } }
                static void OperatorOnElement_YES() { var doors = new List<Door> { new Door() };
                    try { var a = doors[0].Typed * new Rate(); } catch (Exception e) { Process.Start(e.Message); } }
                static void OperatorOnCalls_YES() { var door = new Door(); try {
                    var a = door.Next().ReadShelf() * new Rate(); } catch (Exception e) { Process.Start(e.Message); } }
                static void IndexerOnCalls_YES() { var door = new Door();
                    try { var a = door.Next().ReadShelf()["a"]; } catch (Exception e) { Process.Start(e.Message); } }
                static void RoomInSpan_NO() { Span<Room> rooms = new[] { new Room(Console.ReadLine()!) };
                    try { var a = rooms[0].Shelf; } catch (Exception e) { Process.Start(e.Message); } }
            }
            """;
        using var tree = new TempTree("operand-safe-chain");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), source);
        AssertNamedMethods(source, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    // The IL pass does not follow a value into the array that holds the arguments.
    [Fact]
    public void DataFlows_Source_FormatOfManyValuesHandsOverOnlyWhatRuns()
    {
        const string source = """
            using System;
            using System.Diagnostics;

            public class Loud
            {
                private readonly string _name;
                public Loud(string name) { _name = name; }
                public override string ToString() => throw new Exception(_name);
            }

            public static class Program
            {
                static void PlainFormat_NO() { var t = Console.ReadLine()!; var n = t.Length; var day = new DateTime(n);
                    try { var a = string.Format("{0} {1} {2} {3}", n, t, day, n); var b = string.Concat(n, t, day, n);
                    var c = string.Format("{0} {1}", new object[] { n, t }); var d = string.Format("{0} {1}", [n, t]);
                    } catch (Exception e) { Process.Start(e.Message); } }
                static void ObjectFormat_YES() { var loud = new Loud(Console.ReadLine()!);
                    try { var a = string.Format("{0} {1} {2} {3}", 1, 2, 3, loud);
                    } catch (Exception e) { Process.Start(e.Message); } }
                static void ListedObject_YES() { var loud = new Loud(Console.ReadLine()!); try {
                    var a = string.Format("{0} {1}", [1, loud]); } catch (Exception e) { Process.Start(e.Message); } }
                static void StoredArray_YES() { var all = new object[] { new Loud(Console.ReadLine()!) };
                    try { var a = string.Format("{0}", all); } catch (Exception e) { Process.Start(e.Message); } }
            }
            """;
        using var tree = new TempTree("operand-safe-many");
        File.WriteAllText(Path.Combine(tree.Root, "Program.cs"), source);
        AssertNamedMethods(source, DataFlowAnalyzer.Analyze(tree.Root, null));
    }

    private static void AssertNamedMethods(string source, DataFlowResult result)
    {
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        var reached = result.Slices.Select(slice => nodes[slice.SourceId])
            .Select(node => CaseName().Match(node.MethodName + " " + node.ClassName).Value)
            .Where(name => name.Length > 0);
        var expected = CaseName().Matches(source).Select(match => match.Value)
            .Where(name => name.EndsWith("_YES", StringComparison.Ordinal));
        var missing = expected.Distinct().Except(reached).ToList();
        var extra = reached.Distinct().Except(expected).ToList();
        Assert.True(missing.Count + extra.Count == 0,
            $"missing: {string.Join(' ', missing)}; extra: {string.Join(' ', extra)}");
    }

    [GeneratedRegex(@"[A-Z][A-Za-z]+_(?:YES|NO)")]
    private static partial Regex CaseName();
}
