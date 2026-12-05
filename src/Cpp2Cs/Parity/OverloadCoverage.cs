using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class OverloadCoverage
{
    public static Finding[] Compare(PEReader pe, int token, MethodContract original)
    {
        if (!original.CompleteExtent || original.OpaqueHandler) return [];
        var metadata = pe.GetMetadataReader();
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var method = metadata.GetMethodDefinition(handle);
        if (method.RelativeVirtualAddress == 0) return [];
        var siblings = metadata.GetTypeDefinition(method.GetDeclaringType()).GetMethods().Where(h => h != handle).Select(h => (Handle: h, Method: metadata.GetMethodDefinition(h))).Where(p => p.Method.RelativeVirtualAddress != 0 && metadata.StringComparer.Equals(p.Method.Name, metadata.GetString(method.Name))).ToArray();
        if (siblings.Length == 0) return [];
        var expected = original.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null).Select(c => ParentingCall.Normalize(c.Candidates[0].Split(" slot ")[0])).ToHashSet();
        var reads = original.Fields.Where(f => f.Access == Iced.Intel.OpAccess.Read && f.Receiver == "this").Select(f => f.Field).ToHashSet();
        if (expected.Count == 0 && reads.Count == 0) return [];
        var closure = CilClosure.Read(pe, handle, expected).ToArray();
        if (closure.Any(b => !b.Contract.CompleteExtent)) return [];
        expected.ExceptWith(closure.SelectMany(b => b.Contract.Calls).SelectMany(c => c.Candidates).Select(ParentingCall.Normalize));
        reads.ExceptWith(closure.SelectMany(b => b.Contract.Fields).Where(f => f.Access == Iced.Intel.OpAccess.Read && f.Receiver == "this").Select(f => f.Field));
        reads.ExceptWith(original.Fields.Where(f => CilClosure.ExplainsRead(closure, f)).Select(f => f.Field));
        if (expected.Count == 0 && reads.Count == 0) return [];
        var peers = siblings.Select(s => CilContract.Read(pe, s.Handle)).ToArray();
        var hidden = expected.Intersect(peers.SelectMany(b => b.Calls).SelectMany(c => c.Candidates).Select(ParentingCall.Normalize)).Concat(reads.Intersect(peers.SelectMany(b => b.Fields).Where(f => f.Receiver == "this" && f.Access == Iced.Intel.OpAccess.Read).Select(f => f.Field)));
        return [.. hidden.Select(f => new Finding("OVERLOAD_PARITY", "HIGH", null, $"{original.Signature}: {f}", "present only in another overload", Reports.Fingerprint(new[] { original.Key, "OVERLOAD_PARITY", f }), false))];
    }
}
