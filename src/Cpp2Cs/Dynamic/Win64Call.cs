namespace Cpp2Cs;

static class Win64Call
{
    const int Rax = 35, Rsp = 44, Xmm0 = 122;
    const int Rcx = 38, Rdx = 40, R8 = 106, R9 = 107;
    static readonly int[] Arguments = [Rcx, Rdx, R8, R9];

    internal static bool Indirect(ValueLayout layout) => layout.Size != 0 && Win64.HiddenBuffer(layout.Size);

    public static CallPlan Build(ValueLayout[] inputs, ValueLayout result)
    {
        var plan = new CallPlan(result.Size);
        int slot = 0;
        if (Indirect(result))
        {
            var buffer = plan.Reserve(result.Size);
            plan.Constants.Add((new(Arguments[slot++]), buffer.Address));
            plan.Outputs.Add((buffer, 0, result.Size));
        }
        else if (result.Size != 0) plan.Outputs.Add((new(result.Floating ? Xmm0 : Rax), 0, result.Size));

        var copies = inputs.Select(v => Indirect(v) ? plan.Reserve(v.Size) : default).ToArray();
        int slots = Math.Max(4, slot + inputs.Length + 1);
        ulong sp = plan.Reserve(slots * 8 + 16).Address + 8;
        plan.Constants.Add((new(Rsp), sp));
        plan.Constants.Add((new(0, sp), Sandbox.Sentinel));
        GuestLocation Next(bool fp) => slot >= 4 ? new(0, sp + 8 + (uint)slot * 8) :
            new(fp ? Xmm0 + slot : Arguments[slot]);
        for (int i = 0; i < inputs.Length; i++, slot++)
        {
            var input = inputs[i];
            var target = Next(input.Floating);
            if (Indirect(input))
            {
                plan.Constants.Add((target, copies[i].Address));
                target = copies[i];
            }
            plan.Inputs.Add((target, i, 0, input.Size));
        }
        plan.Constants.Add((Next(false), 0));
        return plan;
    }
}
