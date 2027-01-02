using System.Globalization;
using System.Reflection.Emit;
using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static class CilIteration
{
    sealed class Cursor(List<object?> items)
    {
        int index = -1;
        internal int Advance() => ++index < items.Count ? 1 : 0;
        internal object? Current => (uint)index < items.Count ? items[index] : null;
    }

    // The joined CIL call frame proves the invariant receiver. Replay only known loop keys.
    internal static bool Matches(MethodContract body, CilBody decoded, CallSite peer, string?[] keys)
    {
        var ops = decoded.Instructions;
        var labels = ops.Index().ToDictionary(p => p.Item.Offset, p => p.Index);
        var calls = body.Calls.ToDictionary(c => c.Site);
        string collectionType = $"mscorlib.dll!System.Collections.Generic.List`1<{peer.Arguments[1].Type}>::";
        Stack<object?> stack = [];
        object?[] locals = new object?[decoded.Locals.Length];
        int matched = 0, pc = 0;

        // Skip an unrelated arm only if every normal exit rejoins the other arm.
        bool Rejoin(int start, int join)
        {
            if (matched == 0 || stack.Count != 0 || start == join || decoded.Regions.Length != 0) return false;
            HashSet<int> seen = [];
            HashSet<int> changed = [];
            Stack<int> pending = new([start]);
            bool reached = false;
            while (pending.TryPop(out int index))
            {
                if (index == join) { reached = true; continue; }
                if ((uint)index >= ops.Length) return false;
                if (!seen.Add(index)) continue;
                var op = ops[index];
                if ((ulong)op.Offset == peer.Site || op.Op.FlowControl is FlowControl.Return or FlowControl.Throw ||
                    (op.LoadedLocal ?? op.AddressedLocal) is int read && Tracked(locals[read])) return false;
                if ((op.StoredLocal ?? op.AddressedLocal) is int write) changed.Add(write);
                foreach (int target in op.Targets) pending.Push(labels[target]);
                if (op.Op.FlowControl != FlowControl.Branch) pending.Push(index + 1);
            }
            if (!reached) return false;
            foreach (int local in changed) locals[local] = null;
            pc = join;
            return true;
        }
        for (int budget = 4096; budget > 0 && (uint)pc < ops.Length; budget--)
        {
            var i = ops[pc++];
            string name = i.Op.Name!;
            if (name == "nop") continue;
            if (i.StoredLocal is int store) { locals[store] = stack.Pop(); continue; }
            if (i.LoadedLocal is int load)
            {
                if (locals[load] is Cursor) return false;
                stack.Push(locals[load]);
                continue;
            }
            if (i.AddressedLocal is int address)
            {
                if (locals[address] is not Cursor cursor) return false;
                stack.Push(cursor);
                continue;
            }
            if (i.Int32Constant is int number) { stack.Push(number); continue; }
            if (name == "ldstr") { stack.Push(i.Text); continue; }
            if (name == "dup") { stack.Push(stack.Peek()); continue; }
            if (name == "newarr")
            {
                if (stack.Pop() is not int count || count < 0 || count > 4096) return false;
                stack.Push(new object?[count]);
                continue;
            }
            if (name.StartsWith("stelem", StringComparison.Ordinal))
            {
                object? item = stack.Pop();
                if (stack.Pop() is not int index || stack.Pop() is not object?[] array || (uint)index >= array.Length ||
                    item is not (int or string)) return false;
                array[index] = item;
                continue;
            }
            if (name.StartsWith("ldelem", StringComparison.Ordinal) && name != "ldelema")
            {
                if (stack.Pop() is not int index || stack.Pop() is not object?[] array || (uint)index >= array.Length) return false;
                stack.Push(array[index]);
                continue;
            }
            if (name == "ldlen" && stack.Peek() is object?[] items) { stack.Pop(); stack.Push(items.Length); continue; }
            if (name == "conv.i4" && stack.Peek() is int) continue;
            if (name is "add" or "clt" or "ceq" or "cgt")
            {
                if (stack.Pop() is not int right || stack.Pop() is not int left) return false;
                stack.Push(name switch { "add" => unchecked(left + right), "clt" => left < right ? 1 : 0,
                    "cgt" => left > right ? 1 : 0, _ => left == right ? 1 : 0 });
                continue;
            }
            if (i.Op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch)
            {
                if (i.Targets is not [int target]) return false;
                bool take;
                string branch = name.Replace(".s", "", StringComparison.Ordinal);
                if (branch == "br") take = true;
                else if (branch is "brtrue" or "brfalse")
                {
                    if (stack.Pop() is not int flag)
                    {
                        if (Rejoin(pc, labels[target]) || Rejoin(labels[target], pc)) continue;
                        return false;
                    }
                    take = (flag != 0) == (branch == "brtrue");
                }
                else if (branch is "blt" or "bge" or "bne.un" or "beq")
                {
                    if (stack.Pop() is not int right || stack.Pop() is not int left) return false;
                    take = branch switch { "blt" => left < right, "bge" => left >= right, "beq" => left == right, _ => left != right };
                }
                else return false;
                if (take) pc = labels[target];
                continue;
            }
            if (name is "call" or "callvirt" or "newobj")
            {
                if (!calls.TryGetValue((ulong)i.Offset, out var call) || Target(call) is not string target) return false;
                object?[] args = new object?[call.Arguments.Length];
                for (int n = args.Length - 1; n >= 0; n--) args[n] = stack.Pop();
                object? result = null;
                string member = CalleeEquivalence.NormalizeBcl(target);
                int separator = member.IndexOf("::", StringComparison.Ordinal);
                bool list = member.StartsWith(collectionType, StringComparison.Ordinal);
                string method = separator < 0 ? "" : member[(separator + 2)..];
                if (call == peer)
                {
                    if (args[1] is not (int or string) || Convert.ToString(args[1], CultureInfo.InvariantCulture) != keys[matched++]) return false;
                    if (matched == keys.Length) return true;
                }
                else if (list && name == "newobj" && method == ".ctor()->System.Void") result = new List<object?>();
                else if (list && args is [List<object?> collection, var item] && method.StartsWith("Add(", StringComparison.Ordinal) &&
                    item is int or string) collection.Add(item);
                else if (list && args is [List<object?> source, int index] && method.StartsWith("get_Item(", StringComparison.Ordinal) &&
                    (uint)index < source.Count) result = source[index];
                else if (list && args is [List<object?> values] && method == "get_Count()->System.Int32") result = values.Count;
                else if (list && args is [List<object?> sequence] && method.StartsWith("GetEnumerator()", StringComparison.Ordinal))
                    result = new Cursor(sequence);
                else if (args is [Cursor iterator] && method == "MoveNext()->System.Boolean") result = iterator.Advance();
                else if (args is [Cursor current] && method.StartsWith("get_Current()", StringComparison.Ordinal)) result = current.Current;
                else if (args.Any(Tracked)) return false;
                if (name == "newobj" || call.Result?.Type != "System.Void") stack.Push(result);
                continue;
            }
            if (i.Op.StackBehaviourPop == StackBehaviour.Varpop || i.Op.StackBehaviourPush == StackBehaviour.Varpush) return false;
            int pops = i.Op.StackBehaviourPop == StackBehaviour.Pop0 ? 0 : i.Op.StackBehaviourPop.ToString().Split('_').Length;
            for (int n = 0; n < pops; n++) if (Tracked(stack.Pop())) return false;
            if (i.Op.StackBehaviourPush != StackBehaviour.Push0) stack.Push(null);
        }
        return false;
    }

    static bool Tracked(object? value) => value is List<object?> or Cursor or object?[];
}
