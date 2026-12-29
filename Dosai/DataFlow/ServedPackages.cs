using System.Reflection.Metadata;

namespace Depscan.DataFlow;

/// <summary>
///     The packages whose controllers an application serves. The SDK writes an
///     <c>ApplicationPartAttribute</c> into the application for every reference that uses ASP.NET
///     Core MVC, whether or not the application maps controllers, so both are needed: the attribute
///     names the package, and a call such as <c>MapControllers</c> exposes its routes.
/// </summary>
internal static class ServedPackages
{
    private static readonly HashSet<string> MappingMethods = new(StringComparer.Ordinal)
    {
        "MapControllers", "MapControllerRoute", "MapDefaultControllerRoute", "MapAreaControllerRoute",
        "MapDynamicControllerRoute", "MapFallbackToController", "MapFallbackToAreaController",
        "UseMvc", "UseMvcWithDefaultRoute"
    };

    private static readonly HashSet<string> MappingTypes = new(StringComparer.Ordinal)
    {
        "ControllerEndpointRouteBuilderExtensions", "MvcApplicationBuilderExtensions"
    };

    /// <summary>The simple names of the served assemblies, or none when no application assembly maps controllers.</summary>
    public static IReadOnlySet<string> Names(IReadOnlyList<MetadataReader> applicationAssemblies)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (applicationAssemblies.Any(MapsControllers))
        {
            names.UnionWith(applicationAssemblies.SelectMany(ApplicationParts));
        }

        return names;
    }

    private static bool MapsControllers(MetadataReader reader) => reader.MemberReferences
        .Select(reader.GetMemberReference)
        .Any(member => member.Parent.Kind == HandleKind.TypeReference &&
            MappingMethods.Contains(reader.GetString(member.Name)) &&
            MappingTypes.Contains(reader.GetString(reader.GetTypeReference((TypeReferenceHandle)member.Parent).Name)));

    private static IEnumerable<string> ApplicationParts(MetadataReader reader)
    {
        if (!reader.IsAssembly)
        {
            yield break;
        }

        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (IsApplicationPart(reader, attribute) && ReadName(reader, attribute) is { } name)
            {
                yield return name;
            }
        }
    }

    private static bool IsApplicationPart(MetadataReader reader, CustomAttribute attribute)
    {
        if (attribute.Constructor.Kind != HandleKind.MemberReference)
        {
            return false;
        }

        var parent = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference)
        {
            return false;
        }

        var type = reader.GetTypeReference((TypeReferenceHandle)parent);
        return reader.StringComparer.Equals(type.Name, "ApplicationPartAttribute") &&
            reader.StringComparer.Equals(type.Namespace, "Microsoft.AspNetCore.Mvc.ApplicationParts");
    }

    /// <summary>The attribute's one argument, the assembly's name; null when the blob is damaged.</summary>
    private static string? ReadName(MetadataReader reader, CustomAttribute attribute)
    {
        try
        {
            var blob = reader.GetBlobReader(attribute.Value);
            return blob.ReadUInt16() == 1 ? blob.ReadSerializedString()?.Split(',', 2)[0].Trim() : null;
        }
        catch (BadImageFormatException)
        {
            return null;
        }
    }
}
