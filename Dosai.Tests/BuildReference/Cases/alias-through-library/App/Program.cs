extern alias CoreAlias;

using System;
using Lib;

namespace App
{
    public static class Program
    {
        public static void Main()
        {
            var made = Factory.Make();
            Console.WriteLine(made.Name);
            var own = new CoreAlias::Core.Widget();
            Console.WriteLine(Factory.Describe(own));
        }
    }
}
