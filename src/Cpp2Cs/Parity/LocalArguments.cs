using static Cpp2Cs.ValueOriginParity;

namespace Cpp2Cs;

static partial class ExpressionParity
{
    const string PositionCode = "COLLECTION_ORDER_MISMATCH";
    const string ListPrefix = "mscorlib.dll!System.Collections.Generic.List`1<";

    static string? WriteType(string name)
    {
        name = CalleeEquivalence.NormalizeBcl(CallSite.Signature(name));
        int end = name.IndexOf(">::", StringComparison.Ordinal);
        if (end < ListPrefix.Length || !name.StartsWith(ListPrefix, StringComparison.Ordinal)) return null;
        string type = name[ListPrefix.Length..end];
        string member = name[(end + 1)..];
        return (member == $"::Add({type})->System.Void" ||
            member == $"::Insert(System.Int32,{type})->System.Void") ? name[..(end + 1)] : null;
    }

    static bool Origin(Value? value) => value is { Pure: true } && value.Nodes().All(n =>
        n.Op is "arg" or "field" or "literal" or "number");

    static string? IndexedList(Flow flow, Value list, Value item)
    {
        if (item.Op != "allocation" || list is not { Op: "call", A.B: { A: { Op: "field", A: { } source } key, B: null } } ||
            source != item || key.Type != Int || list.Type != $"System.Collections.Generic.List`1<{item.Type}>") return null;
        string owner = $"mscorlib.dll!System.Collections.Generic.Dictionary`2<{Int},{list.Type}>";
        if (list.Name != $"{owner}::get_Item({Int})->{list.Type}" ||
            flow.Facts.Calls.Values.Count(n => n == list.Name) != 1 || flow.Facts.Calls.Values.Count(n => n == item.Name) != 1 ||
            flow.Facts.Calls.Where(p => p.Value == $"{owner}::ContainsKey({Int})->{Bool}").ToArray() is not [var test] ||
            flow.Facts.Calls.Where(p => p.Value == $"{owner}::Add({Int},{list.Type})->System.Void").ToArray() is not [var add] ||
            flow.Facts.Inputs[test.Key] is not [_, { } checkedKey] || flow.Facts.Inputs[add.Key] is not [_, { } addedKey, { Op: "allocation" }] ||
            checkedKey.A != item || addedKey.A != item || checkedKey.Name != key.Name || addedKey.Name != key.Name) return null;
        var branch = flow.Facts.Guards.Where(g => g.Test.Nodes().Any(n => n.Op == "call" && n.Site == test.Key)).ToArray();
        if (branch is not [var guard] || guard.Yes == guard.No) return null;
        var write = flow.Blocks.Values.First(b => b.Sites.Contains(add.Key));
        var read = flow.Blocks.Values.First(b => b.Sites.Contains(list.Site));
        if (flow.AtEffect(guard, write.Start) is not { Op: "!", A: { Op: "call" } call } || call.Site != test.Key ||
            !flow.Reaches(guard.Yes, read.Start) || !flow.Reaches(guard.No, read.Start)) return null;
        var map = flow.Facts.Inputs[list.Site][0];
        if (map != null && (!Origin(map) || !SameProducer(map, flow.Facts.Inputs[test.Key][0]) ||
            !SameProducer(map, flow.Facts.Inputs[add.Key][0]))) return null;
        if (map == null && (flow.Facts.Inputs[test.Key][0] != null || flow.Facts.Inputs[add.Key][0] != null)) return null;
        return $"{map?.Text} {list.Name} by {key.Name}";
    }

    static bool SameListWrite(Flow a, Value? list, Value? item, Flow b, Value? other, Value? value)
    {
        if (list == null || item == null || other == null || value == null) return false;
        if (Origin(list) && Origin(item)) return SameProducer(list, other) && SameProducer(item, value);
        return item.Name == value.Name && IndexedList(a, list, item) is string index && IndexedList(b, other, value) == index;
    }

    static string? Position(Flow flow, CallSite call, out Value? receiver, out Value? item)
    {
        receiver = item = null;
        if (call is not { Dispatch: null, Slot: null, Arguments: [{ Role: "receiver" }, ..] } ||
            !flow.Facts.Inputs.TryGetValue(call.Site, out var values) || values.Length != call.Arguments.Length || values.Length < 2) return null;
        receiver = values[0];
        item = values[^1];
        return values switch
        {
            [_, _] => "append",
            [_, { Op: "number", Type: Int } index, _] when int.TryParse(index.Name, out int n) && n >= 0 => "insert at " + index.Name,
            _ => null
        };
    }

    static bool OtherSlotsMatch(Anchor call, int slot)
    {
        for (int i = 0; i < call.Before.Length; i++)
        {
            if (i == slot) continue;
            if (call.Before[i] is not { Pure: true } source || !SameProducer(source, call.After[i]) ||
                source.Nodes().Any(n => n.Op == "index" || n.Op == "call" && !n.Name.Contains("::get_", StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    static IEnumerable<Finding> LocalArguments(MethodContract native, MethodContract cil, Flow a, Flow b,
        Anchor[] anchors, ulong imageBase, Action<string>? compared)
    {
        foreach (var call in native.Calls)
        {
            if (Target(call) is not string name || WriteType(name) is not string list ||
                !native.Blocks.Any(block => block.Instructions.Any(i => i.IP == call.Site &&
                    i.Code is Iced.Intel.Code.Call_rel32_64 or Iced.Intel.Code.Jmp_rel32_64)) ||
                native.Calls.Count(c => c.Candidates.Any(t => WriteType(t) == list)) != 1 ||
                cil.Calls.Where(c => c.Candidates.Any(t => WriteType(t) == list)).ToArray() is not [var peer] ||
                Target(peer) == null || !CallEvidence.Unambiguous(native, [call], name) ||
                Position(a, call, out var receiver, out var item) is not string before ||
                Position(b, peer, out var other, out var value) is not string after ||
                !SameListWrite(a, receiver, item, b, other, value) || !CallEvidence.SameArm(native, call, cil, peer)) continue;
            compared?.Invoke(PositionCode);
            if (before != after)
                yield return Difference(native, imageBase, call.Site, PositionCode, $"{receiver!.Text}: {before}, {item!.Text}", $"{other!.Text}: {after}, {value!.Text}");
        }
        foreach (var p in anchors)
        {
            if (p.Left.Arguments.Any(arg => arg.Role == "result") || p.Right.Arguments.Length != p.Before.Length) continue;
            int first = p.Left.Arguments.FirstOrDefault()?.Role == "receiver" ? 1 : 0;
            for (int i = first; i < p.Before.Length; i++)
            {
                if (p.Before[i] is not { Pure: true } x || p.After[i] is not { Pure: true } y ||
                    p.Right.Arguments[i].IsImplicit || p.Left.Arguments[i].IsImplicit) continue;
                string type = p.Right.Arguments[i].Type;
                string? code = (x.Op, y.Op) switch
                {
                    ("literal", "literal") when type == "System.String" && x.Name != "\"\"" && y.Name != "\"\"" => "CALL_STRING_ARG_MISMATCH",
                    ("number", "number") when type == Int && x.Type == Int && y.Type == Int && int.TryParse(x.Name, out int n) =>
                        n is >= 100 and <= 0x0FFFFFFF ? "CALL_INT_ID_MISSING" : "CALL_SMALL_INT_ARG_MISMATCH",
                    ("number", "number") when type == Bool && x.Name is "0" or "1" && y.Name is "0" or "1" => "BOOL_ARG_INVERSION",
                    ("field", "field") when x.Type == type && Siblings(x, y) => FieldCode,
                    ("call", "call") when x.Type == type && y.Type == type && x.Name != y.Name &&
                        !x.Name.Contains('<') && !y.Name.Contains('<') &&
                        x.Name.Contains("::get_", StringComparison.Ordinal) && y.Name.Contains("::get_", StringComparison.Ordinal) &&
                        x.Name.Split("::")[0] == y.Name.Split("::")[0] && x.A is { A: { } root, B: null } && Origin(root) &&
                        SameProducer(x.A, y.A) => FieldCode,
                    _ => null
                };
                if (code == null || !OtherSlotsMatch(p, i) || !CallEvidence.SameArm(native, p.Left, cil, p.Right) ||
                    !a.Replayed(p.Left.Site, i, x) || !b.Replayed(p.Right.Site, i, y)) continue;
                compared?.Invoke(code);
                if (x.Text == y.Text) continue;
                string label = $"{p.Name} argument {i - first}";
                yield return Difference(native, imageBase, p.Left.Site, code, $"{label}: {x.Text}", $"{label}: {y.Text}");
            }
        }
    }
}
