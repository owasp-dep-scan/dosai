using Depscan.DataFlow;
using Xunit;

namespace Dosai.Tests;

public sealed class ClassicAspNetSourceTests
{
    private const string SystemWeb = """
        using System.Collections.Specialized;
        namespace System.Web
        {
            public class HttpRequest
            {
                public NameValueCollection Form { get; } = new();
                public NameValueCollection Params { get; } = new();
                public HttpCookieCollection Cookies { get; } = new();
                public string ApplicationPath { get; } = "/";
            }
            public abstract class HttpRequestBase { public virtual NameValueCollection Form => new(); }
            public class HttpCookieCollection { public HttpCookie this[string name] => new(); }
            public class HttpCookie { public string Value { get; } = ""; }
        }
        """;

    private const string Handlers = """
        using System.Diagnostics;
        using System.Web;
        static class Handlers
        {
            static void Main() { }
            static void ApplicationPath(HttpRequest page) => Process.Start(page.ApplicationPath);
            static void BaseForm(HttpRequestBase page) => Process.Start(page.Form["tool"]);
            static void Cookie(HttpRequest page) => Process.Start(page.Cookies["tool"].Value);
            static void Form(HttpRequest page) => Process.Start(page.Form["tool"]);
            static void Parameter(HttpRequest page) => Process.Start(page.Params["tool"]);
        }
        """;

    private static IEnumerable<string> SourcesByMethod(string path)
    {
        var result = DataFlowAnalyzer.Analyze(path);
        var nodes = result.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
        return result.Slices
            .Select(slice => $"{nodes[slice.SourceId].MethodName} {slice.SourceCategory}")
            .Order(StringComparer.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DataFlows_ValuesOfAClassicAspNetRequest_AreHttpSources(bool isBuilt)
    {
        using var tree = new TempTree("classic-aspnet");
        var path = tree.Root;
        if (isBuilt)
        {
            path = EmitFixture.EmitApplication(Path.Combine(tree.Root, "App.dll"), "App",
                ("SystemWeb.cs", SystemWeb), ("Handlers.cs", Handlers));
        }
        else
        {
            File.WriteAllText(Path.Combine(tree.Root, "SystemWeb.cs"), SystemWeb);
            File.WriteAllText(Path.Combine(tree.Root, "Handlers.cs"), Handlers);
        }

        Assert.Equal(["BaseForm http", "Cookie http", "Form http", "Parameter http"], SourcesByMethod(path));
    }
}
