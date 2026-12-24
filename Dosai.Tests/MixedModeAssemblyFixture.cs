using System.Buffers.Binary;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Dosai.Tests;

internal static class MixedModeAssemblyFixture
{
    internal abstract record FixtureMethod
    {
        public required string Name { get; init; }
    }

    private sealed record NativeFixtureMethod : FixtureMethod
    {
        public required string? ReadsAsIlCallTo { get; init; }
    }

    private sealed record IlFixtureMethod : FixtureMethod
    {
        public required string? Calls { get; init; }
    }

    private sealed record InvalidIlFixtureMethod : FixtureMethod;

    private sealed record MissingMemberCallFixtureMethod : FixtureMethod;

    private static readonly byte[] IndirectJump = [0xFF, 0x25, 0x00, 0x00, 0x00, 0x00];

    private const byte TinyHeaderForSixBytes = (6 << 2) | 0x02;

    private const int MissingMemberReference = 0x0A00FFFF;

    private const int MissingUserString = 0x70FFFFF0;

    public static FixtureMethod NativeMethod(string name) => new NativeFixtureMethod { Name = name, ReadsAsIlCallTo = null };

    public static FixtureMethod NativeMethodReadableAsIl(string name, string calls) => new NativeFixtureMethod { Name = name, ReadsAsIlCallTo = calls };

    public static FixtureMethod IlMethod(string name, string? calls = null) => new IlFixtureMethod { Name = name, Calls = calls };

    public static FixtureMethod IlMethodWithInvalidBody(string name) => new InvalidIlFixtureMethod { Name = name };

    public static FixtureMethod IlMethodCallingAMissingMember(string name) => new MissingMemberCallFixtureMethod { Name = name };

    public static void BreakMethodBodyHeader(string assemblyPath, string typeName, string methodName) =>
        PatchMethod(assemblyPath, typeName, methodName, (peReader, method, image) =>
        {
            var brokenHeader = IndirectJump[..2];
            if (peReader.GetMethodBody(method.Definition.RelativeVirtualAddress).Size < brokenHeader.Length)
            {
                throw new InvalidOperationException($"{typeName}.{methodName} is too short to overwrite its header.");
            }

            brokenHeader.CopyTo(image.AsSpan(method.BodyOffset));
        });

    public static void PointFirstInstructionAtMissingMetadata(string assemblyPath, string typeName, string methodName, ILOpCode opCode) =>
        PatchMethod(assemblyPath, typeName, methodName, (_, method, image) =>
        {
            var instruction = image.AsSpan(method.BodyOffset + 1, 5);
            if ((image[method.BodyOffset] & 0x03) != 0x02 || instruction[0] != (byte)ILOpCode.Ldc_i4)
            {
                throw new InvalidOperationException($"{typeName}.{methodName} does not start with a tiny header and ldc.i4.");
            }

            instruction[0] = (byte)opCode;
            BinaryPrimitives.WriteInt32LittleEndian(instruction[1..], opCode == ILOpCode.Ldstr ? MissingUserString : MissingMemberReference);
        });

    public static void BreakMethodName(string assemblyPath, string typeName, string methodName) =>
        PatchMethod(assemblyPath, typeName, methodName, (peReader, method, image) =>
        {
            var reader = peReader.GetMetadataReader();
            var stringIndexSize = reader.GetHeapSize(HeapIndex.String) < 0x10000 ? 2 : 4;
            var nameColumn = sizeof(int) + sizeof(short) + sizeof(short);
            var nameOffset = peReader.PEHeaders.MetadataStartOffset
                + reader.GetTableMetadataOffset(TableIndex.MethodDef)
                + (MetadataTokens.GetRowNumber(method.Handle) - 1) * reader.GetTableRowSize(TableIndex.MethodDef)
                + nameColumn;
            image.AsSpan(nameOffset, stringIndexSize).Fill(0xFF);
        });

    private readonly record struct PatchedMethod(MethodDefinitionHandle Handle, MethodDefinition Definition, int BodyOffset);

    private static void PatchMethod(string assemblyPath, string typeName, string methodName, Action<PEReader, PatchedMethod, byte[]> patch)
    {
        var image = File.ReadAllBytes(assemblyPath);
        using (var peReader = new PEReader(new MemoryStream(image)))
        {
            var reader = peReader.GetMetadataReader();
            var handle = reader.MethodDefinitions.Single(candidate =>
            {
                var definition = reader.GetMethodDefinition(candidate);
                return reader.GetString(definition.Name) == methodName
                    && reader.GetString(reader.GetTypeDefinition(definition.GetDeclaringType()).Name) == typeName;
            });
            var method = reader.GetMethodDefinition(handle);
            var section = peReader.PEHeaders.SectionHeaders.Single(candidate =>
                method.RelativeVirtualAddress >= candidate.VirtualAddress
                && method.RelativeVirtualAddress < candidate.VirtualAddress + candidate.VirtualSize
            );
            var bodyOffset = method.RelativeVirtualAddress - section.VirtualAddress + section.PointerToRawData;
            patch(peReader, new PatchedMethod(handle, method, bodyOffset), image);
        }

        File.WriteAllBytes(assemblyPath, image);
    }

    public static void WriteMixedModeAssembly(string path, params FixtureMethod[] methods)
    {
        var metadata = new MetadataBuilder();
        var assemblyName = metadata.GetOrAddString(Path.GetFileNameWithoutExtension(path));
        metadata.AddModule(0, assemblyName, metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(assemblyName, new Version(1, 0, 0, 0), default, default, default, AssemblyHashAlgorithm.Sha1);
        var signatureBuilder = new BlobBuilder();
        new BlobEncoder(signatureBuilder).MethodSignature().Parameters(0, returnType => returnType.Void(), _ => { });
        var signature = metadata.GetOrAddBlob(signatureBuilder);

        var bodies = new BlobBuilder();
        var bodyOffsets = new int[methods.Length];
        for (var index = 0; index < methods.Length; index++)
        {
            if (RawBody(methods[index], methods) is { } rawBody)
            {
                bodyOffsets[index] = bodies.Count;
                bodies.WriteBytes(rawBody);
                bodies.Align(4);
            }
        }

        var bodyEncoder = new MethodBodyStreamEncoder(bodies);
        for (var index = 0; index < methods.Length; index++)
        {
            if (methods[index] is IlFixtureMethod ilMethod)
            {
                bodyOffsets[index] = bodyEncoder.AddMethodBody(IlBody(ilMethod, methods));
            }
        }

        for (var index = 0; index < methods.Length; index++)
        {
            metadata.AddMethodDefinition(
                MethodAttributes.Public | MethodAttributes.Static
                , methods[index] is NativeFixtureMethod
                    ? MethodImplAttributes.Native | MethodImplAttributes.Unmanaged | MethodImplAttributes.PreserveSig
                    : MethodImplAttributes.IL
                , metadata.GetOrAddString(methods[index].Name)
                , signature
                , bodyOffsets[index]
                , parameterList: default
            );
        }

        metadata.AddTypeDefinition(
            default
            , default
            , metadata.GetOrAddString("<Module>")
            , default
            , MetadataTokens.FieldDefinitionHandle(1)
            , MetadataTokens.MethodDefinitionHandle(1)
        );
        var image = new BlobBuilder();
        new ManagedPEBuilder(
            new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll)
            , new MetadataRootBuilder(metadata)
            , bodies
            , flags: 0
        ).Serialize(image);
        File.WriteAllBytes(path, image.ToArray());
    }

    private static byte[]? RawBody(FixtureMethod method, FixtureMethod[] methods) => method switch
    {
        NativeFixtureMethod { ReadsAsIlCallTo: { } calleeName } => TinyIlCallThenReturn(Token(calleeName, methods)),
        MissingMemberCallFixtureMethod => TinyIlCallThenReturn(MissingMemberReference),
        NativeFixtureMethod or InvalidIlFixtureMethod => IndirectJump,
        _ => null,
    };

    private static byte[] TinyIlCallThenReturn(int token)
    {
        var bytes = new byte[] { TinyHeaderForSixBytes, (byte)ILOpCode.Call, 0, 0, 0, 0, (byte)ILOpCode.Ret };
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2, 4), token);
        return bytes;
    }

    private static InstructionEncoder IlBody(IlFixtureMethod method, FixtureMethod[] methods)
    {
        var il = new InstructionEncoder(new BlobBuilder());
        if (method.Calls is { } calleeName)
        {
            il.Call(MetadataTokens.MethodDefinitionHandle(Row(calleeName, methods)));
        }

        il.OpCode(ILOpCode.Ret);
        return il;
    }

    private static int Token(string name, FixtureMethod[] methods) => MetadataTokens.GetToken(MetadataTokens.MethodDefinitionHandle(Row(name, methods)));

    private static int Row(string name, FixtureMethod[] methods) => Array.FindIndex(methods, candidate => candidate.Name == name) + 1;
}
