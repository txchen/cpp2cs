namespace Cpp2Cs;

static class ScalarMath
{
    const string Math = "mscorlib.dll!System.Math::";
    const string Mathf = "UnityEngine.CoreModule.dll!UnityEngine.Mathf::";

    public static bool Matches(IGrouping<string, CallSite> group, MethodContract native, MethodContract cil)
    {
        string name = CalleeEquivalence.NormalizeBcl(group.Key);
        bool engine = name.StartsWith(Mathf, StringComparison.Ordinal);
        if (!engine && !name.StartsWith(Math, StringComparison.Ordinal)) return false;
        string operation = name[(engine ? Mathf.Length : Math.Length)..];
        string peer = (engine ? Math : Mathf) + operation;
        bool Counterpart(CallSite c) => c.Candidates is [var target] && CalleeEquivalence.NormalizeBcl(target) == peer;
        if (native.Calls.Any(Counterpart)) return false;
        var replacements = cil.Calls.Where(Counterpart).ToList();
        if (replacements.Count < group.Count()) return false;
        foreach (var call in group)
        {
            int index = replacements.FindIndex(c => Compatible(operation, native, call.Arguments, cil, c.Arguments));
            if (index < 0) return false;
            replacements.RemoveAt(index);
        }
        return true;
    }

    static bool Compatible(string operation, MethodContract native, BoundArgument[] original, MethodContract cil, BoundArgument[] replacement)
    {
        if (original.Length != replacement.Length || original.Any(a => a.IsImplicit) || replacement.Any(a => a.IsImplicit)) return false;
        bool unordered = false;
        switch (operation)
        {
            case "Abs(System.Int32)->System.Int32" or "Abs(System.Single)->System.Single":
                if (original.Length != 1) return false;
                break;
            case "Min(System.Single,System.Single)->System.Single" or "Max(System.Single,System.Single)->System.Single":
                // The Single overloads can disagree on NaN and signed zero.
                if (!FinitePair(original)) return false;
                unordered = true;
                break;
            case "Min(System.Int32,System.Int32)->System.Int32" or "Max(System.Int32,System.Int32)->System.Int32":
                if (original.Length != 2) return false;
                unordered = true;
                break;
            case "Clamp(System.Int32,System.Int32,System.Int32)->System.Int32":
                // Math.Clamp throws for reversed bounds. Mathf.Clamp does not.
                if (original is not [_, { Value: { Kind: "integer", Bits: var low } }, { Value: { Kind: "integer", Bits: var high } }] ||
                    (int)low > (int)high) return false;
                break;
            default:
                return false;
        }
        var left = original.Select(a => Input(native, a)).ToArray();
        var right = replacement.Select(a => Input(cil, a)).ToArray();
        if (left.Contains(null) || right.Contains(null)) return false;
        return left.SequenceEqual(right) || unordered && left[0] == right[1] && left[1] == right[0];
    }

    static string? Input(MethodContract body, BoundArgument arg)
    {
        switch (arg.Value)
        {
            case { Kind: "integer" or "scalar", Bits: var bits }:
                return $"{arg.Value.Kind}:{(uint)bits}";
            case { Kind: "parameter", Text: var name } when IsParameter(name):
                return "parameter:" + name;
            case { Kind: "scalar field", Bits: var site, Origin: var origin }:
                if (body.Fields.Where(f => f.Site == site && !f.IsWrite).ToArray() is not
                    [{ DeclaringType: { Length: > 0 } owner, Field: { Length: > 0 } field, Receiver: var receiver }]) return null;
                if (receiver != "this" && !IsParameter(receiver) || origin != receiver + "." + field) return null;
                return $"field:{receiver}:{owner}::{field}";
            default:
                return null;
        }
    }

    static bool IsParameter(string name) => name.StartsWith("arg", StringComparison.Ordinal) &&
        name.Length > 3 && name.AsSpan(3).IndexOfAnyExceptInRange('0', '9') < 0;

    static bool FinitePair(BoundArgument[] args)
    {
        if (args is not [{ Value: { Kind: "scalar", Bits: var x } }, { Value: { Kind: "scalar", Bits: var y } }]) return false;
        float a = BitConverter.UInt32BitsToSingle((uint)x), b = BitConverter.UInt32BitsToSingle((uint)y);
        return float.IsFinite(a) && float.IsFinite(b) && (a != 0 || b != 0 || (uint)x == (uint)y);
    }
}
