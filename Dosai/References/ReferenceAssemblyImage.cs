using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Depscan.References;

/// <summary>
///     Recognizes reference assemblies before an inspection load context hands them to the
///     runtime loader.
/// </summary>
/// <remarks>
///     The runtime accepts a reference assembly's image into a load context's binder and only
///     then rejects it (<c>PEAssembly::ValidateForExecution</c>, COR_E_LOADING_REFERENCE_ASSEMBLY).
///     The next by-name bind of that assembly in the same context finds it in the binder, caches
///     the bound file in the process-wide binding cache on the collectible context's own loader
///     heap, and fails again, so the cache entry never gets an assembly. Unloading the context
///     removes cache entries by assembly only, leaves this one in the map, and frees the heap it
///     lives on; the next walk of the cache (the parent-assembly chain a later bind failure
///     builds for its message, or the next context's unload) reads freed memory and the process
///     dies with SIGSEGV. A tree that holds the same targeting pack in several directories, such
///     as an in-tree NuGet cache with several <c>microsoft.netframework.referenceassemblies.*</c>
///     packages, reaches that path within a few hundred files. Refusing the image in managed code
///     keeps it out of the binder, and the caller sees the same exception the runtime threw.
/// </remarks>
internal static class ReferenceAssemblyImage
{
    /// <summary>COR_E_LOADING_REFERENCE_ASSEMBLY, the HRESULT of the runtime's own refusal.</summary>
    internal const int LoadingReferenceAssemblyHResult = unchecked((int)0x80131058);

    private const string AttributeNamespace = "System.Runtime.CompilerServices";
    private const string AttributeName = "ReferenceAssemblyAttribute";

    /// <summary>
    ///     The assembly's identity when the image is a reference assembly, else null. A stream
    ///     that is not a readable assembly gives null, so the runtime reports its own error. The
    ///     stream's position is restored.
    /// </summary>
    internal static AssemblyName? ReferenceAssemblyName(Stream stream)
    {
        var start = stream.Position;
        try
        {
            using var peReader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!peReader.HasMetadata)
            {
                return null;
            }

            var reader = peReader.GetMetadataReader();
            if (!reader.IsAssembly || !CarriesReferenceAssemblyAttribute(reader))
            {
                return null;
            }

            return reader.GetAssemblyDefinition().GetAssemblyName();
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or IOException or ArgumentException)
        {
            return null;
        }
        finally
        {
            stream.Position = start;
        }
    }

    /// <summary>
    ///     Whether the assembly definition carries
    ///     <c>System.Runtime.CompilerServices.ReferenceAssemblyAttribute</c>, matched by namespace
    ///     and name as the runtime matches it. The attribute type is a reference in most reference
    ///     assemblies and a definition in a reference <c>mscorlib</c>, which declares it.
    /// </summary>
    internal static bool CarriesReferenceAssemblyAttribute(MetadataReader reader)
    {
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var constructor = reader.GetCustomAttribute(handle).Constructor;
            var type = constructor.Kind switch
            {
                HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
                HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
                _ => default
            };
            switch (type.Kind)
            {
                case HandleKind.TypeReference:
                {
                    var reference = reader.GetTypeReference((TypeReferenceHandle)type);
                    if (reader.StringComparer.Equals(reference.Name, AttributeName) && reader.StringComparer.Equals(reference.Namespace, AttributeNamespace))
                    {
                        return true;
                    }

                    break;
                }
                case HandleKind.TypeDefinition:
                {
                    var definition = reader.GetTypeDefinition((TypeDefinitionHandle)type);
                    if (reader.StringComparer.Equals(definition.Name, AttributeName) && reader.StringComparer.Equals(definition.Namespace, AttributeNamespace))
                    {
                        return true;
                    }

                    break;
                }
            }
        }

        return false;
    }

    /// <summary>The exception the runtime throws for a reference assembly, with its message and HRESULT.</summary>
    internal static BadImageFormatException Refusal(AssemblyName name, string path)
        => new($"Could not load file or assembly '{name.FullName}'. Reference assemblies cannot be loaded for execution. (0x80131058)", path)
        {
            HResult = LoadingReferenceAssemblyHResult
        };
}
