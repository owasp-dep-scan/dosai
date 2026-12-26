using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Depscan;
using Depscan.References;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Xunit;

namespace Dosai.Tests;

// A `methods` scan of a tree holding the same .NET Framework targeting pack in several
// directories (Hangfire's in-tree NuGet cache under `%USERPROFILE%/.nuget`, with the
// microsoft.netframework.referenceassemblies.net451/net452/net46 packages) died with SIGSEGV.
// Handing a reference assembly's image to a collectible load context registers it in that
// context's binder before the runtime rejects it; the next by-name load of it in that context is
// served from the binder, cached in the process-wide binding cache on the context's own loader
// heap, and fails again, so the entry never gets an assembly and outlives the context's unload.
// The next walk of the cache read freed memory. Whether that walk faults depends on how the freed
// heap is reused, so these tests pin the state that leads there instead of the crash: a reference
// assembly must never reach the runtime loader, so every load of one reaches the context's Load
// override and is refused there.
public sealed class ReferenceAssemblyInspectionTests
{
    [Fact]
    public void InspectionContext_RefusesAReferenceAssemblyOnEveryLoadBeforeTheRuntimeBinderHoldsIt()
    {
        using var fixture = new TempDir();
        var path = EmitReferenceAssembly(fixture.Path, "RefPackApi", "namespace RefPackApi; public class Api { public int Get() => 1; }");
        var refusals = new List<string>();
        var context = new InspectionAssemblyLoadContext([fixture.Path], [], refusals.Add);
        try
        {
            var name = AssemblyName.GetAssemblyName(path);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var exception = Assert.Throws<BadImageFormatException>(() => context.LoadFromAssemblyName(name));
                Assert.Equal(ReferenceAssemblyImage.LoadingReferenceAssemblyHResult, exception.HResult);
                Assert.Equal($"Could not load file or assembly '{name.FullName}'. Reference assemblies cannot be loaded for execution. (0x80131058)", exception.Message);
            }

            // Without the managed refusal the runtime held the image after the first attempt and
            // served the second from its binder, which never called Load again.
            Assert.Equal([path, path], refusals);
            Assert.Empty(context.Assemblies);
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void ReferenceAssemblyImage_MatchesTheRuntimesAttributeByNamespaceAndName()
    {
        using var fixture = new TempDir();
        var reference = EmitReferenceAssembly(fixture.Path, "RefByReference", "namespace RefByReference; public class Api { }");
        // A reference mscorlib declares the attribute itself, so its constructor is a definition.
        var declaring = EmitImplementation(fixture.Path, "RefByDefinition",
            """
            [assembly: System.Runtime.CompilerServices.ReferenceAssembly]
            namespace System.Runtime.CompilerServices
            {
                [System.AttributeUsage(System.AttributeTargets.Assembly)]
                public sealed class ReferenceAssemblyAttribute : System.Attribute { }
            }
            """);
        var otherNamespace = EmitImplementation(fixture.Path, "LookalikeAttribute",
            """
            [assembly: Lookalike.ReferenceAssembly]
            namespace Lookalike
            {
                [System.AttributeUsage(System.AttributeTargets.Assembly)]
                public sealed class ReferenceAssemblyAttribute : System.Attribute { }
            }
            """);
        var implementation = EmitImplementation(fixture.Path, "PlainImplementation", "namespace PlainImplementation; public class Api { public int Get() => 1; }");
        var notAnImage = Path.Combine(fixture.Path, "notes.dll");
        File.WriteAllText(notAnImage, "not a portable executable");

        Assert.Equal("RefByReference", ReferenceAssemblyName(reference)?.Name);
        Assert.Equal("RefByDefinition", ReferenceAssemblyName(declaring)?.Name);
        Assert.Null(ReferenceAssemblyName(otherNamespace));
        Assert.Null(ReferenceAssemblyName(implementation));
        Assert.Null(ReferenceAssemblyName(notAnImage));

        using var stream = File.OpenRead(reference);
        stream.Position = 7;
        _ = ReferenceAssemblyImage.ReferenceAssemblyName(stream);
        Assert.Equal(7, stream.Position);
    }

    [Fact]
    public void MethodsScan_TargetingPackCopiesInSeveralDirectories_CompletesAndReportsTheReferenceAssemblies()
    {
        using var fixture = new TempDir();
        var packs = Enumerable.Range(0, 3).Select(index => Path.Combine(fixture.Path, $"pack{index}")).ToList();
        packs.ForEach(pack => Directory.CreateDirectory(pack));
        var first = EmitReferenceAssembly(packs[0], "RefPackCore", "namespace RefPackCore; public class Item { public string Name => null!; }");
        var second = EmitReferenceAssembly(packs[0], "RefPackExtras", "namespace RefPackExtras; public class Extra { public RefPackCore.Item Item => null!; }", first);
        foreach (var pack in packs.Skip(1))
        {
            File.Copy(first, Path.Combine(pack, Path.GetFileName(first)));
            File.Copy(second, Path.Combine(pack, Path.GetFileName(second)));
        }

        // An implementation assembly beside a copy of the pack, whose signature needs one of them.
        var consumer = EmitImplementation(packs[1], "RefPackConsumer",
            "namespace RefPackConsumer; public class Reader { public int Count() => 2; public RefPackCore.Item? Find() => null; }", first);

        var slice = Depscan.Dosai.GetMethodsSlice(fixture.Path);

        // The row's Path is the root-relative form every record gives (issue #155); the file
        // sits directly under the fixture root.
        Assert.Contains(slice.Methods!, method => method.Path == "pack1/RefPackConsumer.dll" && method.FileName == "RefPackConsumer.dll" && method.Name == "Count");
        Assert.DoesNotContain(slice.Methods!, method => method.FileName is "RefPackCore.dll" or "RefPackExtras.dll");
        var diagnostic = Assert.Single(slice.Diagnostics!, entry => entry.Contains("reference assemblies (ReferenceAssemblyAttribute", StringComparison.Ordinal));
        Assert.StartsWith("6 reference assemblies", diagnostic, StringComparison.Ordinal);
        Assert.Contains("pack0/RefPackCore.dll", diagnostic, StringComparison.Ordinal);
    }

    private static AssemblyName? ReferenceAssemblyName(string path)
    {
        using var stream = File.OpenRead(path);
        return ReferenceAssemblyImage.ReferenceAssemblyName(stream);
    }

    /// <summary>A reference assembly as the compiler emits one: metadata only, with ReferenceAssemblyAttribute.</summary>
    private static string EmitReferenceAssembly(string directory, string assemblyName, string source, params string[] references)
    {
        var path = Emit(directory, assemblyName, source, new EmitOptions(metadataOnly: true, includePrivateMembers: false), references);
        using var peReader = new PEReader(File.OpenRead(path));
        Assert.True(ReferenceAssemblyImage.CarriesReferenceAssemblyAttribute(peReader.GetMetadataReader()));
        return path;
    }

    private static string EmitImplementation(string directory, string assemblyName, string source, params string[] references)
        => Emit(directory, assemblyName, source, new EmitOptions(), references);

    private static string Emit(string directory, string assemblyName, string source, EmitOptions options, string[] references)
    {
        var compilation = CSharpCompilation.Create(assemblyName,
            [CSharpSyntaxTree.ParseText(source, path: $"{assemblyName}.cs")],
            FrameworkReferences.Current.References.Select(entry => (MetadataReference)entry.Reference)
                .Concat(references.Select(reference => MetadataReference.CreateFromFile(reference))),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, nullableContextOptions: NullableContextOptions.Enable));
        var path = Path.Combine(directory, $"{assemblyName}.dll");
        using (var stream = File.Create(path))
        {
            var emit = compilation.Emit(stream, options: options);
            Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)));
        }

        return path;
    }

    private sealed class TempDir : IDisposable
    {
        public TempDir() => Directory.CreateDirectory(Path);

        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dosai-refasm-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }
}
