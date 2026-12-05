using System.Globalization;

namespace Cpp2Cs;

static class IntegralValue
{
    public static decimal? Read(string type, string? text)
    {
        if (!ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong bits))
        {
            if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long signed)) return null;
            bits = unchecked((ulong)signed);
        }
        return type switch
        {
            "System.Boolean" when bits <= 1 => bits,
            "System.Byte" => (byte)bits, "System.SByte" => (sbyte)bits,
            "System.UInt16" or "System.Char" => (ushort)bits, "System.Int16" => (short)bits,
            "System.UInt32" => (uint)bits, "System.Int32" => (int)bits,
            "System.UInt64" => bits, "System.Int64" => (long)bits,
            _ => null
        };
    }
}
