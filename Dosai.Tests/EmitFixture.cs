using System.Text;
using Depscan.References;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace Dosai.Tests;

/// <summary>Compiles C# source into a fixture assembly with a portable PDB, for tests that need a built tree.</summary>
internal static class EmitFixture
{
    /// <summary>Compiles a C# source into a fixture library in <paramref name="outputDirectory" />, and returns the assembly's path.</summary>
    public static string Emit(string outputDirectory, string assemblyName, string source, string document, params string[] referencePaths) =>
        Compile(Path.Combine(outputDirectory, $"{assemblyName}.dll"), assemblyName, [(document, source)], referencePaths,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));

    public static string EmitWithUnsafeCode(string outputDirectory, string assemblyName, string source, string document) =>
        Compile(
            Path.Combine(outputDirectory, $"{assemblyName}.dll")
            , assemblyName
            , [(document, source)]
            , []
            , new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, allowUnsafe: true)
        );

    public static string EmitHost(string outputDirectory, string assemblyName, string source, string document, params string[] referencePaths) =>
        Compile(Path.Combine(outputDirectory, $"{assemblyName}.dll"), assemblyName, [(document, source)], referencePaths,
            new CSharpCompilationOptions(OutputKind.ConsoleApplication, deterministic: true));

    /// <summary>
    ///     Compiles C# source trees into the build of an application at <paramref name="dllPath" />,
    ///     with its portable PDB beside it, and returns that path: a Release console application,
    ///     the shape a <c>dotnet build -c Release</c> leaves under <c>bin/</c>, for tests that read
    ///     the build with the IL passes. Every tree names its document, so the PDB's sequence points
    ///     name the lines and files of the tree the test wrote.
    /// </summary>
    public static string EmitApplication(string dllPath, string assemblyName, params (string Document, string Text)[] trees) =>
        Compile(dllPath, assemblyName, trees, [], new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release));

    public static string EmitApplicationWithUnsafeCode(string dllPath, string assemblyName, params (string Document, string Text)[] trees) =>
        Compile(dllPath, assemblyName, trees, [], new CSharpCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release, allowUnsafe: true));

    /// <summary>
    ///     Compiles Visual Basic source trees into the build of an application at
    ///     <paramref name="dllPath" />, with its portable PDB beside it, and returns that path: the
    ///     Visual Basic twin of <see cref="EmitApplication" />.
    /// </summary>
    public static string EmitApplicationVisualBasic(string dllPath, string assemblyName, params (string Document, string Text)[] trees)
    {
        var references = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference).ToList();
        var compilation = Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilation.Create(assemblyName,
            trees.Select(tree => Microsoft.CodeAnalysis.VisualBasic.VisualBasicSyntaxTree.ParseText(SourceText.From(tree.Text, Encoding.UTF8), path: tree.Document)),
            references,
            new Microsoft.CodeAnalysis.VisualBasic.VisualBasicCompilationOptions(OutputKind.ConsoleApplication, optimizationLevel: OptimizationLevel.Release));
        return EmitPortable(compilation, dllPath);
    }

    private static string Compile(string dllPath, string assemblyName, (string Document, string Text)[] trees, string[] referencePaths, CSharpCompilationOptions options)
    {
        var references = FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference)
            .Concat(referencePaths.Select(path => MetadataReference.CreateFromFile(path)))
            .ToList();
        var compilation = CSharpCompilation.Create(assemblyName,
            trees.Select(tree => CSharpSyntaxTree.ParseText(SourceText.From(tree.Text, Encoding.UTF8), path: tree.Document)),
            references,
            options);
        return EmitPortable(compilation, dllPath);
    }

    /// <summary>Emits one compilation (either language) as an assembly with its portable PDB beside it.</summary>
    private static string EmitPortable(Compilation compilation, string dllPath)
    {
        using (var dll = File.Create(dllPath))
        using (var pdb = File.Create(Path.ChangeExtension(dllPath, ".pdb")))
        {
            // The compiler writes a version resource into every assembly, and Windows reads versions from it.
            using var versionResource = compilation.CreateDefaultWin32Resources(
                versionResource: true, noManifest: true, manifestContents: null, iconInIcoFormat: null);
            var emit = compilation.Emit(dll, pdb, win32Resources: versionResource,
                options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb));
            Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        }

        return dllPath;
    }
}
