using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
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
        Packages();
        _ = new Controller();
    }

    static void Packages()
    {
        using var reader = new JsonTextReader(new StringReader("{}"));
        JToken token = 5;
        var number = (int)token;
        foreach (var item in new JArray()) { }
        _ = nameof(token.Type);
    }

    static void Disposals()
    {
        using var one = new Res();
        using Duck two = default;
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
        _ = default(Value) with { X = 2 };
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
