using System.Numerics;

namespace Cpp2Cs.Assets;

internal static class VorbisSetup
{
    internal static bool ValidForChannels(ReadOnlySpan<byte> packet, byte channels) =>
        Resolve(packet, channels, true, out _) == channels;

    internal static byte? ResolveChannels(byte[] packet, byte? checksumChannels, out bool ambiguous) =>
        Resolve(packet, checksumChannels, false, out ambiguous);

    static byte? Resolve(ReadOnlySpan<byte> packet, byte? checksumChannels, bool exact, out bool ambiguous)
    {
        ambiguous = false;
        if (!packet.StartsWith("\x05vorbis"u8)) return null;
        var bits = new Bits(packet, 56);
        try
        {
            int books = bits.Read(8) + 1;
            for (int i = 0; i < books; i++) ReadBook(ref bits);
            int times = bits.Read(6) + 1;
            for (int i = 0; i < times; i++) Require(bits.Read(16) == 0);
            int floors = bits.Read(6) + 1;
            for (int i = 0; i < floors; i++) ReadFloor(ref bits, books);
            int residues = bits.Read(6) + 1;
            for (int i = 0; i < residues; i++) ReadResidue(ref bits, books);
            if (checksumChannels is byte count)
            {
                var candidate = bits;
                try
                {
                    ReadMappingsAndModes(ref candidate, count, floors, residues);
                    return count;
                }
                catch (InvalidDataException) { }
            }
            if (exact) return null;
            byte? unique = null;
            for (int channels = 1; channels <= byte.MaxValue; channels++)
            {
                var candidate = bits;
                try { ReadMappingsAndModes(ref candidate, channels, floors, residues); }
                catch (InvalidDataException) { continue; }
                if (channels == 1) return null;
                if (unique.HasValue) { ambiguous = true; return null; }
                unique = (byte)channels;
            }
            return unique;
        }
        catch (InvalidDataException) { return null; }
    }

    private static void ReadBook(ref Bits bits)
    {
        Require(bits.Read(24) == 0x564342);
        int dimensions = bits.Read(16), entries = bits.Read(24);
        Require(dimensions > 0 && entries > 0);
        if (bits.Read(1) != 0)
        {
            int length = 1 + bits.Read(5);
            for (int left = entries; left > 0; length++)
            {
                Require(length <= 32);
                int n = bits.Read(Width(left));
                Require(n <= left);
                left -= n;
            }
        }
        else if (bits.Read(1) == 0) bits.Skip(5L * entries);
        else for (int i = 0; i < entries; i++) if (bits.Read(1) != 0) bits.Skip(5);
        int lookup = bits.Read(4);
        if (lookup == 0) return;
        Require(lookup <= 2);
        bits.Skip(64);
        int width = bits.Read(4) + 1;
        bits.Skip(1);
        long values = (long)entries * dimensions;
        if (lookup == 1)
        {
            int low = 1, high = entries;
            while (low < high)
            {
                int middle = (low + high + 1) / 2;
                long power = 1;
                for (int i = 0; i < dimensions && power <= entries; i++) power *= middle;
                if (power <= entries) low = middle;
                else high = middle - 1;
            }
            values = low;
        }
        bits.Skip(values * width);
    }

    private static void ReadFloor(ref Bits bits, int books)
    {
        int type = bits.Read(16);
        if (type == 0)
        {
            bits.Skip(54);
            int count = bits.Read(4) + 1;
            for (int i = 0; i < count; i++) Require(bits.Read(8) < books);
            return;
        }
        Require(type == 1);
        Span<int> partitions = stackalloc int[bits.Read(5)];
        Span<int> dimensions = stackalloc int[16];
        int highest = -1;
        for (int i = 0; i < partitions.Length; i++) highest = Math.Max(highest, partitions[i] = bits.Read(4));
        for (int i = 0; i <= highest; i++)
        {
            dimensions[i] = bits.Read(3) + 1;
            int subclasses = bits.Read(2);
            if (subclasses > 0) Require(bits.Read(8) < books);
            for (int j = 0; j < (1 << subclasses); j++) Require(bits.Read(8) - 1 < books);
        }
        bits.Skip(2);
        int width = bits.Read(4);
        foreach (int p in partitions) bits.Skip(width * dimensions[p]);
    }

    private static void ReadResidue(ref Bits bits, int books)
    {
        Require(bits.Read(16) <= 2);
        bits.Skip(72);
        int classes = bits.Read(6) + 1;
        Require(bits.Read(8) < books);
        int references = 0;
        for (int i = 0; i < classes; i++)
        {
            int cascade = bits.Read(3);
            if (bits.Read(1) != 0) cascade |= bits.Read(5) << 3;
            references += BitOperations.PopCount((uint)cascade);
        }
        for (int i = 0; i < references; i++) Require(bits.Read(8) < books);
    }

    private static void ReadMappingsAndModes(ref Bits bits, int channels, int floors, int residues)
    {
        int mappings = bits.Read(6) + 1;
        for (int i = 0; i < mappings; i++)
        {
            Require(bits.Read(16) == 0);
            int submaps = bits.Read(1) == 0 ? 1 : bits.Read(4) + 1;
            if (bits.Read(1) != 0)
            {
                int steps = bits.Read(8) + 1, width = Width(channels - 1);
                for (int j = 0; j < steps; j++)
                {
                    int magnitude = bits.Read(width), angle = bits.Read(width);
                    Require(magnitude != angle && magnitude < channels && angle < channels);
                }
            }
            Require(bits.Read(2) == 0);
            if (submaps > 1) for (int j = 0; j < channels; j++) Require(bits.Read(4) < submaps);
            for (int j = 0; j < submaps; j++)
            {
                bits.Skip(8);
                Require(bits.Read(8) < floors && bits.Read(8) < residues);
            }
        }
        int modes = bits.Read(6) + 1;
        for (int i = 0; i < modes; i++)
        {
            bits.Skip(1);
            Require(bits.Read(16) == 0 && bits.Read(16) == 0 && bits.Read(8) < mappings);
        }
        Require(bits.Read(1) == 1 && bits.EndsWithZeroPadding());
    }

    private static int Width(int value) => 32 - BitOperations.LeadingZeroCount((uint)value);
    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException();
    }

    private ref struct Bits
    {
        readonly ReadOnlySpan<byte> packet;
        int position;

        public Bits(ReadOnlySpan<byte> packet, int start)
        {
            this.packet = packet;
            position = start;
        }
        public bool EndsWithZeroPadding() => ((position + 7) >> 3) == packet.Length && Read(-position & 7) == 0;

        public void Skip(long count)
        {
            Require(count <= packet.Length * 8 - position);
            position += (int)count;
        }
        public int Read(int width)
        {
            int at = position, value = 0;
            Skip(width);
            for (int i = 0; i < width; i++, at++) value |= ((packet[at >> 3] >> (at & 7)) & 1) << i;
            return value;
        }
    }
}
