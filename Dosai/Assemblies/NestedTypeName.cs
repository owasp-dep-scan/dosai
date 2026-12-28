using System.Reflection.Metadata;

namespace Depscan.Assemblies;

internal static class NestedTypeName
{
    /// <summary>Inspected metadata is untrusted: types that name each other as outer ones never end.</summary>
    private const int MaxDepth = 64;

    public static string Of(MetadataReader reader, TypeDefinition type, char separator)
    {
        var name = reader.GetString(type.Name);
        for (var depth = 0; depth < MaxDepth && !type.GetDeclaringType().IsNil; depth++)
        {
            type = reader.GetTypeDefinition(type.GetDeclaringType());
            name = $"{reader.GetString(type.Name)}{separator}{name}";
        }

        return TypeForwarding.FullName(reader.GetString(type.Namespace), name);
    }

    public static string Of(MetadataReader reader, TypeReference type, char separator)
    {
        var name = reader.GetString(type.Name);
        for (var depth = 0; depth < MaxDepth && type.ResolutionScope.Kind == HandleKind.TypeReference; depth++)
        {
            type = reader.GetTypeReference((TypeReferenceHandle)type.ResolutionScope);
            name = $"{reader.GetString(type.Name)}{separator}{name}";
        }

        return TypeForwarding.FullName(reader.GetString(type.Namespace), name);
    }
}
