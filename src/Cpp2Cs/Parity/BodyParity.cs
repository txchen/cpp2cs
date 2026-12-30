using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class BodyParity
{
    public const string DeclarationObligation = "Complete the declaration, layout and generated-member checks.";

    internal static Review? RequireEvidence(Review? review, string key, string? draft, string[] pending, string[] family)
    {
        if (pending.Length == 0 && family.Length == 0) return review;
        review ??= new(key, "unknown", 0, draft, [], [], []);
        return review with { Unresolved = [.. review.Unresolved, .. pending, .. family] };
    }

    public static Review? Compare(string key, IMethodSymbol original, IMethodSymbol? actual, PEReader pe, string result, double? scalar, bool empty, bool provenBody, string? draft, Finding[] metadata, bool exactDeclarations, string? pairingIssue)
    {
        List<string> open = [];
        List<Finding> findings = [.. metadata];
        if (actual == null) open.Add(pairingIssue ?? "Pair the emitted method by signature.");
        else
        {
            var reader = pe.GetMetadataReader();
            var handle = MetadataTokens.MethodDefinitionHandle(actual.MetadataToken & 0xffffff);
            var method = reader.GetMethodDefinition(handle);
            bool declaration = original.IsAbstract && actual.IsAbstract && method.RelativeVirtualAddress == 0;
            if (!declaration && method.RelativeVirtualAddress == 0) open.Add("Check the implementation flags and external import.");
            else if (!declaration)
            {
                var body = pe.GetMethodBody(method.RelativeVirtualAddress);
                if (body.ExceptionRegions.Length != 0) open.Add("Check the exception regions.");
                else if (scalar.HasValue)
                {
                    var found = ScalarParity.Read(body.GetILReader(), result);
                    if (!found.HasValue) open.Add("Prove a scalar return without other effects.");
                    else if (BitConverter.DoubleToInt64Bits(found.Value) != BitConverter.DoubleToInt64Bits(scalar.Value))
                    {
                        string code = ScalarParity.Code(result), before = Managed.Number(scalar.Value), after = Managed.Number(found.Value);
                        findings.Add(new(code, "HIGH", null, before, after, Reports.Fingerprint(new[] { key, code, result, before, after }), false));
                    }
                }
                else if (empty)
                {
                    if (body.GetILBytes() is not [(byte)ILOpCode.Ret]) open.Add("Prove an empty void return.");
                }
                else if (!provenBody) open.Add("Prove the return paths, calls, field accesses and side effects. Compilation does not discharge these obligations.");
            }
        }
        if (!exactDeclarations && (original.ContainingType.GetAttributes().Length != 0 || original.GetAttributes().Length != 0 || original.MethodKind != MethodKind.Ordinary || !original.IsStatic || original.IsGenericMethod || !original.ContainingType.IsStatic || original.ContainingType.GetMembers().Any(m => m is not IMethodSymbol)))
            open.Add(DeclarationObligation);
        if (findings.Count == 0 && open.Count == 0) return null;
        return new(key, findings.Count != 0 ? "parity" : draft != null ? "draft" : "unknown", 0, draft, [], findings.ToArray(), open.ToArray());
    }
}
