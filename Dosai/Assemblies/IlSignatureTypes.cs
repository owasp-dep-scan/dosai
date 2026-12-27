using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Depscan.CallGraphs;
using Depscan.DataFlow;

namespace Depscan.Assemblies;

/// <summary>
///     Signature type rendering shared by the IL passes (the assembly data-flow pass of <see cref="DataFlowAnalyzer" />
///     and <see cref="AssemblyCallGraphAnalyzer" />). The two passes name a type definition or
///     reference differently and disagree on how a few malformed or rarely seen element types
///     render, so each passes a <see cref="Style" />; everything else is one implementation.
/// </summary>
internal static class IlSignatureTypes
{
    /// <summary>
    ///     Nesting levels a signature type read follows. Every recursive shape here consumes at
    ///     least one byte per level, so a crafted blob could otherwise drive the recursion as deep
    ///     as the blob heap is long and overflow the stack; real signatures nest a handful of
    ///     levels.
    /// </summary>
    internal const int MaxDepth = 64;

    /// <summary>
    ///     How one pass renders a signature. <paramref name="TypeName" /> names a TypeDef or
    ///     TypeRef row, <paramref name="OtherElement" /> any element type without a C# keyword,
    ///     and <paramref name="Lenient" /> reads a class, value type or by-reference element with
    ///     nothing after it as <c>object</c> or as the element type code, where the strict style
    ///     reads past the end (the caller's catch then answers for the signature).
    /// </summary>
    internal sealed record Style(Func<MetadataReader, EntityHandle, string> TypeName, Func<SignatureTypeCode, string> OtherElement, bool Lenient);

    public static string Read(MetadataReader reader, ref BlobReader blob, Style style) => Read(reader, ref blob, style, 0);

    private static string Read(MetadataReader reader, ref BlobReader blob, Style style, int depth)
    {
        if (blob.RemainingBytes <= 0 || depth > MaxDepth)
        {
            return string.Empty;
        }

        var raw = blob.ReadByte();
        if (raw == 0x15) // GENERICINST
        {
            var genericType = Read(reader, ref blob, style, depth + 1);
            var argumentCount = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
            var arguments = new List<string>();
            for (var i = 0; i < argumentCount && blob.RemainingBytes > 0; i++) arguments.Add(Read(reader, ref blob, style, depth + 1));
            return $"{genericType}<{string.Join(',', arguments)}>";
        }

        if (raw is 0x11 or 0x12) // valuetype/class followed by a TypeDefOrRef coded token
        {
            return style.Lenient && blob.RemainingBytes <= 0 ? "object" : ResolveTypeDefOrRef(reader, blob.ReadCompressedInteger(), style);
        }

        if (raw == 0x14) return ReadArray(reader, ref blob, style, depth);
        if (raw == 0x1d) return Read(reader, ref blob, style, depth + 1) + "[]"; // SZARRAY
        if (raw == 0x10 && (!style.Lenient || blob.RemainingBytes > 0)) return Read(reader, ref blob, style, depth + 1) + "&"; // BYREF
        if (raw == 0x0f) return Read(reader, ref blob, style, depth + 1) + "*";
        if (raw == 0x13) return $"!{(blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0)}";
        if (raw == 0x1e) return $"!!{(blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0)}";
        if (raw is 0x1f or 0x20) // custom modifiers
        {
            if (blob.RemainingBytes > 0) _ = blob.ReadCompressedInteger();
            return Read(reader, ref blob, style, depth + 1);
        }

        if (raw is 0x45 or 0x41) return Read(reader, ref blob, style, depth + 1); // pinned, sentinel

        var element = (SignatureTypeCode)raw;
        return element switch
        {
            SignatureTypeCode.Void => "void",
            SignatureTypeCode.Boolean => "bool",
            SignatureTypeCode.Char => "char",
            SignatureTypeCode.SByte => "sbyte",
            SignatureTypeCode.Byte => "byte",
            SignatureTypeCode.Int16 => "short",
            SignatureTypeCode.UInt16 => "ushort",
            SignatureTypeCode.Int32 => "int",
            SignatureTypeCode.UInt32 => "uint",
            SignatureTypeCode.Int64 => "long",
            SignatureTypeCode.UInt64 => "ulong",
            SignatureTypeCode.Single => "float",
            SignatureTypeCode.Double => "double",
            SignatureTypeCode.String => "string",
            SignatureTypeCode.Object => "object",
            _ => style.OtherElement(element)
        };
    }

    private static string ReadArray(MetadataReader reader, ref BlobReader blob, Style style, int depth)
    {
        var elementType = Read(reader, ref blob, style, depth + 1);
        if (blob.RemainingBytes <= 0) return elementType + "[]";
        var rank = blob.ReadCompressedInteger();
        var sizes = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
        for (var i = 0; i < sizes && blob.RemainingBytes > 0; i++) _ = blob.ReadCompressedInteger();
        var lowerBounds = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
        for (var i = 0; i < lowerBounds && blob.RemainingBytes > 0; i++) _ = blob.ReadCompressedSignedInteger();
        return rank <= 1 ? elementType + "[]" : elementType + "[" + new string(',', rank - 1) + "]";
    }

    /// <summary>A TypeDefOrRef coded index's type name; <c>object</c> for a TypeSpec tag or a row the metadata does not hold.</summary>
    public static string ResolveTypeDefOrRef(MetadataReader reader, int codedIndex, Style style)
    {
        var tag = codedIndex & 0x3;
        var row = codedIndex >> 2;
        try
        {
            return tag switch
            {
                0 => style.TypeName(reader, MetadataTokens.TypeDefinitionHandle(row)),
                1 => style.TypeName(reader, MetadataTokens.TypeReferenceHandle(row)),
                _ => "object"
            };
        }
        catch
        {
            // A row the metadata does not hold, or a name it cannot read.
            return "object";
        }
    }

    /// <summary>The declared types of a method body's locals, whose signature lists them as a MethodSpec's lists its arguments.</summary>
    public static List<string> LocalTypes(MetadataReader reader, StandaloneSignatureHandle signature, Style style) =>
        signature.IsNil ? [] : MethodSpecificationArguments(reader, reader.GetStandaloneSignature(signature).Signature, style);

    /// <summary>The generic arguments a MethodSpec instantiates its method with; empty when the blob does not read.</summary>
    public static List<string> MethodSpecificationArguments(MetadataReader reader, BlobHandle signatureHandle, Style style)
    {
        try
        {
            var blob = reader.GetBlobReader(signatureHandle);
            if (blob.RemainingBytes == 0) return [];
            _ = blob.ReadByte();
            var count = blob.RemainingBytes > 0 ? blob.ReadCompressedInteger() : 0;
            var arguments = new List<string>();
            for (var i = 0; i < count && blob.RemainingBytes > 0; i++) arguments.Add(Read(reader, ref blob, style));
            return arguments;
        }
        catch
        {
            return [];
        }
    }
}
