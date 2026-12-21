namespace App;
public static class Program
{
    public static void Main()
    {
        Lib.Util.Mix("a", new System.Collections.Generic.List<int>());
        Lib.Util.Mix("a", 1);
        new Lib.Box<string>().Put("a");
    }
}
