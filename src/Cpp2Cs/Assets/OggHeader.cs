using System.Buffers.Binary;

namespace Cpp2Cs.Assets;

public static class OggHeader
{
    public static bool Check(string path, bool repair, bool write = true)
    {
        bool modify = repair && write;
        using var file = new FileStream(path, FileMode.Open, modify ? FileAccess.ReadWrite : FileAccess.Read,
            modify ? FileShare.None : FileShare.Read);
        Span<byte> page = stackalloc byte[58];
        if (file.ReadAtLeast(page, page.Length, false) != page.Length || !page[..4].SequenceEqual("OggS"u8) ||
            page[4] != 0 || page[5] != 2 || UInt32(page[18..]) != 0 || page[26] != 1 || page[27] != 30 ||
            !page[28..35].SequenceEqual("\x01vorbis"u8) || UInt32(page[35..]) != 0 || page[39] == 0 ||
            UInt32(page[40..]) == 0 || page[57] != 1 || (page[56] & 15) < 6 || page[56] >> 4 > 13 ||
            (page[56] & 15) > page[56] >> 4)
            return false;

        byte originalChannels = page[39];
        uint stored = UInt32(page[22..]);
        page[22..26].Clear();
        uint crc = Checksum(page);
        if (originalChannels == 1 && ReadSetup(file, UInt32(page[14..])) is byte[] setup)
        {
            byte? checksumChannels = null;
            if (crc != stored)
            {
                for (int candidate = 2; candidate <= byte.MaxValue; candidate++)
                {
                    page[39] = (byte)candidate;
                    if (Checksum(page) != stored) continue;
                    checksumChannels = (byte)candidate;
                    break;
                }
            }
            page[39] = VorbisSetup.ResolveChannels(setup, checksumChannels, out bool ambiguous) ?? originalChannels;
            if (ambiguous) return !repair;
            crc = Checksum(page);
        }
        if (crc == stored && originalChannels == page[39]) return false;
        if (modify)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(page[22..], crc);
            file.Position = 0;
            file.Write(page);
        }
        return true;
    }

    private static byte[]? ReadSetup(FileStream file, uint serial)
    {
        const int limit = 4 * 1024 * 1024;
        byte[] page = new byte[27 + 255 + 255 * 255];
        using var packet = new MemoryStream();
        bool comment = true, continued = false;
        for (uint sequence = 1; file.Position < limit; sequence++)
        {
            if (!Read(file, page.AsSpan(0, 27)) || !page.AsSpan(0, 4).SequenceEqual("OggS"u8) || page[4] != 0 ||
                (page[5] & ~4) != (continued ? 1 : 0) || UInt32(page.AsSpan(14)) != serial ||
                UInt32(page.AsSpan(18)) != sequence) return null;
            var segments = page.AsSpan(27, page[26]);
            if (segments.IsEmpty || !Read(file, segments)) return null;
            int offset = 27 + segments.Length, length = 0;
            foreach (byte n in segments) length += n;
            if (!Read(file, page.AsSpan(offset, length))) return null;
            uint stored = UInt32(page.AsSpan(22));
            page.AsSpan(22, 4).Clear();
            if (Checksum(page.AsSpan(0, offset + length)) != stored) return null;
            foreach (byte n in segments)
            {
                packet.Write(page, offset, n);
                offset += n;
                continued = n == 255;
                if (continued) continue;
                if (!comment) return packet.ToArray();
                if (!packet.GetBuffer().AsSpan(0, (int)packet.Length).StartsWith("\x03vorbis"u8)) return null;
                comment = false;
                packet.SetLength(0);
            }
            if ((page[5] & 4) != 0) return null;
        }
        return null;
    }

    private static bool Read(Stream stream, Span<byte> data) => stream.ReadAtLeast(data, data.Length, false) == data.Length;
    private static uint UInt32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);

    internal static uint Checksum(ReadOnlySpan<byte> page)
    {
        uint crc = 0;
        foreach (byte value in page)
        {
            crc ^= (uint)value << 24;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ ((crc & 0x80000000) == 0 ? 0u : 0x04C11DB7u);
        }
        return crc;
    }
}
