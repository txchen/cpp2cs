using System.Reflection.Metadata;

namespace Cpp2Cs;

static class ScalarParity
{
    public static string Code(string result) => result switch
    {
        "System.Int32" => "CONST_INT_RETURN_MISMATCH",
        "System.Boolean" => "BOOL_RETURN_MISMATCH",
        _ => "CONST_FLOAT_RETURN_MISMATCH"
    };

    public static double? Read(BlobReader il, string result)
    {
        if (il.Length < 2) return null;
        var instruction = (ILOpCode)il.ReadByte();
        double? value = (result, instruction, il.Length) switch
        {
            ("System.Double", ILOpCode.Ldc_r8, 10) => il.ReadDouble(),
            ("System.Single", ILOpCode.Ldc_r4, 6) => il.ReadSingle(),
            ("System.Int32" or "System.Boolean", >= ILOpCode.Ldc_i4_m1 and <= ILOpCode.Ldc_i4_8, 2) => (int)instruction - (int)ILOpCode.Ldc_i4_0,
            ("System.Int32" or "System.Boolean", ILOpCode.Ldc_i4_s, 3) => il.ReadSByte(),
            ("System.Int32" or "System.Boolean", ILOpCode.Ldc_i4, 6) => il.ReadInt32(),
            _ => null
        };
        return value != null && il.RemainingBytes == 1 && il.ReadByte() == (byte)ILOpCode.Ret ? value : null;
    }
}
