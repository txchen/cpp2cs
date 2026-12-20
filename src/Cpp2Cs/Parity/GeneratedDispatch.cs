namespace Cpp2Cs;

record DispatchPair(ulong NativeSite, ulong CilSite, int Slot, string Receiver);

static class GeneratedDispatch
{
    public static DispatchPair[] Match(MethodContract original, MethodContract candidate)
    {
        static string? Target(CallSite call) => call.Candidates is [var callee] ? CallSite.Signature(callee) : null;
        List<DispatchPair> matches = [];
        foreach (var group in original.Calls.Where(c => c.Dispatch != null).GroupBy(Target))
        {
            if (group.Key == null || group.ToArray() is not [var before] || candidate.Calls.Where(c => Target(c) == group.Key).ToArray() is not [var after]) continue;
            var receiver = before.Dispatch!.Receiver;
            if (after.Dispatch is not { } managed || managed.Slot != before.Dispatch.Slot || managed.Receiver.Origin != receiver.Origin || receiver.Origin.Length == 0 || managed.Receiver.Text != receiver.Text) continue;
            if (!before.Arguments.Where(a => a.Role != "result").Select(a => a.Type).SequenceEqual(after.Arguments.Select(a => a.Type))) continue;
            matches.Add(new(before.Site, after.Site, managed.Slot, receiver.Origin));
        }
        return [.. matches];
    }
}
