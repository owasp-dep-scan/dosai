namespace Lib
{
    public static class Factory
    {
        public static Core.Widget Make() => new Core.Widget();

        public static string Describe(Core.Widget widget) => widget.Name;
    }
}
