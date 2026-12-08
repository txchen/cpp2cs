using System.Buffers.Binary;
using System.Text;

namespace Cpp2Cs;

static class DefaultValues
{
    public static object? Read(Metadata metadata, DefaultRow row, int type)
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
            if (length < 0)
                throw new InvalidDataException("Invalid default data string.");
            int start = position;
            int bytes;
            if (metadata.Version < 29)
            {
                int units = 0;
                while (units < length)
                {
                    byte lead = Take(1)[0];
                    int width = lead < 0x80 ? 1 : (lead & 0xe0) == 0xc0 ? 2 : (lead & 0xf0) == 0xe0 ? 3 : (lead & 0xf8) == 0xf0 ? 4 : throw new InvalidDataException("Invalid default data string.");
                    if (width > 1)
                        Take(width - 1);
                    units += width == 4 ? 2 : 1;
                    if (units > length)
                        throw new InvalidDataException("Invalid default data string.");
                }
                bytes = position - start;
            }
            else
            {
                bytes = length;
                position += length;
            }
            try
            {
                return new UTF8Encoding(false, true).GetString(metadata.DefaultData(start, bytes));
            }
            catch (DecoderFallbackException) { throw new InvalidDataException("Invalid default data string."); }
        }
        return type switch
        {
            0x02 => Take(1)[0] != 0,
            0x05 => Take(1)[0],
            0x04 => (sbyte)Take(1)[0],
            0x03 => (char)BinaryPrimitives.ReadUInt16LittleEndian(Take(2)),
            0x07 => BinaryPrimitives.ReadUInt16LittleEndian(Take(2)),
            0x06 => BinaryPrimitives.ReadInt16LittleEndian(Take(2)),
            0x08 => Integer(),
            0x09 => metadata.Version < 29 ? BinaryPrimitives.ReadUInt32LittleEndian(Take(4)) : Compressed(),
            0x0a => BinaryPrimitives.ReadInt64LittleEndian(Take(8)),
            0x0b => BinaryPrimitives.ReadUInt64LittleEndian(Take(8)),
            0x0c => BinaryPrimitives.ReadSingleLittleEndian(Take(4)),
            0x0d => BinaryPrimitives.ReadDoubleLittleEndian(Take(8)),
            0x0e => String(),
            _ => throw new InvalidDataException($"Unsupported default data type: 0x{type:X2}.")
        };
    }
}
