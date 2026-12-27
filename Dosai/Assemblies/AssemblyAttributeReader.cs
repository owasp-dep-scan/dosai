using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Depscan.Infrastructure;
using Depscan.Model;

namespace Depscan.Assemblies;

/// <summary>
///     Reads a member's custom attributes from metadata one at a time, for a member whose list
///     reflection cannot give: it fails as a whole when one attribute or argument names a type
///     that cannot be resolved. An attribute whose arguments cannot be decoded keeps its name.
/// </summary>
internal sealed class AssemblyAttributeReader(Assembly assembly, string filePath) : IDisposable
{
    private PEReader? _image;

    public void Dispose() => _image?.Dispose();

    /// <summary>The attributes of the member, and whether each of them is there with its arguments.</summary>
    public (List<CustomAttributeInfo> Attributes, bool Complete) Read(MemberInfo member)
    {
        var attributes = new List<CustomAttributeInfo>();
        // Reflection adds the pseudo attributes (DllImport, MarshalAs, FieldOffset), which metadata lacks.
        var complete = !HasPseudoAttributes(member);
        try
        {
            _image ??= new PEReader(SafeFileRead.OpenRead(filePath));
            var reader = _image.GetMetadataReader();
            var entity = MetadataTokens.EntityHandle(member.MetadataToken);
            foreach (var handle in reader.GetCustomAttributes(entity))
            {
                var attribute = reader.GetCustomAttribute(handle);
                if (TypeOf(reader, attribute.Constructor) is not { } fullName)
                {
                    complete = false;
                    continue;
                }

                var info = new CustomAttributeInfo { Name = SimpleName(fullName), FullName = fullName };
                complete &= TryDecode(attribute, info);
                attributes.Add(info);
            }
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or UnauthorizedAccessException
                                      or InvalidOperationException or ArgumentException)
        {
            complete = false;
        }

        return (attributes, complete);
    }

    private static bool HasPseudoAttributes(MemberInfo member) => member switch
    {
        MethodInfo method => method.Attributes.HasFlag(System.Reflection.MethodAttributes.PinvokeImpl),
        System.Reflection.FieldInfo field => field.Attributes.HasFlag(System.Reflection.FieldAttributes.HasFieldMarshal)
                           || field.DeclaringType?.IsExplicitLayout == true,
        _ => false
    };

    private bool TryDecode(CustomAttribute attribute, CustomAttributeInfo info)
    {
        info.ConstructorArguments = [];
        info.NamedArguments = [];
        try
        {
            var value = attribute.DecodeValue(new Types(this));
            info.ConstructorArguments = value.FixedArguments.Select(a => Argument(a.Type, a.Value)).ToList();
            info.NamedArguments = value.NamedArguments
                .Select(a => new NamedArgumentInfo { Name = a.Name, Value = Text(a.Value) })
                .ToList();
            return true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return false;
        }
    }

    // The encoding reflection's arguments have (see Dosai.ToAttributeArgumentInfo).
    private static CustomAttributeArgumentInfo Argument(string type, object? value)
    {
        var info = new CustomAttributeArgumentInfo { Type = type };
        if (value is null)
        {
            info.IsNull = true;
            info.IsArray = type.EndsWith("[]", StringComparison.Ordinal);
        }
        else if (value is ImmutableArray<CustomAttributeTypedArgument<string>> elements)
        {
            info.IsArray = true;
            info.Elements = elements.Select(element => Argument(element.Type, element.Value)).ToList();
        }
        else
        {
            info.Value = Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        return info;
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        ImmutableArray<CustomAttributeTypedArgument<string>> elements =>
            string.Join(",", elements.Select(element => Text(element.Value) ?? string.Empty)),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };

    private static string? TypeOf(MetadataReader reader, EntityHandle constructor)
    {
        var type = constructor.Kind switch
        {
            HandleKind.MemberReference => reader.GetMemberReference((MemberReferenceHandle)constructor).Parent,
            HandleKind.MethodDefinition =>
                reader.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType(),
            _ => default
        };

        return type.Kind switch
        {
            HandleKind.TypeReference => NameOf(reader, (TypeReferenceHandle)type),
            HandleKind.TypeDefinition when !type.IsNil => NameOf(reader, (TypeDefinitionHandle)type),
            _ => null
        };
    }

    private static string NameOf(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var type = reader.GetTypeDefinition(handle);
        var name = reader.GetString(type.Name);
        return type.GetDeclaringType() is { IsNil: false } outer
            ? $"{NameOf(reader, outer)}+{name}"
            : Qualified(reader.GetString(type.Namespace), name);
    }

    private static string NameOf(MetadataReader reader, TypeReferenceHandle handle)
    {
        var type = reader.GetTypeReference(handle);
        var name = reader.GetString(type.Name);
        return type.ResolutionScope.Kind == HandleKind.TypeReference
            ? $"{NameOf(reader, (TypeReferenceHandle)type.ResolutionScope)}+{name}"
            : Qualified(reader.GetString(type.Namespace), name);
    }

    private static string Qualified(string space, string name) => space.Length == 0 ? name : $"{space}.{name}";

    private static string SimpleName(string fullName) => fullName[(fullName.LastIndexOfAny(['.', '+']) + 1)..];

    // An enum's width is needed to decode past it, so an enum that cannot be resolved fails the decode.
    private Type Resolve(string name)
    {
        if (typeof(object).Assembly.GetType(name) is { } core)
        {
            return core;
        }

        if (assembly.GetType(name) is { } own)
        {
            return own;
        }

        var context = AssemblyLoadContext.GetLoadContext(assembly);
        foreach (var reference in assembly.GetReferencedAssemblies())
        {
            try
            {
                if (context?.LoadFromAssemblyName(reference).GetType(name) is { } referenced)
                {
                    return referenced;
                }
            }
            catch (Exception e) when (e is IOException or BadImageFormatException)
            {
                // Another reference may hold the type.
            }
        }

        throw new BadImageFormatException($"The enum {name} cannot be resolved.");
    }

    private sealed class Types(AssemblyAttributeReader owner) : ICustomAttributeTypeProvider<string>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => "System." + typeCode;
        public string GetSystemType() => "System.Type";
        public string GetSZArrayType(string elementType) => elementType + "[]";

        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
            => NameOf(reader, handle);

        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
            => NameOf(reader, handle);

        // A serialized name carries assembly names, also on its type arguments; Type.ToString does not.
        public string GetTypeFromSerializedName(string name) =>
            TypeName.TryParse(name, out var parsed) ? Spelled(parsed) : name;

        private static string Spelled(TypeName type)
        {
            if (type.IsArray)
            {
                return $"{Spelled(type.GetElementType())}[{new string(',', type.GetArrayRank() - 1)}]";
            }

            return type.IsConstructedGenericType
                ? type.GetGenericTypeDefinition().FullName + "["
                  + string.Join(",", type.GetGenericArguments().Select(Spelled)) + "]"
                : type.FullName;
        }

        // TypeCode and PrimitiveTypeCode name the integral types alike.
        public PrimitiveTypeCode GetUnderlyingEnumType(string type)
        {
            var underlying = owner.Resolve(type).GetEnumUnderlyingType();
            return Enum.Parse<PrimitiveTypeCode>(System.Type.GetTypeCode(underlying).ToString());
        }

        public bool IsSystemType(string type) => type == "System.Type";
    }
}
