using System.Collections.Generic;
namespace Lib;
public static class Util
{
    public static void Mix(string value) { }
    public static void Mix(string value, List<int> values) { }
    public static void Mix(string value, int? count) { }
    public static void Marker() { }
}
public class Box { public void Put(string value) { } }
public class Box<T> { public void Put(T value) => Util.Marker(); }
