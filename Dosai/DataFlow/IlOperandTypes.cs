using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Depscan.Assemblies;

namespace Depscan.DataFlow;

// The called member of an IL instruction as the table of OperandSafeMembers.cs reads it. Names are
// read with the bounded signature reader of IlSignatureTypes, and an enum is told apart from a
// struct by its definition, in this assembly or in the one a type reference names.
public static partial class DataFlowAnalyzer
{
    private const string EnumMark = "enum ";

    /// <summary>
    ///     The member a call instruction names, with <paramref name="constrained" />, the type of a
    ///     <c>constrained.</c> prefix, as the receiver of the <c>object</c> method it calls. Null
    ///     when the token names no method or the metadata does not read.
    /// </summary>
    private static CalledMember? ReadCalledMember(MetadataReader reader, int token, int? constrained,
        Func<TypeReferenceHandle, bool> isEnum)
    {
        try
        {
            var style = new IlSignatureTypes.Style(
                (metadata, handle) => RenderTypeName(metadata, handle, isEnum),
                element => element.ToString(), Lenient: true);
            var handle = MetadataTokens.EntityHandle(token);
            List<OperandShape> methodArguments = [];
            if (handle.Kind == HandleKind.MethodSpecification)
            {
                var specification = reader.GetMethodSpecification((MethodSpecificationHandle)handle);
                methodArguments = IlSignatureTypes.MethodSpecificationArguments(reader, specification.Signature, style)
                    .Select(argument => ParseOperandShape(argument, null, [])).ToList();
                handle = specification.Method;
            }

            var (name, signature, parent) = handle.Kind switch
            {
                HandleKind.MemberReference =>
                    MemberParts(reader, reader.GetMemberReference((MemberReferenceHandle)handle)),
                HandleKind.MethodDefinition =>
                    MethodParts(reader, reader.GetMethodDefinition((MethodDefinitionHandle)handle)),
                _ => default
            };
            if (name is null)
            {
                return null;
            }

            var type = ReadOperandShape(reader, parent, style);
            var parameters = ReadParameterTypes(reader, signature, style)
                .Select(parameter => ParseOperandShape(parameter, type.Argument, methodArguments)).ToList();
            if (constrained is int prefix && type.Name is "System.Object" or "System.ValueType")
            {
                type = ReadOperandShape(reader, MetadataTokens.EntityHandle(prefix), style);
            }

            return new CalledMember(type, name, parameters);
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException
            or InvalidCastException)
        {
            return null;
        }
    }

    /// <summary>The type a <c>box</c> instruction names, or null when the metadata does not read.</summary>
    private static OperandShape? ReadBoxedType(MetadataReader reader, int token,
        Func<TypeReferenceHandle, bool> isEnum)
    {
        try
        {
            var style = new IlSignatureTypes.Style(
                (metadata, handle) => RenderTypeName(metadata, handle, isEnum),
                element => element.ToString(), Lenient: true);
            return ReadOperandShape(reader, MetadataTokens.EntityHandle(token), style);
        }
        catch (Exception ex) when (ex is BadImageFormatException or InvalidOperationException or ArgumentException
            or InvalidCastException)
        {
            return null;
        }
    }

    private static (string? Name, BlobHandle Signature, EntityHandle Parent) MemberParts(MetadataReader reader,
        MemberReference member) =>
        (reader.GetString(member.Name), member.Signature, member.Parent);

    private static (string? Name, BlobHandle Signature, EntityHandle Parent) MethodParts(MetadataReader reader,
        MethodDefinition method) =>
        (reader.GetString(method.Name), method.Signature, method.GetDeclaringType());

    private static OperandShape ReadOperandShape(MetadataReader reader, EntityHandle handle,
        IlSignatureTypes.Style style)
    {
        var rendered = string.Empty;
        if (handle.Kind == HandleKind.TypeSpecification)
        {
            var blob = reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)handle).Signature);
            rendered = IlSignatureTypes.Read(reader, ref blob, style);
        }
        else if (handle.Kind is HandleKind.TypeDefinition or HandleKind.TypeReference)
        {
            rendered = style.TypeName(reader, handle);
        }

        return ParseOperandShape(rendered, null, []);
    }

    private static List<string> ReadParameterTypes(MetadataReader reader, BlobHandle signature,
        IlSignatureTypes.Style style)
    {
        var blob = reader.GetBlobReader(signature);
        var header = blob.ReadSignatureHeader();
        if (header.IsGeneric) blob.ReadCompressedInteger();
        var count = blob.ReadCompressedInteger();
        _ = IlSignatureTypes.Read(reader, ref blob, style);
        var parameters = new List<string>();
        for (var index = 0; index < count && blob.RemainingBytes > 0; index++)
        {
            parameters.Add(IlSignatureTypes.Read(reader, ref blob, style));
        }

        return parameters;
    }

    /// <summary>A type's full name, nesting included, marked when it is an enum.</summary>
    private static string RenderTypeName(MetadataReader reader, EntityHandle handle,
        Func<TypeReferenceHandle, bool> isEnum)
    {
        if (handle.Kind == HandleKind.TypeDefinition)
        {
            var definition = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
            var name = QualifiedName(reader, definition);
            return DerivesFromEnum(reader, definition) ? EnumMark + name : name;
        }

        var reference = (TypeReferenceHandle)handle;
        var full = QualifiedName(reader, reader.GetTypeReference(reference));
        var plain = PlainValueTypes.Contains(ArityMark.Replace(full, string.Empty));
        return !plain && isEnum(reference) ? EnumMark + full : full;
    }

    private static string QualifiedName(MetadataReader reader, TypeDefinition type)
    {
        var name = reader.GetString(type.Name);
        for (var depth = 0; depth < DependencyReachIndex.MaxNestingDepth && !type.GetDeclaringType().IsNil; depth++)
        {
            type = reader.GetTypeDefinition(type.GetDeclaringType());
            name = $"{reader.GetString(type.Name)}.{name}";
        }

        return TypeForwarding.FullName(reader.GetString(type.Namespace), name);
    }

    private static string QualifiedName(MetadataReader reader, TypeReference type)
    {
        var name = reader.GetString(type.Name);
        for (var depth = 0;
             depth < DependencyReachIndex.MaxNestingDepth && type.ResolutionScope.Kind == HandleKind.TypeReference;
             depth++)
        {
            type = reader.GetTypeReference((TypeReferenceHandle)type.ResolutionScope);
            name = $"{reader.GetString(type.Name)}.{name}";
        }

        return TypeForwarding.FullName(reader.GetString(type.Namespace), name);
    }

    /// <summary>An interface has no base type: its handle is nil, of the type definition kind.</summary>
    private static bool DerivesFromEnum(MetadataReader reader, TypeDefinition type)
    {
        if (type.BaseType.IsNil) return false;

        var baseName = type.BaseType.Kind switch
        {
            HandleKind.TypeReference =>
                QualifiedName(reader, reader.GetTypeReference((TypeReferenceHandle)type.BaseType)),
            HandleKind.TypeDefinition =>
                QualifiedName(reader, reader.GetTypeDefinition((TypeDefinitionHandle)type.BaseType)),
            _ => null
        };
        return baseName == "System.Enum";
    }

    /// <summary>
    ///     The type a rendered signature element names. <c>!0</c> is the type argument of the
    ///     declaring type and <c>!!n</c> the method's; only a single type argument is read.
    /// </summary>
    private static OperandShape ParseOperandShape(string rendered, OperandShape? typeArgument,
        IReadOnlyList<OperandShape> methodArguments)
    {
        var text = rendered.TrimEnd('&');
        if (text.EndsWith("[]", StringComparison.Ordinal))
        {
            return OperandShape.Of(ParseOperandShape(text[..^2], typeArgument, methodArguments).Name + "[]");
        }

        if (text.StartsWith("!!", StringComparison.Ordinal))
        {
            return int.TryParse(text.AsSpan(2), out var index) && index < methodArguments.Count
                ? methodArguments[index]
                : OperandShape.Of(text);
        }

        if (text == "!0" && typeArgument is not null)
        {
            return typeArgument;
        }

        var isEnum = text.StartsWith(EnumMark, StringComparison.Ordinal);
        if (isEnum) text = text[EnumMark.Length..];
        OperandShape? argument = null;
        if (text.EndsWith('>') && ArityMark.Match(text) is { Success: true } arity &&
            text.IndexOf('<', arity.Index) is var open and >= 0)
        {
            argument = ParseOperandShape(text[(open + 1)..^1], typeArgument, methodArguments);
            text = text[..open];
        }

        text = ArityMark.Replace(text, string.Empty);
        return OperandShape.Of(KeywordTypeNames.GetValueOrDefault(text, text), argument, isEnum);
    }

    /// <summary>Full names of the types <see cref="IlSignatureTypes" /> writes as a keyword or a type code.</summary>
    private static readonly Dictionary<string, string> KeywordTypeNames = new(StringComparer.Ordinal)
    {
        ["bool"] = "System.Boolean", ["char"] = "System.Char", ["sbyte"] = "System.SByte", ["byte"] = "System.Byte",
        ["short"] = "System.Int16", ["ushort"] = "System.UInt16", ["int"] = "System.Int32", ["uint"] = "System.UInt32",
        ["long"] = "System.Int64", ["ulong"] = "System.UInt64", ["float"] = "System.Single",
        ["double"] = "System.Double", ["string"] = "System.String", ["object"] = "System.Object",
        ["IntPtr"] = "System.IntPtr", ["UIntPtr"] = "System.UIntPtr"
    };
}
