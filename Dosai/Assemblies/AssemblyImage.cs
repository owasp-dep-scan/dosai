using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Depscan.Infrastructure;
using Depscan.References;

namespace Depscan.Assemblies;

internal enum ImageKind
{
    Managed,
    Native,
    Unreadable
}

/// <summary>
///     What an image's headers and metadata say about a file the inventory could not read, or read
///     in part. Every question opens the file afresh and answers without loading it.
/// </summary>
internal static class AssemblyImage
{
    /// <summary>A file that parses as a PE image without a CLR header is native.</summary>
    public static ImageKind Classify(string file) => Ask(file, peReader =>
    {
        if (peReader is { HasMetadata: true, PEHeaders.CorHeader: not null })
        {
            return ImageKind.Managed;
        }

        return peReader.PEHeaders is { IsCoffOnly: false, CorHeader: null } ? ImageKind.Native : ImageKind.Unreadable;
    }, ImageKind.Unreadable);

    /// <summary>Why the runtime would not load the file, in words that carry no path.</summary>
    public static string RefusalReason(string file, Exception exception)
    {
        if (exception is not (BadImageFormatException or FileLoadException or FileNotFoundException))
        {
            return $"{exception.GetType().Name} while loading";
        }

        var platform = Ask(file, PlatformReason, null);
        if (platform is not null)
        {
            return platform;
        }

        return exception is BadImageFormatException ? "damaged image" : $"{exception.GetType().Name} while loading";
    }

    /// <summary>The public members the file's types declare, or those of the types given.</summary>
    public static int? DeclaredPublicMembers(string file, Func<int, bool>? typeToken = null)
        => Ask<int?>(file, peReader =>
    {
        var reader = peReader.GetMetadataReader();
        return reader.TypeDefinitions
            .Where(handle => typeToken?.Invoke(MetadataTokens.GetToken(handle)) != false)
            .Sum(handle => DeclaredPublicMembers(reader, reader.GetTypeDefinition(handle), null));
    }, null);

    /// <summary>The public members that the given types declare, each of the kind given with it.</summary>
    public static int DeclaredPublicMembers(string file, IReadOnlyList<(int TypeToken, MemberTypes Kind)> kinds)
        => Ask(file, peReader =>
        {
            var reader = peReader.GetMetadataReader();
            TypeDefinition TypeOf(int token)
                => reader.GetTypeDefinition((TypeDefinitionHandle)MetadataTokens.EntityHandle(token));
            return kinds.Sum(entry => DeclaredPublicMembers(reader, TypeOf(entry.TypeToken), entry.Kind));
        }, 0);

    public static Guid? ModuleVersionId(string file) => Ask<Guid?>(file, peReader =>
    {
        var reader = peReader.GetMetadataReader();
        return reader.GetGuid(reader.GetModuleDefinition().Mvid);
    }, null);

    public static bool IsReferenceAssembly(string file)
        => Ask(file,
            peReader => ReferenceAssemblyImage.CarriesReferenceAssemblyAttribute(peReader.GetMetadataReader()), false);

    private static T Ask<T>(string file, Func<PEReader, T> question, T otherwise)
    {
        try
        {
            // FileShare.Delete matches the other metadata readers, and the confined open refuses a
            // tree file whose resolved location leaves the tree and never blocks on a FIFO.
            using var stream = SafeFileRead.OpenRead(file);
            if (stream.ReadByte() != 'M' || stream.ReadByte() != 'Z')
            {
                return otherwise;
            }

            stream.Position = 0;
            using var peReader = new PEReader(stream);
            return question(peReader);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return otherwise;
        }
    }

    private static string? PlatformReason(PEReader peReader)
    {
        var header = peReader.PEHeaders.CorHeader;
        if (header is null)
        {
            return null;
        }

        var reasons = new List<string>();
        // ReadyToRun images also carry native code and clear ILOnly; they have a native header.
        var mixedMode = !header.Flags.HasFlag(CorFlags.ILOnly) && header.ManagedNativeHeaderDirectory.Size == 0;
        if (mixedMode)
        {
            reasons.Add("a mixed-mode image with native code, such as C++/CLI");
        }

        var machine = peReader.PEHeaders.CoffHeader.Machine;
        var requires32Bit = header.Flags.HasFlag(CorFlags.Requires32Bit) && !header.Flags.HasFlag(CorFlags.Prefers32Bit)
                            || mixedMode && machine == Machine.I386;
        if (requires32Bit && Environment.Is64BitProcess)
        {
            reasons.Add("built for 32-bit x86, which a 64-bit runtime refuses to load");
        }
        else if (machine != Machine.I386 && !RunsHere(machine))
        {
            reasons.Add($"built for another processor or operating system (machine 0x{(int)machine:X4})");
        }

        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    private static bool RunsHere(Machine machine) => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => machine == Machine.Amd64,
        Architecture.Arm64 => machine == Machine.Arm64,
        Architecture.X86 => machine == Machine.I386,
        _ => false
    };

    // The rows reflection lists for a type, less the inherited ones.
    private static int DeclaredPublicMembers(MetadataReader reader, TypeDefinition type, MemberTypes? kind)
    {
        bool Wanted(MemberTypes candidate) => kind is null || kind == candidate;
        bool IsPublic(MethodDefinitionHandle handle) => !handle.IsNil
            && (reader.GetMethodDefinition(handle).Attributes & MethodAttributes.MemberAccessMask)
            == MethodAttributes.Public;

        var count = 0;
        foreach (var handle in type.GetMethods().Where(IsPublic))
        {
            var method = reader.GetMethodDefinition(handle);
            var name = reader.GetString(method.Name);
            var isStatic = method.Attributes.HasFlag(MethodAttributes.Static);
            count += name switch
            {
                ".ctor" => Wanted(MemberTypes.Constructor) && !isStatic ? 1 : 0,
                ".cctor" => 0,
                _ => Wanted(MemberTypes.Method) ? 1 : 0
            };
        }

        if (Wanted(MemberTypes.Field))
        {
            count += type.GetFields().Count(handle =>
                (reader.GetFieldDefinition(handle).Attributes & FieldAttributes.FieldAccessMask)
                == FieldAttributes.Public);
        }

        if (Wanted(MemberTypes.Property))
        {
            count += type.GetProperties().Select(handle => reader.GetPropertyDefinition(handle).GetAccessors())
                .Count(accessors => IsPublic(accessors.Getter) || IsPublic(accessors.Setter));
        }

        if (Wanted(MemberTypes.Event))
        {
            count += type.GetEvents().Count(handle => IsPublic(reader.GetEventDefinition(handle).GetAccessors().Adder));
        }

        return count;
    }
}
