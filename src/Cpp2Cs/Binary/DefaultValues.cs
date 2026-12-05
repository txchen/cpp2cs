using System.Buffers.Binary;
using System.Text;

namespace Cpp2Cs;

static class DefaultValues
{
    public static object? Read(Metadata metadata, DefaultRow row, string type)
    {
        if (row.Data == -1)
            return null;
        int position = row.Data;
        ReadOnlySpan<byte> Take(int size)
        {
            var bytes = metadata.DefaultData(position, size);
            position += size;
            return bytes;
        }
        uint Compressed()
        {
            byte first = Take(1)[0];
            if (first < 0x80)
                return first;
            if (first < 0xc0)
                return (uint)((first & 63) << 8 | Take(1)[0]);
            if (first < 0xe0)
            {
                var tail = Take(3);
                return (uint)((first & 31) << 24 | tail[0] << 16 | tail[1] << 8 | tail[2]);
            }
            return first switch
            {
                0xf0 => BinaryPrimitives.ReadUInt32LittleEndian(Take(4)),
                0xfe => uint.MaxValue - 1,
                0xff => uint.MaxValue,
                _ => throw new InvalidDataException("Invalid default data integer.")
            };
        }
        int Integer()
        {
            if (metadata.Version < 29)
                return BinaryPrimitives.ReadInt32LittleEndian(Take(4));
            uint encoded = Compressed();
            return encoded == uint.MaxValue ? int.MinValue : (encoded & 1) == 0 ? (int)(encoded >> 1) : ~(int)(encoded >> 1);
        }
        string? String()
        {
            int length = Integer();
            if (length == -1)
                return null;
            try
            {
                return new UTF8Encoding(false, true).GetString(Take(length));
            }
            catch (DecoderFallbackException) { throw new InvalidDataException("Invalid default data string."); }
        }
        return type switch
        {
            "System.Boolean" => Take(1)[0] != 0,
            "System.Byte" => Take(1)[0],
            "System.SByte" => (sbyte)Take(1)[0],
            "System.Char" => (char)BinaryPrimitives.ReadUInt16LittleEndian(Take(2)),
            "System.UInt16" => BinaryPrimitives.ReadUInt16LittleEndian(Take(2)),
            "System.Int16" => BinaryPrimitives.ReadInt16LittleEndian(Take(2)),
            "System.Int32" => Integer(),
            "System.UInt32" => metadata.Version < 29 ? BinaryPrimitives.ReadUInt32LittleEndian(Take(4)) : Compressed(),
            "System.Int64" => BinaryPrimitives.ReadInt64LittleEndian(Take(8)),
            "System.UInt64" => BinaryPrimitives.ReadUInt64LittleEndian(Take(8)),
            "System.Single" => BinaryPrimitives.ReadSingleLittleEndian(Take(4)),
            "System.Double" => BinaryPrimitives.ReadDoubleLittleEndian(Take(8)),
            "System.String" => String(),
            _ => throw new InvalidDataException("Unsupported default data type.")
        };
    }
}
