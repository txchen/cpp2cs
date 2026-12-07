using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

static class NullFallthroughParity
{
    public const string Code = "NULL_ELSE_FALLTHROUGH";

    public static Finding[] Compare(MethodContract original, MethodContract candidate, CilBody decoded, ulong imageBase, PEReader? pe = null)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || candidate.OpaqueHandler || original.NullTraps.Length == 0 || candidate.NullBranches.Length == 0 || candidate.Flow.Length == 0)
            return [];
        var trapsByOrigin = original.NullTraps.ToDictionary(t => t.Origin, StringComparer.Ordinal);
        var blocks = candidate.Flow.ToDictionary(b => b.Start);
        var blockOfSite = candidate.Flow.SelectMany(b => b.Sites.Select(s => (s, b.Start))).ToDictionary(p => p.s, p => p.Start);
        var fieldsBySite = candidate.Fields.ToDictionary(f => f.Site);
        var callsBySite = candidate.Calls.ToDictionary(c => c.Site);
        var predicatesBySite = candidate.Predicates.ToDictionary(p => p.Site);
        var elementWritesBySite = candidate.ElementWrites.ToDictionary(w => w.Site);
        var instructionIndex = decoded.Instructions.Select((ins, idx) => (ins.Offset, idx)).ToDictionary(p => p.Offset, p => p.idx);

        HashSet<ulong> ReachableForward(ulong start, ulong stop, ulong avoid)
        {
            HashSet<ulong> seen = [];
            Stack<ulong> work = new();
            work.Push(start);
            while (work.TryPop(out ulong address))
            {
                if (address == stop || address == avoid || !blocks.TryGetValue(address, out var block) || !seen.Add(address)) continue;
                foreach (var edge in block.Edges)
                    if (edge.Target > block.Start)
                        work.Push(edge.Target);
            }
            return seen;
        }

        (ulong ElseTarget, ulong ThenTarget, ulong BranchSite)? ResolveConstBoolBranch(ulong start)
        {
            if (!instructionIndex.TryGetValue((int)start, out int idx)) return null;
            int? top = null;
            Dictionary<int, int> locals = [];
            for (int steps = 0; steps < 16 && idx < decoded.Instructions.Length; steps++)
            {
                var ins = decoded.Instructions[idx];
                string op = ins.Op.Name!;
                if (op == "nop") { idx++; continue; }
                if (op == "ldc.i4.0") { top = 0; idx++; continue; }
                if (op == "ldc.i4.1") { top = 1; idx++; continue; }
                if (op.StartsWith("stloc", StringComparison.Ordinal) && top is int val)
                {
                    int loc = char.IsAsciiDigit(op[^1]) ? op[^1] - '0' : (int)ins.Bits;
                    locals[loc] = val;
                    top = null;
                    idx++;
                    continue;
                }
                if (op.StartsWith("ldloc", StringComparison.Ordinal))
                {
                    int loc = char.IsAsciiDigit(op[^1]) ? op[^1] - '0' : (int)ins.Bits;
                    if (!locals.TryGetValue(loc, out int loaded)) return null;
                    top = loaded;
                    idx++;
                    continue;
                }
                if (op is "br" or "br.s" && ins.Targets is [int target] && instructionIndex.TryGetValue(target, out int nextIdx))
                {
                    idx = nextIdx;
                    continue;
                }
                if (op is "brfalse" or "brfalse.s" or "brtrue" or "brtrue.s" && top is int cond && ins.Targets is [int brTarget] && idx + 1 < decoded.Instructions.Length)
                {
                    bool taken = op.StartsWith("brfalse", StringComparison.Ordinal) ? cond == 0 : cond != 0;
                    ulong next = (ulong)decoded.Instructions[idx + 1].Offset;
                    return taken ? ((ulong)brTarget, next, (ulong)ins.Offset) : (next, (ulong)brTarget, (ulong)ins.Offset);
                }
                return null;
            }
            return null;
        }

        static bool IsDiagnosticOrPureCall(CallSite call) =>
            call.Candidates is [var target] && IsCallbackFreePureCall(target);

        bool DominatedByDereference(string origin, ulong targetSite, ulong targetBlock)
        {
            ulong entry = candidate.Flow[0].Start;
            bool isField = origin.Contains('.');
            List<(string? DeclaringType, string Field)>? originFieldKeys = null;
            if (isField)
            {
                originFieldKeys = [];
                var parts = origin.Split('.');
                for (int k = 1; k < parts.Length; k++)
                {
                    string recv = string.Join('.', parts[..k]);
                    string fld = parts[k];
                    bool matched = false;
                    foreach (var f in candidate.Fields)
                        if (f.Receiver == recv && f.Field == fld) { originFieldKeys.Add((f.DeclaringType, fld)); matched = true; }
                    if (!matched) originFieldKeys.Add((null, fld));
                }
            }
            HashSet<string>? properPrefixes = null;
            if (isField)
            {
                properPrefixes = new(StringComparer.Ordinal);
                var parts = origin.Split('.');
                for (int k = 1; k < parts.Length; k++)
                    properPrefixes.Add(string.Join('.', parts[..k]));
            }
            bool Dereferences(ulong site)
            {
                if (fieldsBySite.TryGetValue(site, out var f) && f.Receiver == origin) return true;
                if (elementWritesBySite.TryGetValue(site, out var ew) && ew.Receiver == origin) return true;
                if (callsBySite.TryGetValue(site, out var c) && c.Callvirt && c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == origin)) return true;
                return false;
            }
            bool Mutates(ulong site)
            {
                if (!isField) return false;
                if (fieldsBySite.TryGetValue(site, out var f) && f.Access == OpAccess.Write)
                    return originFieldKeys!.Any(k => k.Field == f.Field && (k.DeclaringType == null || f.DeclaringType == null || k.DeclaringType == f.DeclaringType));
                if (!callsBySite.TryGetValue(site, out var c)) return false;
                if (c.Candidates is [var callee] && !c.Arguments.Any(a => a.Value?.Origin is string o && properPrefixes!.Contains(o)))
                {
                    if (IsProvedNonMutatingExternalCall(c, callee)) return false;
                    if (pe != null && instructionIndex.TryGetValue((int)site, out int callIdx) &&
                        decoded.Instructions[callIdx].Member is { Kind: HandleKind.MethodDefinition } mh &&
                        IsNonOverridable(pe.GetMetadataReader(), (MethodDefinitionHandle)mh, c.Callvirt) &&
                        IsProvedPureLocalMethod(pe, (MethodDefinitionHandle)mh))
                        return false;
                }
                return true;
            }
            bool Step(ContractBlock block, bool state, ulong? stopAt = null)
            {
                foreach (ulong site in block.Sites)
                {
                    if (stopAt is ulong limit && site == limit) break;
                    if (Dereferences(site)) state = true;
                    if (Mutates(site)) state = false;
                }
                return state;
            }
            Dictionary<ulong, bool> entryState = new() { [entry] = false };
            Queue<ulong> queue = new([entry]);
            while (queue.TryDequeue(out ulong start))
            {
                if (!blocks.TryGetValue(start, out var block)) continue;
                bool outState = Step(block, entryState[start]);
                foreach (var edge in block.Edges)
                {
                    if (!entryState.TryGetValue(edge.Target, out bool prior))
                    {
                        entryState[edge.Target] = outState;
                        queue.Enqueue(edge.Target);
                    }
                    else if (prior && !outState)
                    {
                        entryState[edge.Target] = false;
                        queue.Enqueue(edge.Target);
                    }
                }
            }
            return entryState.TryGetValue(targetBlock, out bool beforeTarget) && Step(blocks[targetBlock], beforeTarget, targetSite);
        }

        List<Finding> findings = [];
        HashSet<string> reported = new(StringComparer.Ordinal);
        foreach (var check in candidate.NullBranches)
        {
            if (!trapsByOrigin.TryGetValue(check.Origin, out var trap) || reported.Contains(check.Origin)) continue;
            if (!blocks.ContainsKey(check.NullTarget) || !blocks.ContainsKey(check.NonNullTarget)) continue;
            ulong checkBlock = blockOfSite.GetValueOrDefault(check.Site, ulong.MaxValue);
            if (blocks.ContainsKey(checkBlock) && DominatedByDereference(check.Origin, check.Site, checkBlock)) continue;

            var resolved = ResolveConstBoolBranch(check.NullTarget);
            ulong elseTarget = resolved?.ElseTarget ?? check.NullTarget;
            if (!blocks.ContainsKey(elseTarget)) continue;

            var nonNullRegion = ReachableForward(check.NonNullTarget, elseTarget, checkBlock);
            bool dereferenced = false;
            ulong? thenEntry = null;
            if (resolved is { ThenTarget: var debugThen, BranchSite: var debugBranch } &&
                blockOfSite.TryGetValue(debugBranch, out ulong debugBranchBlock) &&
                nonNullRegion.Contains(debugBranchBlock) &&
                !ReachableForward(debugThen, ulong.MaxValue, checkBlock).Contains(elseTarget))
            {
                thenEntry = debugThen;
            }

            foreach (ulong blockStart in nonNullRegion)
            {
                var block = blocks[blockStart];
                foreach (ulong site in block.Sites)
                {
                    if (fieldsBySite.TryGetValue(site, out var f) && f.Receiver == check.Origin)
                        dereferenced = true;
                    if (callsBySite.TryGetValue(site, out var c) && c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == check.Origin))
                        dereferenced = true;
                }
                if (thenEntry != null || block.Sites.Length == 0 || !predicatesBySite.TryGetValue(block.Sites[^1], out var pred) || pred.Site == check.Site) continue;
                ulong? otherArm = pred.Taken == elseTarget ? pred.Fallthrough : pred.Fallthrough == elseTarget ? pred.Taken : null;
                if (otherArm is ulong arm && arm != elseTarget && !ReachableForward(arm, ulong.MaxValue, checkBlock).Contains(elseTarget))
                    thenEntry = arm;
            }
            if (!dereferenced || thenEntry is not ulong thenStart) continue;

            var thenReachable = ReachableForward(thenStart, ulong.MaxValue, checkBlock);
            HashSet<ulong> visited = [];
            Stack<ulong> work = new();
            work.Push(elseTarget);
            bool hasSideEffect = false;
            while (work.TryPop(out ulong address) && !hasSideEffect)
            {
                if (thenReachable.Contains(address) || address == checkBlock || !blocks.TryGetValue(address, out var block) || !visited.Add(address)) continue;
                bool faulted = false;
                foreach (ulong site in block.Sites)
                {
                    if (fieldsBySite.TryGetValue(site, out var f))
                    {
                        if (f.Receiver == check.Origin) { faulted = true; break; }
                        if (f.Access == OpAccess.Write) { hasSideEffect = true; break; }
                    }
                    else if (elementWritesBySite.TryGetValue(site, out var ew))
                    {
                        if (ew.Receiver == check.Origin) { faulted = true; break; }
                        hasSideEffect = true; break;
                    }
                    else if (callsBySite.TryGetValue(site, out var c))
                    {
                        if (c.Callvirt && c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == check.Origin)) { faulted = true; break; }
                        if (pe != null && check.Origin.StartsWith("this.", StringComparison.Ordinal) &&
                            c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == "this") &&
                            instructionIndex.TryGetValue((int)site, out int callIdx) &&
                            decoded.Instructions[callIdx].Member is { Kind: HandleKind.MethodDefinition } calleeHandle &&
                            IsNonOverridable(pe.GetMetadataReader(), (MethodDefinitionHandle)calleeHandle, c.Callvirt) &&
                            CalleeFaultsFirst(pe, (MethodDefinitionHandle)calleeHandle, check.Origin))
                        {
                            faulted = true; break;
                        }
                        if (!IsDiagnosticOrPureCall(c)) { hasSideEffect = true; break; }
                    }
                }
                if (faulted || hasSideEffect) continue;
                foreach (var edge in block.Edges)
                    if (edge.Target > block.Start)
                        work.Push(edge.Target);
            }
            if (!hasSideEffect) continue;

            reported.Add(check.Origin);
            string expected = $"null-trap on {check.Origin}";
            string actual = $"else-fallthrough on {check.Origin} == null at IL_{check.Site:X4}";
            findings.Add(new(Code, "HIGH", $"0x{trap.Site - imageBase:X8}", expected, actual,
                Reports.Fingerprint(new[] { original.Key, Code, check.Origin }), false));
        }
        return [.. findings];
    }

    static bool IsNonOverridable(MetadataReader reader, MethodDefinitionHandle handle, bool callvirt)
    {
        if (!callvirt) return true;
        var def = reader.GetMethodDefinition(handle);
        return !def.Attributes.HasFlag(MethodAttributes.Virtual) ||
               def.Attributes.HasFlag(MethodAttributes.Final) ||
               reader.GetTypeDefinition(def.GetDeclaringType()).Attributes.HasFlag(TypeAttributes.Sealed);
    }

    static bool IsUnmodeledWrite(string? opName) => opName is not null && (
        opName.StartsWith("stind.", StringComparison.Ordinal) ||
        opName.StartsWith("starg", StringComparison.Ordinal) ||
        opName is "stobj" or "initobj" or "cpobj" or "cpblk" or "initblk" or "calli" or "jmp");

    static bool IsCallbackFreePureCall(string callee)
    {
        string name = callee.Split(" slot ", 2)[0];
        return name.EndsWith("!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!System.String::IsNullOrEmpty(System.String)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!System.String::IsNullOrWhiteSpace(System.String)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!System.String::get_Length()->System.Int32", StringComparison.Ordinal) ||
               name.EndsWith("!System.String::Equals(System.String,System.String)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!System.String::op_Equality(System.String,System.String)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!System.String::op_Inequality(System.String,System.String)->System.Boolean", StringComparison.Ordinal) ||
               name.EndsWith("!System.String::Concat(System.String,System.String)->System.String", StringComparison.Ordinal) ||
               name.EndsWith("!System.Array::GetLength(System.Int32)->System.Int32", StringComparison.Ordinal);
    }

    static bool IsProvedPureLocalMethod(PEReader pe, MethodDefinitionHandle handle)
    {
        var reader = pe.GetMetadataReader();
        int rva = reader.GetMethodDefinition(handle).RelativeVirtualAddress;
        if (rva == 0) return false;
        var decoded = CilBody.Read(pe.GetMethodBody(rva), reader);
        if (decoded.Instructions.Any(i => IsUnmodeledWrite(i.Op.Name))) return false;
        var callee = CilContract.Read(pe, handle, decoded: decoded);
        return callee.CompleteExtent && !callee.OpaqueHandler &&
               callee.Unknowns.Length == 0 &&
               callee.ElementWrites.Length == 0 &&
               callee.Fields.All(f => f.Access != OpAccess.Write) &&
               callee.Calls.All(c => c.Candidates is [var target] && IsProvedNonMutatingExternalCall(c, target));
    }

    static bool IsProvedNonMutatingExternalCall(CallSite call, string callee)
    {
        if (IsCallbackFreePureCall(callee)) return true;
        string name = callee.Split(" slot ", 2)[0];
        int bang = name.IndexOf('!');
        int sep = name.IndexOf("::", StringComparison.Ordinal);
        if (bang < 0 || sep <= bang) return false;
        string type = name[(bang + 1)..sep];
        string member = name[(sep + 2)..];
        if ((type.StartsWith("System.Collections.Generic.List`1<", StringComparison.Ordinal) ||
             type.StartsWith("System.Collections.Generic.Dictionary`2<", StringComparison.Ordinal) ||
             type.StartsWith("System.Collections.Generic.HashSet`1<", StringComparison.Ordinal) ||
             type.StartsWith("System.Collections.Generic.Queue`1<", StringComparison.Ordinal) ||
             type.StartsWith("System.Collections.Generic.Stack`1<", StringComparison.Ordinal)) &&
            member is "Clear()->System.Void" or "get_Count()->System.Int32")
            return true;
        if (type is "UnityEngine.Vector2" or "UnityEngine.Vector3" or "UnityEngine.Vector4" or
                    "UnityEngine.Vector2Int" or "UnityEngine.Vector3Int" or "UnityEngine.Quaternion" or
                    "UnityEngine.Color" or "UnityEngine.Rect" &&
            member.StartsWith(".ctor(", StringComparison.Ordinal))
            return true;
        return false;
    }

    static bool CalleeFaultsFirst(PEReader pe, MethodDefinitionHandle handle, string origin)
    {
        var reader = pe.GetMetadataReader();
        int rva = reader.GetMethodDefinition(handle).RelativeVirtualAddress;
        if (rva == 0) return false;
        var decoded = CilBody.Read(pe.GetMethodBody(rva), reader);
        var callee = CilContract.Read(pe, handle, decoded: decoded);
        if (callee.Flow.Length == 0) return false;
        var fields = callee.Fields.ToDictionary(f => f.Site);
        var calls = callee.Calls.ToDictionary(c => c.Site);
        var elementWrites = callee.ElementWrites.ToDictionary(w => w.Site);
        var unknowns = callee.Unknowns.Select(u => u.Site).ToHashSet();
        var opsByOffset = decoded.Instructions.ToDictionary(i => (ulong)i.Offset, i => i.Op.Name);
        foreach (ulong site in callee.Flow[0].Sites)
        {
            if (unknowns.Contains(site) ||
                (opsByOffset.TryGetValue(site, out var opName) && IsUnmodeledWrite(opName)) ||
                decoded.Regions.Any(r => (int)site >= r.TryOffset && (int)site < r.TryOffset + r.TryLength || (int)site >= r.HandlerOffset && (int)site < r.HandlerOffset + r.HandlerLength))
                return false;
            if (fields.TryGetValue(site, out var f))
            {
                if (f.Receiver == origin) return true;
                if (f.Access == OpAccess.Write) return false;
            }
            else if (elementWrites.TryGetValue(site, out var ew))
            {
                return ew.Receiver == origin;
            }
            else if (calls.TryGetValue(site, out var c))
            {
                if (c.Callvirt && c.Arguments.Any(a => a.Role == "receiver" && a.Value?.Origin == origin)) return true;
                if (c.Candidates is not [var target] || !IsCallbackFreePureCall(target)) return false;
            }
        }
        return false;
    }
}
