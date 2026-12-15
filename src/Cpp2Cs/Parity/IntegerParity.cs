using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class IntegerParity
{
    public static bool Matches(PEReader expected, int expectedToken, PEReader actual, int actualToken, IReadOnlyDictionary<int, int>? pairedMethods = null, bool allowTypedLocals = false)
    {
        MethodBodyBlock? Body(PEReader pe, int token)
        {
            int rva = pe.GetMetadataReader().GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(token & 0xffffff)).RelativeVirtualAddress;
            return rva == 0 ? null : pe.GetMethodBody(rva);
        }
        var left = Body(expected, expectedToken);
        var right = Body(actual, actualToken);
        if (left == null || right == null || left.LocalVariablesInitialized != right.LocalVariablesInitialized && (!left.LocalSignature.IsNil || !right.LocalSignature.IsNil) || left.ExceptionRegions.Length != 0 || right.ExceptionRegions.Length != 0) return false;
        var before = CilBody.Read(left, expected.GetMetadataReader());
        var after = CilBody.Read(right, actual.GetMetadataReader());
        if (!before.Locals.SequenceEqual(after.Locals) || !allowTypedLocals && before.Locals.Any(t => t is not ("System.Int32" or "System.Boolean" or "System.Single" or "System.Double"))) return false;
        var a = before.Instructions;
        var b = after.Instructions;
        var x = new CallNames(expected.GetMetadataReader());
        var y = new CallNames(actual.GetMetadataReader());
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            var p = a[i]; var q = b[i];
            if (p.Op != q.Op || p.Text != q.Text || p.Text == null && p.Bits != q.Bits || !p.Targets.SequenceEqual(q.Targets)) return false;
            if (p.Member.IsNil) continue;
            if (p.Op == System.Reflection.Emit.OpCodes.Call && p.Member.Kind == HandleKind.MethodDefinition && q.Member.Kind == HandleKind.MethodDefinition && pairedMethods?.TryGetValue(MetadataTokens.GetToken(p.Member), out int paired) == true && MetadataTokens.GetToken(q.Member) == paired) continue;
            string? Member(CallNames names, EntityHandle handle) => p.Op.OperandType switch
            {
                System.Reflection.Emit.OperandType.InlineMethod => names.Method(handle),
                System.Reflection.Emit.OperandType.InlineField => names.Field(handle),
                _ => null
            };
            if (Member(x, p.Member) is not string member || member != Member(y, q.Member)) return false;
        }
        return true;
    }
}
