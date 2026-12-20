using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class OverloadCoverage
{
    internal static IEnumerable<(MethodDefinitionHandle Handle, CilBody Body)> ImplementedSiblings(PEReader pe, int token)
    {
        var metadata = pe.GetMetadataReader();
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var method = metadata.GetMethodDefinition(handle);
        string name = metadata.GetString(method.Name);
        foreach (var peer in metadata.GetTypeDefinition(method.GetDeclaringType()).GetMethods())
        {
            if (peer == handle) continue;
            var definition = metadata.GetMethodDefinition(peer);
            if (definition.RelativeVirtualAddress == 0 || !metadata.StringComparer.Equals(definition.Name, name)) continue;
            var body = CilBody.Read(pe.GetMethodBody(definition.RelativeVirtualAddress), metadata);
            if (!body.IsNotImplementedStub(metadata)) yield return (peer, body);
        }
    }

    public static Finding[] Compare(PEReader pe, int token, MethodContract original)
    {
        if (!original.CompleteExtent || original.OpaqueHandler) return [];
        var metadata = pe.GetMetadataReader();
        var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
        var expected = original.Calls.Where(c => c.Candidates.Length == 1 && c.Result != null).Select(c => ParentingCall.Normalize(CallSite.Signature(c.Candidates[0]))).ToHashSet();
        var reads = original.Fields.Where(f => f.Access == Iced.Intel.OpAccess.Read && f.Receiver == "this").Select(f => f.Field).ToHashSet();
        if (expected.Count == 0 && reads.Count == 0) return [];
        var closure = CilClosure.Read(pe, handle, expected).ToArray();
        if (closure.Length == 0 || closure[0].Decoded.IsNotImplementedStub(metadata) || closure.Any(b => !b.Contract.CompleteExtent)) return [];
        expected.ExceptWith(closure.SelectMany(b => b.Contract.Calls).SelectMany(c => c.Candidates).Select(ParentingCall.Normalize));
        reads.ExceptWith(closure.SelectMany(b => b.Contract.Fields).Where(f => f.Access == Iced.Intel.OpAccess.Read && f.Receiver == "this").Select(f => f.Field));
        reads.ExceptWith(original.Fields.Where(f => CilClosure.ExplainsRead(closure, f)).Select(f => f.Field));
        if (expected.Count == 0 && reads.Count == 0) return [];
        var peers = ImplementedSiblings(pe, token)
            .Select(s => CilContract.Read(pe, s.Handle, decoded: s.Body)).ToArray();
        var hidden = expected.Intersect(peers.SelectMany(b => b.Calls).SelectMany(c => c.Candidates).Select(ParentingCall.Normalize)).Concat(reads.Intersect(peers.SelectMany(b => b.Fields).Where(f => f.Receiver == "this" && f.Access == Iced.Intel.OpAccess.Read).Select(f => f.Field)));
        return [.. hidden.Select(f => new Finding("OVERLOAD_PARITY", "HIGH", null, $"{original.Signature}: {f}", "present only in another overload", Reports.Fingerprint(new[] { original.Key, "OVERLOAD_PARITY", f }), false))];
    }
}
