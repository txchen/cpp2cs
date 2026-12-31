namespace Cpp2Cs;

static class Arm64Call
{
    internal const int Q0 = 104;
    internal const int X0 = 199;
    const int Sp = 4, Lr = 2;

    internal static int GuestRegister(uint register) => register switch
    {
        29 => 1, 30 => Lr, _ => X0 + (int)register
    };

    static (int First, int Width, int Count) Slots(ValueLayout value)
    {
        if (value.Floating) return (Q0, value.Size, 1);
        int width = value.HfaWidth;
        if (width > 0) return (Q0, width, value.Size / width);
        return (X0, 8, (value.Size + 7) / 8);
    }

    public static CallPlan Build(ValueLayout[] inputs, ValueLayout result, bool darwin = false)
    {
        var plan = new CallPlan(result.Size);
        var output = Slots(result);
        if (output.First == X0 && output.Count > 2)
        {
            var buffer = plan.Reserve(result.Size);
            plan.Constants.Add((new(X0 + 8), buffer.Address));
            plan.Outputs.Add((buffer, 0, result.Size));
        }
        else
            for (int j = 0; j < output.Count; j++)
            {
                int offset = j * output.Width;
                plan.Outputs.Add((new(output.First + j), offset, Math.Min(output.Width, result.Size - offset)));
            }

        var copies = inputs.Select(v => v.Size > 16 && v.HfaWidth == 0 ? plan.Reserve(v.Size) : default).ToArray();
        int x = 0, v = 0;
        int maximum = 8 + inputs.Sum(i => (i.Size + 7) & ~7);
        ulong sp = plan.Reserve(maximum).Address;
        ulong stack = sp;
        plan.Constants.Add((new(Sp), sp));
        plan.Constants.Add((new(Lr), Sandbox.Sentinel));
        GuestLocation Spill(int size, int align = 8)
        {
            if (!darwin) align = 8;
            ulong mask = (uint)(align - 1);
            ulong address = (stack + mask) & ~mask;
            stack = address + (uint)(align == 8 ? (size + 7) & ~7 : size);
            return new(0, address);
        }
        GuestLocation Pointer() => x < 8 ? new(X0 + x++) : Spill(8);
        for (int i = 0; i < inputs.Length; i++)
        {
            var input = inputs[i];
            if (copies[i].Address != 0)
            {
                plan.Constants.Add((Pointer(), copies[i].Address));
                plan.Inputs.Add((copies[i], i, 0, input.Size));
                continue;
            }
            var (first, width, count) = Slots(input);
            ref int next = ref (first == X0 ? ref x : ref v);
            if (next + count > 8)
            {
                next = 8;
                int align = !input.Composite ? input.Size : input.HfaWidth > 0 ? input.HfaWidth : 8;
                plan.Inputs.Add((Spill(input.Size, align), i, 0, input.Size));
                continue;
            }
            for (int j = 0; j < count; j++)
            {
                int offset = j * width;
                plan.Inputs.Add((new(first + next++, Widen: darwin && input.Code is 4 or 6), i, offset, Math.Min(width, input.Size - offset)));
            }
        }
        plan.Constants.Add((Pointer(), 0));
        return plan;
    }
}
