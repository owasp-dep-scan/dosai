#define LOCAL_TRACE
#undef TRACE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq.Expressions;

namespace CallShapes
{
    public class Box
    {
        public int P { get; set; }

        public int Q { get; set; }
    }

    public static class Program
    {
        public static void Main()
        {
            var counts = new Dictionary<string, int>();
            counts.Add("a", 1);
            Pair((1, "one"));
            using var stream = new MemoryStream();
            stream.WriteByte(1);
            var box = new Box();
            (box.P, box.Q) = (1, 2);
            LambdaExpression expression = (int x) => x.ToString();
            Debug.WriteLine("removed in a Release build");
            Trace.WriteLine("removed by #undef TRACE");
            LocalTrace("kept by #define LOCAL_TRACE");
#if DEBUG
            Console.WriteLine("debug only");
#else
            Console.WriteLine("release only");
#endif
        }

        private static void Pair((int Number, string Name) pair)
        {
        }

        [Conditional("LOCAL_TRACE")]
        private static void LocalTrace(string message)
        {
        }
    }
}
