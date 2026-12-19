using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class ComparisonParity
{
    public static Finding[] Compare(string key, PEReader expected, int expectedToken, PEReader actual, int actualToken, bool overload)
    {
        static (string Name, System.Reflection.Metadata.MethodSignature<string> Signature, CilBody? Body) Read(PEReader pe, int token)
        {
            var metadata = pe.GetMetadataReader();
            var names = new CallNames(metadata);
            var handle = MetadataTokens.MethodDefinitionHandle(token & 0xffffff);
            var method = metadata.GetMethodDefinition(handle);
            return (names.Method(handle)!, method.DecodeSignature(names, default), method.RelativeVirtualAddress == 0 ? null : CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), metadata));
        }
        var left = Read(expected, expectedToken);
        var right = Read(actual, actualToken);
        if (left.Name != right.Name || left.Signature.Header != right.Signature.Header || left.Signature.ReturnType != "System.Boolean" || left.Signature.ParameterTypes.Any(t => t != "System.Int32") || left.Body is not { Regions.Length: 0 } original || right.Body is not { Regions.Length: 0 } candidate) return [];
        bool instance = left.Signature.Header.IsInstance;
        if ((IntegerPredicate.Boundary(original, candidate, left.Signature.ParameterTypes.Length, instance) ?? IntegerPredicate.Signedness(original, candidate, left.Signature.ParameterTypes.Length, instance)) is not { } args) return [];
        string subject = $"{left.Name} ({string.Join(',', args)})";
        string before = $"{subject}: {IntegerPredicate.Evaluate(original.Instructions, args, instance)!.Value.Result}", after = $"{subject}: {IntegerPredicate.Evaluate(candidate.Instructions, args, instance)!.Value.Result}";
        Finding Report(string code) => new(code, "HIGH", null, before, after, Reports.Fingerprint(new[] { key, code, before, after }), false);
        return overload && OverloadCoverage.ImplementedSiblings(actual, actualToken).Any()
            ? [Report("NUMERIC_CMP_OP_MISMATCH"), Report("OVERLOAD_PARITY")]
            : [Report("NUMERIC_CMP_OP_MISMATCH")];
    }
}
