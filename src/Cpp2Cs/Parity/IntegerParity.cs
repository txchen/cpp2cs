using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class IntegerParity
{
    public static bool Matches(PEReader expected, int expectedToken, PEReader actual, int actualToken)
    {
        MethodBodyBlock? Body(PEReader pe, int token)
        {
            int rva = pe.GetMetadataReader().GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xffffff)).RelativeVirtualAddress;
            return rva == 0 ? null : pe.GetMethodBody(rva);
        }
        var left = Body(expected, expectedToken);
        var right = Body(actual, actualToken);
        return left != null && right != null && left.LocalSignature.IsNil && right.LocalSignature.IsNil && left.ExceptionRegions.Length == 0 && right.ExceptionRegions.Length == 0 && left.GetILContent().AsSpan().SequenceEqual(right.GetILContent().AsSpan());
    }
}
