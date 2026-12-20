using Iced.Intel;

namespace Cpp2Cs;

static class DiscardedQueryParity
{
    public static bool IsQueryCallee(string callee)
    {
        int sep = callee.IndexOf("::", StringComparison.Ordinal);
        if (sep < 0) return false;
        int openParen = callee.IndexOf('(', sep + 2);
        if (openParen <= sep + 2) return false;
        int arrow = callee.IndexOf("->", openParen + 1, StringComparison.Ordinal);
        if (arrow < 0) return false;
        ReadOnlySpan<char> returnType = callee.AsSpan(arrow + 2);
        if (returnType.SequenceEqual("System.Void")) return false;
        if (callee.AsSpan(openParen + 1, arrow - openParen - 1).Contains('&')) return false;

        ReadOnlySpan<char> name = callee.AsSpan(sep + 2, openParen - sep - 2);
        if (name.SequenceEqual(".ctor") || name.SequenceEqual(".cctor") || name.StartsWith("get_", StringComparison.Ordinal))
            return false;

        int genericIdx = name.IndexOfAny('<', '`');
        if (genericIdx >= 0) name = name[..genericIdx];

        return HasQueryPrefix(name, "Is")
            || HasQueryPrefix(name, "Has")
            || HasQueryPrefix(name, "Can")
            || HasQueryPrefix(name, "Get")
            || (HasQueryPrefix(name, "Try") && returnType.SequenceEqual("System.Boolean"));
    }

    static bool ControlsBranch(MethodContract original, CallSite call)
    {
        if (call.Result is not { Register: Register.RAX, Indirect: false } result) return false;
        var reg = result.Type switch
        {
            "System.Boolean" or "System.SByte" or "System.Byte" => Register.AL,
            "System.Int16" or "System.UInt16" => Register.AX,
            "System.Int32" or "System.UInt32" => Register.EAX,
            "System.Int64" or "System.UInt64" => Register.RAX,
            _ => Register.None
        };
        if (reg == Register.None) return false;
        foreach (var block in original.Blocks)
        {
            if (block.Instructions is not [.., var invoke, var test, var jump] || invoke.IP != call.Site ||
                invoke.FlowControl is not (FlowControl.Call or FlowControl.IndirectCall) ||
                jump.FlowControl != FlowControl.ConditionalBranch || jump.RflagsRead == 0 || jump.NearBranchTarget == jump.NextIP ||
                test.Op0Kind != OpKind.Register || test.Op0Register != reg) continue;
            return test.Mnemonic == Mnemonic.Test && test.Op1Register == reg ||
                test.Mnemonic == Mnemonic.Cmp && test.Op1Kind is OpKind.Immediate8 or OpKind.Immediate8to16 or OpKind.Immediate8to32 or OpKind.Immediate8to64 or OpKind.Immediate16 or OpKind.Immediate32 or OpKind.Immediate32to64;
        }
        return false;
    }

    static bool HasQueryPrefix(ReadOnlySpan<char> name, string prefix)
    {
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        return name.Length == prefix.Length || char.IsAsciiLetterUpper(name[prefix.Length]) || name[prefix.Length] == '_';
    }

    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase, Func<string, string, bool>? sameVirtualSlot = null, CilBody? decoded = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent || candidate.OpaqueHandler)
            return [];
        List<Finding> findings = [];
        HashSet<string> branched = [];
        if (decoded != null && decoded.Instructions.Any(i => i.Op.Name == "pop"))
        {
            var pops = decoded.Instructions.Zip(decoded.Instructions.Skip(1))
                .Where(p => p.First.Op.Name is "call" or "callvirt" && p.Second.Op.Name == "pop")
                .Select(p => (ulong)p.First.Offset).ToHashSet();
            foreach (var call in original.Calls)
            {
                if (call.Candidates is not [var raw] || !ControlsBranch(original, call)) continue;
                string callee = raw.Split(" slot ", 2)[0];
                if (NativeCallCount(callee) != 1 || CandidateCallCount(callee) != 1 ||
                    !candidate.Calls.Any(c => pops.Contains(c.Site) && c.Candidates is [var target] && MatchesCallee(callee, target))) continue;
                branched.Add(callee);
                findings.Add(new("RETURN_VALUE_IGNORED", "HIGH", $"0x{call.Site - imageBase:X8}",
                    $"{callee}: branch on status", "discarded (pop)",
                    Reports.Fingerprint(new[] { original.Key, "RETURN_VALUE_IGNORED", callee }), false));
            }
        }
        if (original.ConsumedQueryCalls.Length == 0 || candidate.DiscardedQueryCalls.Length == 0)
            return [.. findings];

        bool MatchesCallee(string nativeCallee, string candidateCallee) =>
            nativeCallee == candidateCallee || sameVirtualSlot?.Invoke(nativeCallee, candidateCallee) == true;

        int NativeCallCount(string callee) =>
            original.Calls.Count(c => c.Candidates is [var raw] && raw.Split(" slot ", 2)[0] == callee);

        int CandidateCallCount(string nativeCallee) =>
            candidate.Calls.Count(c => c.Candidates is [var raw] && MatchesCallee(nativeCallee, raw.Split(" slot ", 2)[0]));

        foreach (var nativeCall in original.ConsumedQueryCalls)
        {
            if (branched.Contains(nativeCall.Callee)) continue;
            if (original.ConsumedQueryCalls.Count(q => q.Callee == nativeCall.Callee) != 1)
                continue;
            if (NativeCallCount(nativeCall.Callee) != 1)
                continue;

            var matchingDiscarded = candidate.DiscardedQueryCalls
                .Where(c => MatchesCallee(nativeCall.Callee, c.Callee))
                .ToArray();
            if (matchingDiscarded.Length != 1)
                continue;
            if (CandidateCallCount(nativeCall.Callee) != 1)
                continue;

            string? site = nativeCall.Site >= imageBase ? $"0x{nativeCall.Site - imageBase:X8}" : null;
            findings.Add(new(
                "DISCARDED_QUERY_RETURN",
                "HIGH",
                site,
                $"{nativeCall.Callee}: return value consumed",
                $"{matchingDiscarded[0].Callee}: return value discarded (pop)",
                Reports.Fingerprint(new[] { original.Key, "DISCARDED_QUERY_RETURN", nativeCall.Callee }),
                false));
        }

        return [.. findings];
    }
}
