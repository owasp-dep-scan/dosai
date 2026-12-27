using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #175: an app gives a project reference an extern alias and also references a
///     library project whose signatures use the aliased project's types. The aliased project's
///     trees once left the compilation the library was read in, so the library's
///     <c>Core.Widget</c> resolved nowhere there: a member of a value the library returned did not
///     bind, and neither did a call that passed the library a value made through the alias, while
///     the call written through the alias itself bound. The tree is the report's: three projects
///     and their sources, restored and built by nothing.
/// </summary>
public class Issue175AliasedProjectTypesTests
{
    private const string LibraryProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
""";

    private const string LibProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Core/Core.csproj" />
  </ItemGroup>
</Project>
""";

    private const string AppProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Lib/Lib.csproj" />
    <ProjectReference Include="../Core/Core.csproj" Aliases="CoreAlias" />
  </ItemGroup>
</Project>
""";

    private const string WidgetSource = """
namespace Core
{
    public class Widget
    {
        public string Name => "widget";
    }
}
""";

    private const string FactorySource = """
namespace Lib
{
    public static class Factory
    {
        public static Core.Widget Make() => new Core.Widget();

        public static string Describe(Core.Widget widget) => widget.Name;
    }
}
""";

    /// <summary>The library's own class that inherits the aliased project's member.</summary>
    private const string GadgetSource = """

namespace Lib
{
    public class Gadget : Core.Widget { }
}
""";

    private const string ProgramSource = """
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
""";

    /// <summary>
    ///     The report's variant that leaves the alias out of the source: only the project file
    ///     names it.
    /// </summary>
    private const string ProgramWithoutAliasSource = """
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
        }
    }
}
""";

    private const string ProgramWithGadgetSource = """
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
            var gadget = new Gadget();
            Console.WriteLine(gadget.Name);
        }
    }
}
""";

    /// <summary>
    ///     The report's tree: Core declares <c>Widget</c>, Lib's <c>Factory</c> returns one and
    ///     takes one, and App references Lib and Core, Core under the alias <c>CoreAlias</c>.
    ///     <paramref name="gadget" /> adds the library class that inherits the member.
    /// </summary>
    private sealed class Tree : TempTree
    {
        public Tree(bool gadget = false, bool aliasInSource = true) : base("issue175")
        {
            Write("Core", "Core.csproj", LibraryProject);
            Write("Core", "Widget.cs", WidgetSource);
            Write("Lib", "Lib.csproj", LibProject);
            Write("Lib", "Factory.cs", gadget ? FactorySource + GadgetSource : FactorySource);
            Write("App", "App.csproj", AppProject);
            Write("App", "Program.cs", gadget ? ProgramWithGadgetSource : aliasInSource ? ProgramSource : ProgramWithoutAliasSource);
        }

        private void Write(string project, string name, string content)
        {
            var directory = Path.Combine(Root, project);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, name), content);
        }
    }

    /// <summary>The 1-based line of the first line of <paramref name="source" /> that holds <paramref name="marker" />.</summary>
    private static int LineOf(string source, string marker)
    {
        var lines = source.Split('\n');
        for (var index = 0; index < lines.Length; index++)
        {
            if (lines[index].Contains(marker, StringComparison.Ordinal))
            {
                return index + 1;
            }
        }

        throw new InvalidOperationException($"no line holds {marker}");
    }

    /// <summary>
    ///     The call rows of one file as "line:column CallType EvidenceKind TargetId", in ordinal
    ///     order: source order for the columns a line of the tree holds.
    /// </summary>
    private static List<string> Rows(MethodsSlice slice, string file) =>
        (slice.MethodCalls ?? [])
            .Where(call => call.Path == file)
            .Select(call => $"{call.LineNumber}:{call.ColumnNumber} {call.CallType} {call.EvidenceKind} {call.TargetId}")
            .Order(StringComparer.Ordinal)
            .ToList();

    private const string Direct = "SourceRoslynDirect";

    [Fact]
    public void Methods_LibrarySignaturesThatUseAnAliasedProjectsTypes_BindInTheApp()
    {
        using var tree = new Tree();
        var program = ProgramSource;

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        // The value the library returns has its member, the call that passes a value made through
        // the alias binds, and each WriteLine is the string overload the app calls. Before the
        // fix made.Name had no row, WriteLine on that line was a ReadOnlySpan<char> candidate,
        // and Factory.Describe(own) was a candidate as well.
        Assert.Equal(
            new[]
            {
                $"{LineOf(program, "Factory.Make()")}:24 MethodCall {Direct} Lib.Factory.Make():Core.Widget",
                $"{LineOf(program, "made.Name")}:13 MethodCall {Direct} System.Console.WriteLine(string):void",
                $"{LineOf(program, "made.Name")}:31 PropertyGet {Direct} Core.Widget.get_Name():string",
                $"{LineOf(program, "CoreAlias::Core.Widget")}:23 ConstructorCall {Direct} Core.Widget..ctor()",
                $"{LineOf(program, "Factory.Describe(own)")}:13 MethodCall {Direct} System.Console.WriteLine(string):void",
                $"{LineOf(program, "Factory.Describe(own)")}:31 MethodCall {Direct} Lib.Factory.Describe(Core.Widget):string",
            },
            Rows(slice, "App/Program.cs"));
        Assert.Equal(
            new[]
            {
                $"{LineOf(FactorySource, "new Core.Widget()")}:45 ConstructorCall {Direct} Core.Widget..ctor()",
                $"{LineOf(FactorySource, "widget.Name")}:62 PropertyGet {Direct} Core.Widget.get_Name():string",
            },
            Rows(slice, "Lib/Factory.cs"));
    }

    [Fact]
    public void Methods_OnlyTheProjectFileNamesTheAlias_BindsTheLibrarysTypesInTheApp()
    {
        // The report's variant with no extern alias line: the alias on the project reference
        // alone made the library's type unresolvable.
        using var tree = new Tree(aliasInSource: false);
        var program = ProgramWithoutAliasSource;

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        Assert.Equal(
            new[]
            {
                $"{LineOf(program, "Factory.Make()")}:24 MethodCall {Direct} Lib.Factory.Make():Core.Widget",
                $"{LineOf(program, "made.Name")}:13 MethodCall {Direct} System.Console.WriteLine(string):void",
                $"{LineOf(program, "made.Name")}:31 PropertyGet {Direct} Core.Widget.get_Name():string",
            },
            Rows(slice, "App/Program.cs"));
    }

    [Fact]
    public void Methods_AMemberALibraryClassInheritsFromAnAliasedProject_BindsInTheApp()
    {
        // The report's last variant: a member a library class inherits from the aliased project
        // lost its row the same way.
        using var tree = new Tree(gadget: true);
        var program = ProgramWithGadgetSource;

        var slice = Depscan.Dosai.GetMethodsSlice(tree.Root);

        Assert.Equal(
            new[]
            {
                $"{LineOf(program, "Factory.Make()")}:24 MethodCall {Direct} Lib.Factory.Make():Core.Widget",
                $"{LineOf(program, "made.Name")}:13 MethodCall {Direct} System.Console.WriteLine(string):void",
                $"{LineOf(program, "made.Name")}:31 PropertyGet {Direct} Core.Widget.get_Name():string",
                $"{LineOf(program, "CoreAlias::Core.Widget")}:23 ConstructorCall {Direct} Core.Widget..ctor()",
                $"{LineOf(program, "Factory.Describe(own)")}:13 MethodCall {Direct} System.Console.WriteLine(string):void",
                $"{LineOf(program, "Factory.Describe(own)")}:31 MethodCall {Direct} Lib.Factory.Describe(Core.Widget):string",
                $"{LineOf(program, "new Gadget()")}:26 ConstructorCall {Direct} Lib.Gadget..ctor()",
                $"{LineOf(program, "gadget.Name")}:13 MethodCall {Direct} System.Console.WriteLine(string):void",
                $"{LineOf(program, "gadget.Name")}:31 PropertyGet {Direct} Core.Widget.get_Name():string",
            },
            Rows(slice, "App/Program.cs"));
    }
}
