using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

static class ScalarReturn
{
    public static double? Prove(IBinaryImage image, PhysicalMethod body, string result)
    {
        if (!body.Complete || body.Handler || body.Fragments.Length != 1 || body.Instructions is not [var load, var ret] || !TypedReturn.IsReturn(ret) || load.NextIP != ret.IP)
            return null;
        if (result == "System.Boolean" && load.Op0Register == Register.AL)
        {
            if (load.Mnemonic == Mnemonic.Xor && load.Op1Kind == OpKind.Register && load.Op1Register == Register.AL)
                return 0;
            if (load.Code == Code.Mov_r8_imm8 && load.Immediate8 <= 1)
                return load.Immediate8;
        }
        if (result is "System.Boolean" or "System.Int32" && load.Op0Register == Register.EAX)
        {
            if (load.Mnemonic == Mnemonic.Xor && load.Op1Kind == OpKind.Register && load.Op1Register == Register.EAX)
                return 0;
            if (load.Code == Code.Mov_r32_imm32 && (result == "System.Int32" || load.Immediate32 <= 1))
                return unchecked((int)load.Immediate32);
        }
        if (result == "System.Single" && load.Code == Code.Xorps_xmm_xmmm128 && load.Op0Register == Register.XMM0 && load.Op1Kind == OpKind.Register && load.Op1Register == Register.XMM0)
            return 0;
        if (result == "System.Double" && load.Code == Code.Xorpd_xmm_xmmm128 && load.Op0Register == Register.XMM0 && load.Op1Kind == OpKind.Register && load.Op1Register == Register.XMM0)
            return 0;
        if (load.Op0Register != Register.XMM0 || load.MemoryBase != Register.RIP || load.SegmentPrefix != Register.None)
            return null;
        try
        {
            double? value = (result, load.Code) switch
            {
                ("System.Double", Code.Movsd_xmm_xmmm64) => new Win64().ReturnValue(image, body.Instructions),
                ("System.Single", Code.Movss_xmm_xmmm32) => BinaryPrimitives.ReadSingleLittleEndian(image.Read(load.IPRelativeMemoryAddress, 4, SectionCharacteristics.MemRead, true)),
                _ => null
            };
            return value is double number && double.IsFinite(number) ? value : null;
        }
        catch (InvalidDataException) { return null; }
    }

    public static string Expression(string result, double value) => result switch
    {
        "System.Boolean" => value == 0 ? "false" : "true",
        "System.Int32" => Managed.Number(value),
        "System.Single" => ((float)value).ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f",
        "System.Double" => Managed.Number(value) + "d",
        _ => throw new InvalidDataException("Unsupported scalar return type.")
    };
}
