using Depscan.CallGraphs;
using Depscan.Model;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #168: <see cref="Dosai.NormalizeAssemblyGraphToSourceIds" /> resolves an IL id with no
///     exact source match through a fallback keyed by
///     <see cref="GraphIdNormalizer.MethodIdentityKey" /> whenever the id holds a generic group or
///     an arity marker (<see cref="GraphIdNormalizer.HasGenericInstantiation" />). The key must
///     keep what distinguishes overloads, the declaring type's arity and the parameter list, and
///     the fallback must refuse an identity that several mapped methods share. Before the fix the
///     key was the id cut at the first '(' with every generic group and arity marker stripped, and
///     the first mapped method under it kept it, so the IL record of a call to one overload was
///     rewritten onto another overload of the same name, sometimes a member of a different class,
///     and the genuinely dead overload dropped out of <c>DeadCode</c>. The tests read the report's
///     reproductions and pin the correct result: the call stays on the called overload (or on the
///     instantiated id itself) and the dead overload is listed in <c>DeadCode</c> again. Every
///     reproduction needs a tree that also holds a build of its own projects outside <c>bin</c>
///     and <c>obj</c>: the fixtures emit the assemblies into <c>out/</c> beside the sources, which
///     is where the report's tree keeps its build.
/// </summary>
public sealed class Issue168OverloadIdentityFallbackTests
{
    private const string AppProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="../Lib/Lib.csproj" />
  </ItemGroup>
</Project>
""";

    private const string LibProject = """
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
  </PropertyGroup>
</Project>
""";

    /// <summary>The report's tree: <c>Main</c> calls the two-parameter overload; the one-parameter one is never called.</summary>
    private const string PickProgram = """
namespace App;

public static class Program
{
    public static void Main()
    {
        Lib.Util.Pick("a", 1);
    }
}
""";

    private const string PickUtil = """
namespace Lib;

public static class Util
{
    public static T Pick<T>(T value) => value;

    public static T Pick<T>(T value, int count) => value;
}
""";

    /// <summary>The report's arity variant: <c>Main</c> calls <c>Box&lt;T&gt;.Put</c>; <c>Box.Put</c> belongs to the other class.</summary>
    private const string BoxProgram = """
namespace App;

public static class Program
{
    public static void Main()
    {
        new Lib.Box<string>().Put("a");
    }
}
""";

    private const string BoxUtil = """
namespace Lib;

public class Box
{
    public void Put(string value) { }
}

public class Box<T>
{
    public void Put(T value) { }
}
""";

    /// <summary>The report's nullable variant: the call's id carries the nullable annotation's own generic artifacts.</summary>
    private const string MixProgram = """
namespace App;

public static class Program
{
    public static void Main()
    {
        Lib.Util.Mix("a", 1);
    }
}
""";

    private const string MixUtil = """
namespace Lib;

public static class Util
{
    public static void Mix(string value) { }

    public static void Mix(string value, int? count) { }
}
""";

    /// <summary>
    ///     The report's non-generic variant: neither overload is generic, but every id carries a
    ///     <c>Task&lt;string&gt;</c> return, so the whole family reaches the identity fallback and the
    ///     string-only id was mapped first.
    /// </summary>
    private const string LoadProgram = """
namespace App;

public static class Program
{
    public static void Main()
    {
        Lib.Util.Load(1, default);
    }
}
""";

    private const string LoadUtil = """
namespace Lib;

public static class Util
{
    public static System.Threading.Tasks.Task<string> Load(int id) => null;

    public static System.Threading.Tasks.Task<string> Load(int id, System.Threading.CancellationToken token) => null;
}
""";

    /// <summary>
    ///     The report's tree through the <c>methods</c> slice: the IL record of the call to
    ///     <c>Pick&lt;T&gt;(T, int)</c> must name the called overload (or keep its own
    ///     instantiation), never the dead one-parameter overload, and the dead overload must be
    ///     listed in <c>DeadCode</c>. Before the fix the identity fallback resolves the
    ///     instantiated call id through the key both overloads share, and the one-parameter
    ///     overload wins it, so Main gains an edge to a method nothing calls and the dead
    ///     overload counts as reached.
    /// </summary>
    [Fact]
    public void Methods_TheIlRecordOfTheTwoParameterOverloadCall_NeverNamesTheDeadOneParameterOverload()
    {
        using var fixture = new TempTree("issue168");
        WriteTree(fixture.Root, PickProgram, PickUtil);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var (mainId, calledId, deadId) = OverloadIds(slice, "Pick");

        AssertTheCallNeverNamesTheDeadOverload(slice, mainId, calledId, deadId);
    }

    /// <summary>
    ///     The report's arity variant: the id of the call to <c>Box&lt;string&gt;.Put</c> holds an
    ///     arity marker, so the fallback key strips it and the call lands on <c>Box.Put</c>, a
    ///     member of the other class. The dead overload must come back into <c>DeadCode</c>, and
    ///     no record may name it as a call target of <c>Main</c>.
    /// </summary>
    [Fact]
    public void Methods_TheIlRecordOfTheBoxOfTPutCall_NeverNamesThePutMemberOfTheOtherClass()
    {
        using var fixture = new TempTree("issue168");
        WriteTree(fixture.Root, BoxProgram, BoxUtil);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var (mainId, calledId, deadId) = OverloadIds(slice, "Put");

        AssertTheCallNeverNamesTheDeadOverload(slice, mainId, calledId, deadId);
    }

    /// <summary>
    ///     The report's nullable variant: <c>Mix</c>'s ids carry the nullable annotation's own
    ///     generic artifacts (<c>int?</c> on one side, <c>System.Nullable`1&lt;int&gt;</c> on the
    ///     other), which made every id of the pair fall into the identity fallback, and the
    ///     string-only overload, mapped first, took the call. The dead overload must come back
    ///     into <c>DeadCode</c>, and no record may name it as a call target of <c>Main</c>.
    /// </summary>
    [Fact]
    public void Methods_TheIlRecordOfTheNullableOverloadCall_NeverNamesTheDeadStringOnlyOverload()
    {
        using var fixture = new TempTree("issue168");
        WriteTree(fixture.Root, MixProgram, MixUtil);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var (mainId, calledId, deadId) = OverloadIds(slice, "Mix");

        AssertTheCallNeverNamesTheDeadOverload(slice, mainId, calledId, deadId);
    }

    /// <summary>
    ///     The report's non-generic variant: the two <c>Load</c> overloads are plain methods, but
    ///     their ids carry a <c>Task`1&lt;string&gt;</c> return, so the identity fallback saw a generic
    ///     artifact on every id of the pair and the one-parameter overload, mapped first, took the
    ///     call. The dead overload must come back into <c>DeadCode</c>, and no record may name it
    ///     as a call target of <c>Main</c>.
    /// </summary>
    [Fact]
    public void Methods_TheIlRecordOfTheTaskReturningOverloadCall_NeverNamesTheDeadOneParameterOverload()
    {
        using var fixture = new TempTree("issue168");
        WriteTree(fixture.Root, LoadProgram, LoadUtil);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var (mainId, calledId, deadId) = OverloadIds(slice, "Load");

        AssertTheCallNeverNamesTheDeadOverload(slice, mainId, calledId, deadId);
    }

    // The review's variants on one tree: Mix overloads whose generic parameters spell
    // differently in source and assembly, and Box<T>.Put beside Box.Put. Before the
    // mapping fix none of these had a SourceAssemblyMapping row (the parameter spellings
    // matched no candidate, and Box<T> found no candidates under its own name), so the
    // fallback could only refuse them and each IL edge kept a truncated node of its own
    // beside the source node. Now each called overload has its row and the IL record
    // names the source id exactly.
    private const string GenericParameterProgram = """
        namespace App;

        public static class Program
        {
            public static void Main()
            {
                Lib.Util.Mix("a", new System.Collections.Generic.List<int>());
                Lib.Util.Mix("a", new System.Collections.Generic.List<int[]>());
                Lib.Util.Mix("a", 1);
                new Lib.Box<string>().Put("a");
            }
        }
        """;

    private const string GenericParameterUtil = """
        namespace Lib;

        public static class Util
        {
            public static void Mix(string value) { }
            public static void Mix(string value, System.Collections.Generic.List<int> values) { }
            public static void Mix(string value, System.Collections.Generic.List<int[]> values) { }
            public static void Mix(string value, int? count) { }
            public static void Marker() { }
        }

        public class Box { public void Put(string value) { } }

        public class Box<T> { public void Put(T value) => Util.Marker(); }
        """;

    [Fact]
    public void Methods_TheIlRecordOfGenericParameterCalls_NamesTheCalledOverloadsExactly()
    {
        using var fixture = new TempTree("issue168");
        WriteTree(fixture.Root, GenericParameterProgram, GenericParameterUtil);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);
        var mainId = Assert.Single(slice.Methods!, method => method.FileName == "Program.cs" && method.Name == "Main").SourceSignature!;

        var ilTargets = slice.CallGraph!.Edges
            .Where(edge => edge.SourceId == mainId && edge.EvidenceKind == AnalysisEvidenceKind.AssemblyIlDirect)
            .Select(edge => edge.TargetId)
            .ToList();
        Assert.Contains("Lib.Util.Mix(string,System.Collections.Generic.List<int>):void", ilTargets);
        Assert.Contains("Lib.Util.Mix(string,System.Collections.Generic.List<int[]>):void", ilTargets);
        Assert.Contains("Lib.Util.Mix(string,int?):void", ilTargets);
        Assert.Contains("Lib.Box<T>.Put(T):void", ilTargets);
        Assert.DoesNotContain(ilTargets, target => target.Contains("List`1<int>)", StringComparison.Ordinal) || target.Contains("Box`1<string>.Put", StringComparison.Ordinal));

        Assert.Contains(slice.SourceAssemblyMapping!, mapping => mapping.SourceId == "Lib.Util.Mix(string,System.Collections.Generic.List<int>):void" && mapping.IsMapped);
        Assert.Contains(slice.SourceAssemblyMapping!, mapping => mapping.SourceId == "Lib.Util.Mix(string,System.Collections.Generic.List<int[]>):void" && mapping.IsMapped);
        Assert.Contains(slice.SourceAssemblyMapping!, mapping => mapping.SourceId == "Lib.Util.Mix(string,int?):void" && mapping.IsMapped);
        Assert.Contains(slice.DeadCode!, entry => entry.NodeId == "Lib.Util.Mix(string):void");
        Assert.Contains(slice.DeadCode!, entry => entry.NodeId == "Lib.Box.Put(string):void");
        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId == "Lib.Box<T>.Put(T):void");
    }

    private const string NamesakeProgram = """
        namespace App;

        public static class Program
        {
            public static void Main() => Lib.Bus.Marker();
        }
        """;

    private const string NamesakeLibrary = """
        namespace Lib;

        public class Result { public void Clear() => Bus.Marker(); }

        public class Result<T>
        {
            public void Clear() => Bus.Marker();

            public class Entry { public void Remove() { } }
        }

        public interface ICommand { }

        public interface ICommand<T> { }

        public static class Bus
        {
            public static void Send(ICommand command) => Marker();
            public static void Send<T>(ICommand<T> command) => Marker();
            public static void Marker() { }
        }

        public static class Results
        {
            extension<T>(Result<T> result) { public static void Pair<TOther>(TOther other) { } }
        }
        """;

    [Fact]
    public void Methods_MembersThatDifferInTypeParameterCountAlone_MapToTheirOwnAssemblyMembers()
    {
        using var fixture = new TempTree("issue168");
        WriteTree(fixture.Root, NamesakeProgram, NamesakeLibrary);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Root);

        var rows = slice.SourceAssemblyMapping!
            .Where(mapping => mapping.MemberName is "Clear" or "Send" or "Remove" or "Pair")
            .Select(mapping => $"{mapping.SourceId} => {mapping.AssemblyId}")
            .Order(StringComparer.Ordinal);
        Assert.Equal(
            [
                "Lib.Bus.Send(Lib.ICommand):void => Lib.Bus.Send(Lib.ICommand):System.Void",
                "Lib.Bus.Send`1(Lib.ICommand<T>):void => Lib.Bus.Send`1(ICommand`1):System.Void",
                "Lib.Result.Clear():void => Lib.Result.Clear():System.Void",
                "Lib.Result<T>.Clear():void => Lib.Result`1.Clear():System.Void",
                "Lib.Result<T>.Entry.Remove():void => Lib.Entry.Remove():System.Void",
                "Lib.Results.extension<T>(Lib.Result<T>).Pair`1(TOther):void => Lib.Results.Pair`2(TOther):System.Void"
            ],
            rows);
        var callers = slice.CallGraph!.Edges
            .Where(edge => edge.EvidenceKind == AnalysisEvidenceKind.AssemblyIlDirect && edge.TargetId.StartsWith("Lib.Bus.Marker(", StringComparison.Ordinal) && edge.SourceId != "App.Program.Main():void")
            .Select(edge => edge.SourceId)
            .Order(StringComparer.Ordinal);
        Assert.Equal(["Lib.Bus.Send(Lib.ICommand):void", "Lib.Bus.Send`1(Lib.ICommand<T>):void", "Lib.Result.Clear():void", "Lib.Result<T>.Clear():void"], callers);
    }

    /// <summary>
    ///     The fallback key itself: one member's spellings (the inventory's <c>System.Int32</c>
    ///     form, the IL call's instantiated form, the source's arity-marked form, and an
    ///     instantiated member of a generic type beside its source original definition) reduce to
    ///     one key, while overloads stay apart. On the code before the fix the key was the id cut
    ///     at the first '(' with its arity markers stripped, which kept no parameter information
    ///     and no declaring-type arity.
    /// </summary>
    [Fact]
    public void MethodIdentityKey_MeetsTheSpellingsOfOneMember_AndKeepsOverloadsApart()
    {
        var twoParameter = GraphIdNormalizer.MethodIdentityKey("Lib.Util.Pick`1(T,int):T");
        Assert.Equal("Lib.Util.Pick(T,int)", twoParameter);
        Assert.Equal(twoParameter, GraphIdNormalizer.MethodIdentityKey("Lib.Util.Pick(T,System.Int32):T"));
        Assert.Equal(twoParameter, GraphIdNormalizer.MethodIdentityKey("Lib.Util.Pick<string>(!!0,int):!!0"));
        Assert.Equal(twoParameter, GraphIdNormalizer.MethodIdentityKey("Lib.Util.Pick(T,int)"));

        // An instantiated member of a generic type meets its source original definition: the
        // declaring type's arity leaves the key and the substituted parameter spelling reduces to
        // the definition's generic parameter name.
        Assert.Equal("Ns.G.Echo(T)", GraphIdNormalizer.MethodIdentityKey("Ns.G.Echo(T):T"));
        Assert.Equal("Ns.G.Echo(T)", GraphIdNormalizer.MethodIdentityKey("Ns.G`1<System.String>.Echo(System.String):System.String"));

        // The passing convention, the parameter count and the parameter's own generics keep
        // overloads on different keys, and a constructed call misses a same-shaped member of a
        // non-generic sibling class (its parameter is no type argument of the declaring type).
        Assert.NotEqual(GraphIdNormalizer.MethodIdentityKey("Ids.Report.Run(int):void"), GraphIdNormalizer.MethodIdentityKey("Ids.Report.Run(int&):void"));
        Assert.NotEqual(GraphIdNormalizer.MethodIdentityKey("Lib.Box.Put(string):void"), GraphIdNormalizer.MethodIdentityKey("Lib.Box`1<string>.Put(!0):void"));
        Assert.NotEqual(GraphIdNormalizer.MethodIdentityKey("Lib.Util.Mix(string):void"), GraphIdNormalizer.MethodIdentityKey("Lib.Util.Mix(string,int):void"));
        Assert.NotEqual(GraphIdNormalizer.MethodIdentityKey("Ids.Util.Load(int[]):void"), GraphIdNormalizer.MethodIdentityKey("Ids.Util.Load(int[,]):void"));

        // The nullable spellings are one parameter (the two cannot overload each other), spelled
        // with the C# keyword, the angle form and the assembly-qualified reflection form alike.
        Assert.Equal(GraphIdNormalizer.MethodIdentityKey("Lib.Util.Mix(string,int?):void"), GraphIdNormalizer.MethodIdentityKey("Lib.Util.Mix(string,System.Nullable`1[System.Int32]):void"));
        Assert.Equal(GraphIdNormalizer.MethodIdentityKey("Lib.Util.Mix(string,int?):void"), GraphIdNormalizer.MethodIdentityKey("Lib.Util.Mix(string,System.Nullable`1<int>):void"));
        Assert.Equal("Lib.Box.Put(T)", GraphIdNormalizer.MethodIdentityKey("Lib.Box`1<string>.Put(!0):void"));
        Assert.Equal("Lib.Box.Put(T)", GraphIdNormalizer.MethodIdentityKey("Lib.Box<T>.Put(T):void"));
    }

    /// <summary>
    ///     The fallback in <see cref="Dosai.NormalizeAssemblyGraphToSourceIds" />: an instantiated
    ///     id whose identity several mapped methods share stays unmapped (before the fix the
    ///     first mapping under the shared key took the call), while the single mapped method of
    ///     a name still takes its own instantiated call, which is what the fallback exists for.
    /// </summary>
    [Fact]
    public void NormalizeAssemblyGraph_RefusesAnIdentitySeveralMethodsShare_AndKeepsMappingTheSingleOne()
    {
        var mappings = new List<SourceAssemblyMapping>
        {
            new() { IsMapped = true, AssemblyId = "Ids.Generics.Run(T):void", SourceId = "Ids.Generics.Run`1(T):void" },
            new() { IsMapped = true, AssemblyId = "Ids.Generics.Run(T):System.Threading.Tasks.Task", SourceId = "Ids.Generics.Run`2(T):System.Threading.Tasks.Task" },
            new() { IsMapped = true, AssemblyId = "Ids.Report.Wrap(T):void", SourceId = "Ids.Report.Wrap`1(T):void" }
        };
        var calls = new List<MethodCalls>
        {
            new() { Path = "/_/Generics.cs", SourceId = "Ids.Program.Main():void", TargetId = "Ids.Generics.Run<int>(!!0):!!0" }
        };
        var graph = new CallGraph
        {
            Edges =
            [
                new MethodCallEdge { Id = "e1", SourceId = "Ids.Program.Main():void", TargetId = "Ids.Generics.Run<int>(!!0):!!0", CallLocation = new CallLocation { FileName = "Generics.cs", LineNumber = 7 } },
                new MethodCallEdge { Id = "e2", SourceId = "Ids.Program.Main():void", TargetId = "Ids.Report.Wrap<string>(!!0):!!0", CallLocation = new CallLocation { FileName = "Generics.cs", LineNumber = 8 } }
            ],
            Nodes =
            [
                new MethodNode { Id = "Ids.Generics.Run<int>(!!0):!!0", Name = "Run<int>", ClassName = "Generics", Namespace = "Ids", FileName = "Generics.dll" },
                new MethodNode { Id = "Ids.Report.Wrap<string>(!!0):!!0", Name = "Wrap<string>", ClassName = "Report", Namespace = "Ids", FileName = "Report.dll" }
            ]
        };

        Depscan.Dosai.NormalizeAssemblyGraphToSourceIds(calls, graph, mappings);

        // Run`1 and Run`2 reduce to one identity (their ids differ in the return type alone),
        // so the call between them stays unmapped.
        Assert.Equal("Ids.Generics.Run<int>(!!0):!!0", Assert.Single(graph.Edges, edge => edge.Id == "e1").TargetId);
        Assert.Equal("Ids.Generics.Run<int>(!!0):!!0", calls[0].TargetId);
        Assert.Equal("Ids.Generics.Run<int>(!!0):!!0", Assert.Single(graph.Nodes, node => node.Id.StartsWith("Ids.Generics.Run", StringComparison.Ordinal)).Id);

        // Wrap has one mapped method under its identity, so its instantiated call still normalizes
        // onto the source original-definition node, with the instantiation kept as metadata.
        Assert.Equal("Ids.Report.Wrap`1(T):void", Assert.Single(graph.Edges, edge => edge.Id == "e2").TargetId);
        Assert.Equal("Ids.Report.Wrap`1(T):void", Assert.Single(graph.Nodes, node => node.Id.StartsWith("Ids.Report.Wrap", StringComparison.Ordinal)).Id);
        Assert.Equal("Ids.Report.Wrap<string>(!!0):!!0", Assert.Single(graph.Nodes, node => node.Id.StartsWith("Ids.Report.Wrap", StringComparison.Ordinal)).GenericInstantiation);
    }

    /// <summary>
    ///     The report's two symptoms, on whichever reproduction: no record of <c>Main</c>'s call
    ///     names the overload nothing calls, and that overload is listed in <c>DeadCode</c>. The
    ///     correct IL record either lands on the called overload's own id or keeps the
    ///     instantiated id, whose generic group or arity marker
    ///     <see cref="GraphIdNormalizer.HasGenericInstantiation" /> detects.
    /// </summary>
    private static void AssertTheCallNeverNamesTheDeadOverload(MethodsSlice slice, string mainId, string calledId, string deadId)
    {
        var edges = slice.CallGraph!.Edges;

        // The source record of the call names the called overload; the fixture really holds the call.
        Assert.Contains(edges, edge => edge.SourceId == mainId && edge.TargetId == calledId);

        // No record of the call may leave Main for the overload nothing calls.
        var wrongTargets = edges.Where(edge => edge.SourceId == mainId && edge.TargetId == deadId)
            .Select(edge => $"{edge.EvidenceKind} {edge.TargetId}")
            .ToList();
        Assert.True(wrongTargets.Count == 0,
            "Main's call carries a record for the overload nothing calls: " + string.Join("; ", wrongTargets));

        // The IL record of the call keeps the called overload or its own instantiation: an
        // instantiated id is accepted only when its identity key is the called overload's —
        // any generic marker alone proves nothing, since every generic id carries one. The
        // check judges the records of this member's calls; other calls Main makes (a
        // constructor beside the call) are not records of it.
        var calledMemberName = MemberStem(calledId);
        var ilTargets = edges.Where(edge => edge.SourceId == mainId && edge.EvidenceKind == AnalysisEvidenceKind.AssemblyIlDirect)
            .Select(edge => edge.TargetId)
            .Where(target => MemberStem(target) == calledMemberName)
            .ToList();
        Assert.True(ilTargets.Count > 0, "the IL call graph holds no record of Main's call");
        Assert.True(ilTargets.All(target => target == calledId ||
                (GraphIdNormalizer.HasGenericInstantiation(target) &&
                 GraphIdNormalizer.MethodIdentityKey(target) == GraphIdNormalizer.MethodIdentityKey(calledId))),
            "the IL record of the call names a member that was not called: " + string.Join(", ", ilTargets));

        // The genuinely dead overload is dead again.
        Assert.Contains(slice.DeadCode!, entry => entry.NodeId == deadId);
        Assert.DoesNotContain(slice.DeadCode!, entry => entry.NodeId == calledId);
    }

    /// <summary>The member stem of an id: the segment after the last dot before the parameter list, cut at its generic group or arity marker.</summary>
    private static string MemberStem(string id)
    {
        var paren = id.IndexOf('(');
        var head = paren >= 0 ? id[..paren] : id;
        var dot = head.LastIndexOf('.');
        var segment = dot >= 0 ? head[(dot + 1)..] : head;
        var cut = segment.Length;
        var angle = segment.IndexOf('<');
        if (angle >= 0)
        {
            cut = Math.Min(cut, angle);
        }

        var tick = segment.IndexOf('`');
        if (tick >= 0)
        {
            cut = Math.Min(cut, tick);
        }

        return segment[..cut];
    }

    /// <summary>
    ///     The two source rows of the overloads and their ids: the called overload read from
    ///     Main's source record, the dead one as the remaining row. The overloads must have
    ///     distinct ids for the question to arise at all.
    /// </summary>
    private static (string MainId, string CalledId, string DeadId) OverloadIds(MethodsSlice slice, string memberName)
    {
        var rows = slice.Methods!.Where(method => method.FileName == "Util.cs" && method.Name == memberName).ToList();
        Assert.Equal(2, rows.Count);
        var ids = rows.Select(row => row.SourceSignature!).ToList();
        Assert.Equal(2, ids.Distinct(StringComparer.Ordinal).Count());
        var mainId = Assert.Single(slice.Methods!, method => method.FileName == "Program.cs" && method.Name == "Main").SourceSignature!;
        var calledId = Assert.Single(slice.CallGraph!.Edges, edge => edge.SourceId == mainId
            && edge.EvidenceKind == AnalysisEvidenceKind.SourceRoslynDirect
            && ids.Contains(edge.TargetId)).TargetId;
        return (mainId, calledId, Assert.Single(ids, id => id != calledId));
    }

    /// <summary>
    ///     The report's tree: an app and a class library, with the build of both projects kept in
    ///     <c>out/</c> at the tree root, outside <c>bin</c> and <c>obj</c>, so the IL call graph
    ///     pass reads the tree's own build beside the source analysis.
    /// </summary>
    private static void WriteTree(string root, string program, string libSource)
    {
        var outDir = Path.Combine(root, "out");
        Directory.CreateDirectory(outDir);
        Directory.CreateDirectory(Path.Combine(root, "App"));
        Directory.CreateDirectory(Path.Combine(root, "Lib"));
        File.WriteAllText(Path.Combine(root, "App", "App.csproj"), AppProject);
        File.WriteAllText(Path.Combine(root, "App", "Program.cs"), program);
        File.WriteAllText(Path.Combine(root, "Lib", "Lib.csproj"), LibProject);
        File.WriteAllText(Path.Combine(root, "Lib", "Util.cs"), libSource);

        var lib = EmitFixture.Emit(outDir, "Lib", libSource, "/_/Lib/Util.cs");
        EmitFixture.Emit(outDir, "App", program, "/_/App/Program.cs", lib);
        File.WriteAllText(Path.Combine(outDir, "Lib.deps.json"), """{"libraries":{"Lib/1.0.0":{"type":"project"}}}""");
        File.WriteAllText(Path.Combine(outDir, "App.deps.json"), """{"libraries":{"App/1.0.0":{"type":"project"},"Lib/1.0.0":{"type":"project"}}}""");
    }

}
