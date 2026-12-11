using System.Text;
using System.Text.Json;
using Depscan;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Dosai.Tests;

/// <summary>
///     Issue #155: rows read from a dll named the file by whatever path the scan happened to
///     find it under, so `Methods[].Path` and the `EntryPoints[].Path` copied from it held an
///     absolute path (or the typed string of a single-file scan) while every other record gave
///     the root-relative form. The tests hold every form the report swept: a directory scan, a
///     single-file scan, a bin directory scanned from another working directory, and the same
///     tree at two locations, which must give the same output.
/// </summary>
public sealed class Issue155IlInventoryPathTests
{
    private const string AppSource = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Threading.Tasks;

        public static class Program
        {
            public static async Task Main()
            {
                var text = Console.ReadLine() ?? "";
                await Worker.RunAsync(text);
                foreach (var item in Worker.Items(text))
                {
                    Console.WriteLine(item);
                }
            }
        }

        public static class Worker
        {
            public static async Task RunAsync(string path)
            {
                await Task.Yield();
                File.Delete(path);
            }

            public static IEnumerable<string> Items(string prefix)
            {
                yield return prefix;
                yield return prefix.ToUpperInvariant();
            }
        }
        """;

    [Fact]
    public void Methods_RowsReadFromABuiltDll_CarryTheRootRelativePath()
    {
        using var fixture = new TempDir();
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        // A console application, not a library: an entry point must exist for the entry-point
        // row the test reads the path from, and only the assembly's own entry point is one
        // (issue #166).
        Emit(output, "App", AppSource, "Program.cs", OutputKind.ConsoleApplication);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        var ilRows = (slice.Methods ?? []).Where(method => method.FileName == "App.dll" && !string.IsNullOrWhiteSpace(method.AssemblySignature)).ToList();
        Assert.NotEmpty(ilRows);
        Assert.All(ilRows, method => Assert.Equal("out/App.dll", method.Path));

        // The entry point of an async-Main image is the compiler's <Main> wrapper, which the
        // assembly itself names (issue #166); the row read from the dll carries the same
        // root-relative path as the inventory rows the entry point was copied from.
        var entry = Assert.Single((slice.EntryPoints ?? []).Where(ep => ep.Path?.EndsWith("App.dll", StringComparison.Ordinal) == true));
        Assert.Equal("out/App.dll", entry.Path);
        Assert.Equal("<Main>", entry.MethodName);
        Assert.NotNull(entry.MethodId);
    }

    [Fact]
    public void Methods_SingleAssemblyTarget_CarriesTheFileNameAlone()
    {
        using var fixture = new TempDir();
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        Emit(output, "App", AppSource, "Program.cs");

        var slice = Depscan.Dosai.GetMethodsSlice(Path.Combine(output, "App.dll"));

        var ilRows = (slice.Methods ?? []).Where(method => method.FileName == "App.dll" && !string.IsNullOrWhiteSpace(method.AssemblySignature)).ToList();
        Assert.NotEmpty(ilRows);
        Assert.All(ilRows, method => Assert.Equal("App.dll", method.Path));
    }

    [Fact]
    public void Methods_BinDirectoryScannedFromAnotherWorkingDirectory_GivesOneEntryPointNode()
    {
        using var fixture = new TempDir();
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        Emit(output, "App", AppSource, "Program.cs", OutputKind.ConsoleApplication);

        // The test's working directory is the repo's, nowhere near the fixture: a relative
        // path read back against it (the old behaviour) loses the inventory rows and splits
        // the entry point in two.
        var slice = Depscan.Dosai.GetMethodsSlice(output);

        var mainNodes = (slice.CallGraph?.Nodes ?? []).Where(node => node.Id?.Contains(".Main(", StringComparison.Ordinal) == true).ToList();
        Assert.Single(mainNodes);
        var reachability = (slice.Reachability ?? []).Where(reach => reach.NodeId?.Contains(".Main(", StringComparison.Ordinal) == true).ToList();
        Assert.Single(reachability);
        Assert.True(reachability[0].Reachable, "the entry point must reach its own node");
    }

    [Fact]
    public void Methods_AsyncAndIteratorBodies_OfAnAssemblyOnlyInput_StayOneNodeReachableFromTheEntry()
    {
        using var fixture = new TempDir();
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        // Reachability runs from the assembly's own entry point (issue #166), so the fixture
        // must be a console application for the walk to have a start.
        Emit(output, "App", AppSource, "Program.cs", OutputKind.ConsoleApplication);

        var slice = Depscan.Dosai.GetMethodsSlice(output);

        foreach (var member in (string[])["RunAsync", "Items"])
        {
            var nodes = (slice.CallGraph?.Nodes ?? []).Where(node => node.Id?.Contains($".{member}(", StringComparison.Ordinal) == true).ToList();
            Assert.Single(nodes);
            var reach = Assert.Single((slice.Reachability ?? []).Where(reach => reach.NodeId?.Contains($".{member}(", StringComparison.Ordinal) == true));
            Assert.True(reach.Reachable, $"{member} must be reachable from Main");
        }

        var fileDelete = (slice.Reachability ?? []).Where(reach => reach.NodeId?.Contains("File.Delete(", StringComparison.Ordinal) == true).ToList();
        Assert.NotEmpty(fileDelete);
        Assert.All(fileDelete, reach => Assert.True(reach.Reachable, $"File.Delete must be reachable from Main: {reach.NodeId}"));
    }

    [Fact]
    public void Methods_RenamedDll_YieldsItsMembers()
    {
        using var fixture = new TempDir();
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        var dllPath = Emit(output, "App", AppSource, "Program.cs");
        var renamed = Path.Combine(output, "Renamed.dll");
        File.Copy(dllPath, renamed, overwrite: true);

        var slice = Depscan.Dosai.GetMethodsSlice(renamed);

        Assert.NotEmpty(slice.Methods ?? []);
        Assert.Contains(slice.Methods ?? [], method => method.Name == "Main");
    }

    [Fact]
    public void Methods_CaseOnlyFileDifference_YieldsItsMembers()
    {
        using var fixture = new TempDir();
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        var dllPath = Emit(output, "App", AppSource, "Program.cs");
        // A lowercase name stands in for the typed casing a user gives on a case-insensitive
        // file system, where the two names are one file; the rename covers both.
        File.Move(dllPath, Path.Combine(output, "app.dll"), overwrite: true);
        var lowered = Path.Combine(output, "app.dll");

        var slice = Depscan.Dosai.GetMethodsSlice(lowered);

        Assert.NotEmpty(slice.Methods ?? []);
    }

    [Fact]
    public void Methods_LoadedAssemblyWithoutMembers_GivesADiagnostic()
    {
        using var fixture = new TempDir();
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        // An assembly with no types: it loads, but the inventory can read nothing from it.
        Emit(output, "Empty", "// no types", "Empty.cs");

        var slice = Depscan.Dosai.GetMethodsSlice(Path.Combine(output, "Empty.dll"));

        Assert.Empty(slice.Methods ?? []);
        Assert.Contains(slice.Diagnostics ?? [], line => line.Contains("Empty.dll", StringComparison.Ordinal));
    }

    [Fact]
    public void CompilationReferenceSet_EqualVersionTie_NamesRootRelativePaths()
    {
        using var fixture = new TempDir();
        var p1 = Path.Combine(fixture.Path, "pkgs", "p1", "bin");
        var p2 = Path.Combine(fixture.Path, "pkgs", "p2", "bin");
        Directory.CreateDirectory(p1);
        Directory.CreateDirectory(p2);
        Emit(p1, "Foo", "public class Foo { }", "Foo.cs");
        Emit(p2, "Foo", "public class Foo { public void Other() { } }", "Foo.cs");

        var set = new CompilationReferenceSet([], fixture.Path);
        set.AddBuildOutput(Path.Combine(p1, "Foo.dll"), static path => CompilationReferenceSet.CreateFromTreeFile(path));
        set.AddBuildOutput(Path.Combine(p2, "Foo.dll"), static path => CompilationReferenceSet.CreateFromTreeFile(path));

        var diagnostics = string.Join(Environment.NewLine, set.Diagnostics());
        Assert.Contains("kept pkgs/p1/bin/Foo.dll, left out pkgs/p2/bin/Foo.dll", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain(fixture.Path, diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public void Methods_TheSameTreeAtTwoLocations_GivesTheSameOutput()
    {
        using var first = BuildTree("dosai-issue155-a-");
        using var second = BuildTree("dosai-issue155-b-");

        var atFirst = Depscan.Dosai.GetMethodsSlice(Path.Combine(first.Path, "out"));
        var atSecond = Depscan.Dosai.GetMethodsSlice(Path.Combine(second.Path, "out"));

        Assert.Equal(Normalize(atFirst, first.Path), Normalize(atSecond, second.Path));
    }

    /// <summary>The serialized slice with what one run or one location owns masked: the input path, its absolute form and the run time.</summary>
    private static string Normalize(MethodsSlice slice, string root)
    {
        var options = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
        var node = JsonSerializer.SerializeToNode(slice, options);
        MaskRunOwnedValues(node);
        var json = node?.ToJsonString(options) ?? string.Empty;
        // A diagnostic can name the root inside a JSON string, where a Windows path's
        // backslashes are escaped, so the escaped form is masked first.
        return json.Replace(root.Replace("\\", "\\\\", StringComparison.Ordinal), "ROOT", StringComparison.Ordinal)
            .Replace(root, "ROOT", StringComparison.Ordinal)
            .Replace(root.Replace('\\', '/'), "ROOT", StringComparison.Ordinal);
    }

    private static void MaskRunOwnedValues(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonObject Object)
        {
            foreach (var property in Object)
            {
                if (property.Key is "GeneratedAt" or "InputPath" or "InputFullPath" or "AnalyzerBuild" && property.Value is not null)
                {
                    Object[property.Key] = "MASKED";
                }
                else
                {
                    MaskRunOwnedValues(property.Value);
                }
            }
        }
        else if (node is System.Text.Json.Nodes.JsonArray array)
        {
            foreach (var item in array)
            {
                MaskRunOwnedValues(item);
            }
        }
    }

    private static TempDir BuildTree(string prefix)
    {
        var fixture = new TempDir(prefix);
        var output = Path.Combine(fixture.Path, "out");
        Directory.CreateDirectory(output);
        Emit(output, "App", AppSource, "Program.cs");
        return fixture;
    }

    private static string Emit(string outputDirectory, string assemblyName, string source, string document, OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
    {
        var metadata = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference).ToList();
        var compilation = CSharpCompilation.Create(assemblyName,
            [CSharpSyntaxTree.ParseText(SourceText.From(source, Encoding.UTF8), path: document)],
            metadata,
            new CSharpCompilationOptions(outputKind, nullableContextOptions: NullableContextOptions.Enable));
        var dllPath = Path.Combine(outputDirectory, $"{assemblyName}.dll");
        using (var dll = File.Create(dllPath))
        using (var pdb = File.Create(Path.ChangeExtension(dllPath, ".pdb")))
        {
            var emit = compilation.Emit(dll, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        }

        return dllPath;
    }

    private sealed class TempDir(string prefix = "dosai-issue155-") : IDisposable
    {
        public TempDir() : this("dosai-issue155-")
        {
        }

        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
