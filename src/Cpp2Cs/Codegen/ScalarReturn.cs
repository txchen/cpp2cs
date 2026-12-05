using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using Iced.Intel;

namespace Cpp2Cs;

static class ScalarReturn
{
    public static double? Prove(IBinaryImage image, PhysicalMethod body, string result)
    {
        if (!body.Complete || body.Handler || body.Fragments.Length != 1 || body.Instructions is not [var load, var ret] || ret.Code != Code.Retnq || load.NextIP != ret.IP)
            return null;
        if (result is "System.Boolean" or "System.Int32" && load.Op0Register == Register.EAX)
        {
            if (load.Mnemonic == Mnemonic.Xor && load.Op1Register == Register.EAX)
                return 0;
            if (load.Code == Code.Mov_r32_imm32 && (result == "System.Int32" || load.Immediate32 <= 1))
                return unchecked((int)load.Immediate32);
        }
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
