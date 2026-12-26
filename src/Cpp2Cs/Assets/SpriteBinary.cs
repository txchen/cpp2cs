using System.Buffers.Binary;

namespace Cpp2Cs.Assets;

internal sealed class SpriteReader(ReadOnlyMemory<byte> data, bool big = false)
{
    public int Position { get; private set; }
    public int Left => data.Length - Position;
    public ReadOnlyMemory<byte> Take(int count)
    {
        if ((uint)count > Left) throw new InvalidDataException("Invalid sprite data range.");
        var result = data.Slice(Position, count);
        Position += count;
        return result;
    }
    public void Align(int size = 4) => Take(-Position & (size - 1));
    public byte Byte() => Take(1).Span[0];
    public int Short() => BinaryPrimitives.ReadUInt16BigEndian(Take(2).Span);
    public int Int() => big ? BinaryPrimitives.ReadInt32BigEndian(Take(4).Span) : BinaryPrimitives.ReadInt32LittleEndian(Take(4).Span);
    public long Long() => big ? BinaryPrimitives.ReadInt64BigEndian(Take(8).Span) : BinaryPrimitives.ReadInt64LittleEndian(Take(8).Span);
    public int Count(int stride)
    {
        int count = Int();
        if ((uint)count > Left / stride) throw new InvalidDataException("Invalid sprite array length.");
        return count;
    }
    public void Array(int stride) => Take(Count(stride) * stride);
    public void String() { Array(1); Align(); }
    public void Terminated() { int end = data.Span[Position..].IndexOf((byte)0); if (end < 0) throw new InvalidDataException("Missing string terminator."); Take(end + 1); }
    public string TerminatedString() { int end = data.Span[Position..].IndexOf((byte)0); if (end < 0) throw new InvalidDataException("Missing string terminator."); string s = System.Text.Encoding.UTF8.GetString(Take(end).Span); Take(1); return s; }
    public float[] Values(int count)
    {
        var values = new float[count];
        for (int i = 0; i < count; i++)
        {
            values[i] = BitConverter.Int32BitsToSingle(Int());
            if (!float.IsFinite(values[i])) throw new InvalidDataException("Invalid sprite coordinate.");
        }
        return values;
    }
}

internal readonly record struct SerializedFile(long Length, Func<long, int, byte[]> Slice)
{
    public SerializedFile(Stream stream) : this(stream.Length, (offset, count) => SpriteBinary.Slice(stream, offset, count)) { }
}

internal static class SpriteBinary
{
    internal const int MaxSlice = 512 * 1024 * 1024;

    internal static byte[] Slice(Stream file, long offset, int count)
    {
        if (offset < 0 || offset > file.Length || (uint)count > MaxSlice || count > file.Length - offset) throw new InvalidDataException("Invalid sprite file range.");
        file.Position = offset;
        byte[] bytes = new byte[count]; file.ReadExactly(bytes); return bytes;
    }

    public static void Read(SerializedFile file, Action<(string, long), float[]> add)
    {
        if (file.Length < 48) return;
        var bytes = file.Slice(0, 48);
        if (BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(8)) != 22) return;
        var header = new SpriteReader(bytes, true);
        header.Take(16);
        bool big = header.Byte() != 0;
        header.Take(3);
        int metadata = header.Int();
        if (header.Long() != file.Length) throw new InvalidDataException("Invalid serialized file size.");
        long start = header.Long();
        header.Take(8);
        if (start < 48 || start > file.Length || metadata < 0 || metadata > start - 48) throw new InvalidDataException("Invalid object data offset.");
        var r = new SpriteReader(file.Slice(48, metadata), big);
        r.Terminated(); r.Take(4);
        bool tree = r.Byte() != 0;
        var classes = new int[r.Count(23)];
        for (int i = 0; i < classes.Length; i++)
        {
            classes[i] = r.Int(); r.Take(classes[i] == 114 ? 35 : 19);
            if (!tree) continue;
            int nodes = r.Count(32), strings = r.Int();
            r.Take(nodes * 32); r.Take(strings); r.Array(4);
        }
        int objects = r.Count(24);
        for (int i = 0; i < objects; i++)
        {
            r.Align(); r.Take(8);
            long relative = r.Long(); int size = r.Int(), type = r.Int();
            if ((uint)type >= classes.Length || classes[type] != 213) continue;
            if (relative < 0 || relative > file.Length - start || size < 0 || size > file.Length - start - relative) continue;
            try { ReadSprite(new(file.Slice(start + relative, size), big), big, add); }
            catch (InvalidDataException) { continue; }
        }
    }

    private static void ReadSprite(SpriteReader r, bool big, Action<(string, long), float[]> add)
    {
        r.String(); var shape = r.Values(10); r.Take(4); var pivot = r.Values(2);
        r.Take(5); r.Align();
        var guid = r.Take(16).ToArray();
        if (big)
            for (int i = 0; i < 16; i += 4) guid.AsSpan(i, 4).Reverse();
        for (int i = 0; i < guid.Length; i++) guid[i] = (byte)((guid[i] >> 4) | (guid[i] << 4));
        var key = (Convert.ToHexStringLower(guid), r.Long());
        int tags = r.Count(4);
        for (int i = 0; i < tags; i++) r.String();
        r.Take(36);
        int secondary = r.Count(16);
        for (int i = 0; i < secondary; i++) { r.Take(12); r.String(); }
        r.Array(48); r.Array(1); r.Align(); r.Take(4); r.Array(4); r.Array(1); r.Align(); r.Array(64); r.Take(16);
        add(key, [.. shape, .. pivot, .. r.Values(2)]);
    }
}
