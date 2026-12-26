using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Depscan.Assemblies;

internal static class IlMethodBody
{
    public static MethodBodyBlock? Read(
        PEReader peReader
        , MethodDefinition methodDefinition
    )
    {
        if (methodDefinition.RelativeVirtualAddress == 0)
        {
            return null;
        }

        if ((methodDefinition.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL)
        {
            return null;
        }

        return peReader.GetMethodBody(methodDefinition.RelativeVirtualAddress);
    }
}
