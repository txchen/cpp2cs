using System.Reflection.Emit;

namespace Cpp2Cs;

static class IntegerPredicate
{
    public static (int Result, bool EqualOperands)? Evaluate(CilInstruction[] body, int[] args, bool instance)
    {
        var offsets = body.Select((i, n) => (i.Offset, n)).ToDictionary();
        Stack<int> stack = [];
        bool equal = false;
        for (int n = 0; n < body.Length; n++)
        {
            var i = body[n];
            var op = i.Op;
            string name = op.Name!.Replace(".s", "", StringComparison.Ordinal);
            if (name.StartsWith("ldarg", StringComparison.Ordinal) && !name.StartsWith("ldarga", StringComparison.Ordinal))
            {
                int arg = (char.IsAsciiDigit(name[^1]) ? name[^1] - '0' : (int)i.Bits) - (instance ? 1 : 0);
                if ((uint)arg >= (uint)args.Length) return null;
                stack.Push(args[arg]); continue;
            }
            if (op.Value >= OpCodes.Ldc_I4_M1.Value && op.Value <= OpCodes.Ldc_I4.Value)
            {
                stack.Push(op.Value <= OpCodes.Ldc_I4_8.Value ? op.Value - OpCodes.Ldc_I4_0.Value : (int)i.Bits); continue;
            }
            if (name == "ret") return stack.Count == 1 ? (stack.Pop(), equal) : null;
            bool branch;
            if (name == "br") branch = true;
            else if (!stack.TryPop(out int right)) return null;
            else if (name == "brtrue" || name == "brfalse") branch = (right != 0) == (name == "brtrue");
            else if (name == "switch")
            {
                if ((uint)right < (uint)i.Targets.Length)
                {
                    int destination = offsets[i.Targets[right]];
                    if (destination <= n) return null;
                    n = destination - 1;
                }
                continue;
            }
            else if (name == "conv.u1") { stack.Push((byte)right); continue; }
            else if (!stack.TryPop(out int left)) return null;
            else
            {
                if (name is "add" or "sub") { stack.Push(name == "add" ? unchecked(left + right) : unchecked(left - right)); continue; }
                if (name is "and" or "or" or "xor") { stack.Push(name == "and" ? left & right : name == "or" ? left | right : left ^ right); continue; }
                bool? result = name switch
                {
                    "ceq" or "beq" => left == right, "bne.un" => left != right,
                    "cgt" or "bgt" => left > right, "clt" or "blt" => left < right, "bge" => left >= right, "ble" => left <= right,
                    "cgt.un" or "bgt.un" => (uint)left > (uint)right, "clt.un" or "blt.un" => (uint)left < (uint)right, "bge.un" => (uint)left >= (uint)right, "ble.un" => (uint)left <= (uint)right, _ => null
                };
                if (result == null) return null;
                equal |= left == right && name is not ("beq" or "ceq" or "bne.un");
                if (name[0] == 'c') { stack.Push(result.Value ? 1 : 0); continue; }
                branch = result.Value;
            }
            if (branch)
            {
                if (i.Targets is not [int target] || offsets[target] <= n) return null;
                n = offsets[target] - 1;
            }
        }
        return null;
    }

    public static int[]? Signedness(CilBody left, CilBody right, int count, bool instance)
    {
        if (count is < 1 or > 3 || left.Instructions.Length > 100 || left.Instructions.Length != right.Instructions.Length) return null;
        bool different = false;
        foreach (var (a, b) in left.Instructions.Zip(right.Instructions))
        {
            if (a.Bits != b.Bits || a.Member != b.Member || !a.Targets.SequenceEqual(b.Targets)) return null;
            if (a.Op == b.Op) continue;
            string Normalize(OpCode op) => op.Name!.Replace(".un", "", StringComparison.Ordinal).Replace(".s", "", StringComparison.Ordinal);
            if (Normalize(a.Op) != Normalize(b.Op) || Normalize(a.Op) is not ("clt" or "cgt" or "bgt" or "bge" or "blt" or "ble")) return null;
            different = true;
        }
        if (!different) return null;
        int[] args = new int[count];
        for (int n = 0; n < count; n++)
        {
            args[n] = -1;
            var a = Evaluate(left.Instructions, args, instance); var b = Evaluate(right.Instructions, args, instance);
            if (a != null && b != null && a.Value.Result != b.Value.Result) return args;
            args[n] = 0;
        }
        return null;
    }

    public static int[]? Boundary(CilBody left, CilBody right, int count, bool instance)
    {
        if (count is < 1 or > 3 || left.Instructions.Length > 100 || right.Instructions.Length > 100) return null;
        int[] args = new int[count];
        bool Search(int slot)
        {
            if (slot < count)
            {
                foreach (int value in new[] { 0, 1, -1 }) { args[slot] = value; if (Search(slot + 1)) return true; }
                return false;
            }
            var a = Evaluate(left.Instructions, args, instance); var b = Evaluate(right.Instructions, args, instance);
            if (a is not { EqualOperands: true } || b is not { EqualOperands: true } || a.Value.Result == b.Value.Result) return false;
            for (int p = 0; p < count; p++)
            {
                int value = args[p];
                bool same = true;
                foreach (int delta in new[] { -1, 1 })
                {
                    args[p] = value + delta;
                    var x = Evaluate(left.Instructions, args, instance); var y = Evaluate(right.Instructions, args, instance);
                    same &= x != null && y != null && x.Value.Result == y.Value.Result;
                }
                args[p] = value;
                if (same) return true;
            }
            return false;
        }
        return Search(0) ? args : null;
    }
}
