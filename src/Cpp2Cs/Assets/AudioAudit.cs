using System.Buffers.Binary;

namespace Cpp2Cs.Assets;

static class AudioAudit
{
    public static string? Wav(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (!Read(file, header) || !header[..4].SequenceEqual("RIFF"u8) || !header[8..].SequenceEqual("WAVE"u8))
            return "The RIFF/WAVE header is invalid.";
        long end = 8L + UInt32(header[4..]);
        if (end < 12 || end > file.Length) return "The RIFF size is outside the file.";
        Span<byte> format = stackalloc byte[40];
        bool hasFormat = false;
        uint? dataSize = null;
        uint lastLoopEnd = 0;
        Span<byte> sampler = stackalloc byte[36];
        while (file.Position < end)
        {
            if (end - file.Position < 8 || !Read(file, header[..8])) return "A WAVE chunk header is truncated.";
            uint size = UInt32(header[4..]);
            long next = file.Position + size + (size & 1u);
            if (next > end) return "A WAVE chunk exceeds the RIFF size.";
            if (header[..4].SequenceEqual("fmt "u8))
            {
                if (hasFormat || size < 16 || !Read(file, format[..(int)Math.Min(size, (uint)format.Length)]) || !ValidFormat(format, size))
                    return "The WAVE format chunk is invalid.";
                hasFormat = true;
            }
            else if (header[..4].SequenceEqual("data"u8))
            {
                if (dataSize != null) return "The WAVE file has multiple data chunks.";
                dataSize = size;
            }
            else if (header[..4].SequenceEqual("smpl"u8))
            {
                if (size < 36 || !Read(file, sampler)) return "The WAVE sampler header is truncated.";
                uint loops = UInt32(sampler[28..]);
                if (loops > (size - 36) / 24) return "The WAVE sampler loops are truncated.";
                for (uint i = 0; i < loops; i++)
                {
                    if (!Read(file, sampler[..24])) return "The WAVE sampler loop is truncated.";
                    uint start = UInt32(sampler[8..]), stop = UInt32(sampler[12..]);
                    if (start >= stop) return "The WAVE loop must start before it ends.";
                    lastLoopEnd = Math.Max(lastLoopEnd, stop);
                }
            }
            file.Position = next;
        }
        if (!hasFormat || dataSize == null) return "The WAVE file needs a format chunk and a data chunk.";
        ushort tag = UInt16(format);
        if (tag == 0xfffe) tag = UInt16(format[24..]);
        if (tag is 1 or 3)
        {
            int alignment = UInt16(format[12..]);
            if (dataSize.Value % alignment != 0) return "The WAVE data ends in a partial sample frame.";
            if (lastLoopEnd > dataSize.Value / alignment) return "The WAVE loop exceeds the sample frame count.";
        }
        return null;
    }

    static bool ValidFormat(ReadOnlySpan<byte> format, uint size)
    {
        ushort tag = UInt16(format);
        int channels = UInt16(format[2..]), align = UInt16(format[12..]), bits = UInt16(format[14..]);
        uint rate = UInt32(format[4..]), byteRate = UInt32(format[8..]);
        if (channels == 0 || align == 0 || rate == 0 || byteRate == 0 || size == 17) return false;
        int extra = size >= 18 ? UInt16(format[16..]) : 0;
        if (size >= 18 && extra > size - 18) return false;
        bool extensible = tag == 0xfffe;
        if (extensible)
        {
            if (extra < 22 || UInt16(format[18..]) == 0 || UInt16(format[18..]) > bits ||
                !format[26..40].SequenceEqual(new byte[] { 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71 }))
                return false;
            tag = UInt16(format[24..]);
            if (tag is not (1 or 3 or 6 or 7)) return false;
        }
        if (tag is 1 or 3)
            return (extensible || extra == 0) && bits > 0 && bits % 8 == 0 && (tag != 3 || bits is 32 or 64) &&
                align == (long)channels * bits / 8 && byteRate == (ulong)rate * (uint)align;
        if (size < 18) return false;
        return tag switch
        {
            6 or 7 => (extensible || extra == 0) && bits == 8 && align == channels && byteRate == (ulong)rate * (uint)align,
            2 => extra >= 4 && bits == 4 && align >= 7 * channels && UInt16(format[20..]) > 0 &&
                extra >= 4 + 4 * UInt16(format[20..]) && UInt16(format[18..]) == 2 + (align - 7 * channels) * 2 / channels,
            0x11 => extra >= 2 && bits == 4 && align >= 4 * channels && align % (4 * channels) == 0 &&
                UInt16(format[18..]) == 1 + (align - 4 * channels) * 2 / channels,
            0x50 => extra >= 22 && UInt16(format[18..]) is 1 or 2 or 4 &&
                UInt32(format[20..]) > 0 && UInt16(format[24..]) is 1 or 2 or 4 or 8,
            0x55 => extra >= 12 && UInt16(format[18..]) is 1 or 2 && UInt32(format[20..]) <= 2 &&
                UInt16(format[24..]) > 0 && UInt16(format[26..]) > 0,
            _ => false
        };
    }

    public static string? Ogg(string path)
    {
        const int headerSize = 27, packetLimit = 4 * 1024 * 1024;
        using var file = File.OpenRead(path);
        byte[] buffer = new byte[headerSize + 255 + 255 * 255];
        using var packetBuffer = new MemoryStream();
        uint? active = null;
        uint sequence = 0;
        int headers = 0;
        byte channels = 0;
        bool continued = false;
        bool sawPage = false;
        while (file.Position < file.Length)
        {
            long offset = file.Position;
            var page = buffer.AsSpan();
            if (!Read(file, page[..headerSize])) return $"Ogg page at byte {offset} is truncated.";
            if (!page[..4].SequenceEqual("OggS"u8) || page[4] != 0 || (page[5] & ~7) != 0)
                return $"Ogg page at byte {offset} has an invalid header.";
            var laces = page.Slice(headerSize, page[26]);
            if (!Read(file, laces)) return $"Ogg page at byte {offset} has a truncated segment table.";
            int length = 0;
            foreach (byte lace in laces) length += lace;
            int payload = headerSize + laces.Length;
            if (!Read(file, page.Slice(payload, length))) return $"Ogg page at byte {offset} has a truncated payload.";
            uint stored = UInt32(page[22..]);
            page[22..26].Clear();
            if (OggHeader.Checksum(page[..(payload + length)]) != stored) return $"Ogg page at byte {offset} has an invalid CRC.";

            uint serial = UInt32(page[14..]), pageSequence = UInt32(page[18..]);
            bool start = (page[5] & 2) != 0;
            if (start)
            {
                if (active.HasValue) return "A new Ogg stream starts before the prior stream ends.";
                if (page[5] != 2 || laces.Length != 1 || laces[0] != 30 || pageSequence != 0 ||
                    !ValidIdentification(page.Slice(payload, length))) return "The Vorbis identification header is invalid.";
                active = serial;
                sequence = 1;
                headers = 1;
                channels = page[payload + 11];
                continued = false;
                sawPage = true;
                continue;
            }
            if (active != serial || sequence++ != pageSequence ||
                continued != ((page[5] & 1) != 0)) return $"Ogg page at byte {offset} has an invalid sequence or continuation.";
            foreach (byte lace in laces)
            {
                if (headers < 3)
                {
                    if (packetBuffer.Length + lace > packetLimit) return "A Vorbis header packet exceeds the size limit.";
                    packetBuffer.Write(page.Slice(payload, lace));
                    if (lace != 255)
                    {
                        var packet = packetBuffer.GetBuffer().AsSpan(0, (int)packetBuffer.Length);
                        if (headers == 1 && !ValidComment(packet)) return "The Vorbis comment header is invalid.";
                        if (headers == 2 && !VorbisSetup.ValidForChannels(packet, channels))
                            return "The Vorbis setup header is invalid for the channel count.";
                        packetBuffer.SetLength(0);
                        if (++headers == 3) packetBuffer.Capacity = 0;
                    }
                }
                payload += lace;
                continued = lace == 255;
            }
            if ((page[5] & 4) != 0)
            {
                if (headers != 3 || continued) return "The Ogg stream ends before its packet is complete.";
                active = null;
            }
        }
        if (!sawPage) return "The Vorbis identification header is missing.";
        if (headers < 3) return "The Vorbis setup header is missing.";
        if (continued) return "The last Ogg packet is truncated.";
        return active.HasValue ? "The Ogg stream has no end page." : null;
    }

    static bool ValidComment(ReadOnlySpan<byte> packet)
    {
        static bool SkipString(ref ReadOnlySpan<byte> remaining)
        {
            if (remaining.Length < 4 || UInt32(remaining) > remaining.Length - 4) return false;
            remaining = remaining[(4 + (int)UInt32(remaining))..];
            return true;
        }
        if (!packet.StartsWith("\x03vorbis"u8)) return false;
        var fields = packet[7..];
        if (!SkipString(ref fields) || fields.Length < 5) return false;
        uint comments = UInt32(fields);
        fields = fields[4..];
        if (comments > (fields.Length - 1) / 4) return false;
        for (uint i = 0; i < comments; i++)
            if (!SkipString(ref fields)) return false;
        return !fields.IsEmpty && (fields[0] & 1) != 0 && !fields[1..].ContainsAnyExcept((byte)0);
    }

    static bool ValidIdentification(ReadOnlySpan<byte> packet) =>
        packet.Length == 30 && packet.StartsWith("\x01vorbis"u8) && UInt32(packet[7..]) == 0 && packet[11] != 0 &&
        UInt32(packet[12..]) != 0 && (packet[28] & 15) is >= 6 and <= 13 &&
        (packet[28] >> 4) is >= 6 and <= 13 && (packet[28] & 15) <= packet[28] >> 4 && packet[29] == 1;

    static bool Read(Stream stream, Span<byte> bytes) => stream.ReadAtLeast(bytes, bytes.Length, false) == bytes.Length;
    static uint UInt32(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt32LittleEndian(bytes);
    static ushort UInt16(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16LittleEndian(bytes);
}
