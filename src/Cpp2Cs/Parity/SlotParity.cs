using Microsoft.CodeAnalysis;

namespace Cpp2Cs;

static class SlotParity
{
    public static Finding[] Compare(string key, IMethodSymbol original, IMethodSymbol? candidate)
    {
        static string Slot(IMethodSymbol method) => method.OverriddenMethod is { } parent ? (method.IsSealed ? "sealed override " : "override ") + parent.ToDisplayString() : method.IsVirtual || method.IsAbstract ? "new slot" : "nonvirtual";
        if (candidate == null) return [];
        string expected = Slot(original), actual = Slot(candidate);
        if (expected == actual) return [];
        const string code = "META_METHOD_OVERRIDE_MISMATCH";
        string severity = original.OverriddenMethod != null && candidate.OverriddenMethod == null && (candidate.IsVirtual || candidate.IsAbstract) ? "HIGH" : "MEDIUM";
        return [new(code, severity, null, expected, actual, Reports.Fingerprint(new[] { key, code, expected, actual }), false)];
    }
}
