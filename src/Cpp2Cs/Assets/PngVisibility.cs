using System.Buffers.Binary;
using System.IO.Compression;

namespace Cpp2Cs.Assets;

static partial class ImageCodecs
{
    const byte SpriteAlphaThreshold = 8;

    // The mask uses Unity's bottom-left origin.
    internal static byte[]? ReadPngVisibility(string path, int width, int height, int depth, int color)
    {
        int channels = color switch { 0 or 3 => 1, 2 => 3, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0 || depth is not (1 or 2 or 4 or 8 or 16) || depth < 8 && channels != 1 ||
            color == 3 && depth == 16 || width is <= 0 or > MaxDimension || height is <= 0 or > MaxDimension)
            return null;

        using var file = File.OpenRead(path);
        if (file.Length is < 45 or > 512 * 1024 * 1024) return null;
        Span<byte> header = stackalloc byte[33];
        file.ReadExactly(header);
        if (header[26] != 0 || header[27] != 0 || header[28] > 1) return null;
        using var compressed = new MemoryStream();
        byte[] transparency = [];
        int maskSize = (width * height + 7) / 8;
        Span<byte> chunk = stackalloc byte[8];
        while (true)
        {
            file.ReadExactly(chunk);
            int size = BinaryPrimitives.ReadInt32BigEndian(chunk);
            if (size < 0 || size > file.Length - file.Position - 4) return null;
            var type = chunk[4..];
            if (type.SequenceEqual("IEND"u8)) break;
            if (type.SequenceEqual("IDAT"u8))
            {
                if (color is 0 or 2 or 3 && transparency.Length == 0)
                {
                    byte[] opaque = new byte[maskSize];
                    Array.Fill(opaque, byte.MaxValue);
                    return opaque;
                }
                int start = (int)compressed.Length;
                compressed.SetLength(start + size);
                file.ReadExactly(compressed.GetBuffer().AsSpan(start, size));
            }
            else if (type.SequenceEqual("tRNS"u8))
            {
                if (size > 256) return null;
                transparency = new byte[size];
                file.ReadExactly(transparency);
            }
            else file.Position += size;
            file.Position += 4;
        }

        if (compressed.Length == 0) return null;
        byte[] mask = new byte[maskSize];
        void MarkVisible(int index) => mask[index / 8] |= (byte)(1 << (index % 8));
        if (color is 0 or 2 && transparency.Length != channels * 2) return null;

        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        if (header[28] == 0) ReadRows(0, 0, 1, 1);
        else
        {
            // Adam7 resets the previous scanline at the start of each pass.
            ReadRows(0, 0, 8, 8);
            ReadRows(4, 0, 8, 8);
            ReadRows(0, 4, 4, 8);
            ReadRows(2, 0, 4, 4);
            ReadRows(0, 2, 2, 4);
            ReadRows(1, 0, 2, 2);
            ReadRows(0, 1, 1, 2);
        }
        return mask;

        void ReadRows(int left, int top, int dx, int dy)
        {
            if (left >= width || top >= height) return;
            int count = (width - left + dx - 1) / dx;
            int stride = (channels * depth + 7) / 8;
            int bytes = (count * channels * depth + 7) / 8;
            byte[] previous = new byte[bytes], row = new byte[bytes];
            // PNG filters predict each byte from the same channel. Skip color bytes for alpha images.
            int step = color is 4 or 6 && depth == 8 ? stride : 1;
            for (int y = top; y < height; y += dy)
            {
                int filter = zlib.ReadByte();
                zlib.ReadExactly(row);
                if (filter is < 0 or > 4) throw new InvalidDataException("Invalid PNG row filter.");
                if (filter != 0)
                    for (int i = step - 1; i < bytes; i += step)
                    {
                        int a = i >= stride ? row[i - stride] : 0;
                        int b = previous[i];
                        int c = i >= stride ? previous[i - stride] : 0;
                        int prediction = filter switch { 1 => a, 2 => b, 3 => (a + b) / 2, _ => Paeth(a, b, c) };
                        row[i] = (byte)(row[i] + prediction);
                    }
                int target = (height - 1 - y) * width + left;
                for (int x = 0; x < count; x++, target += dx)
                {
                    int end = (x + 1) * stride;
                    if (color is 4 or 6)
                    {
                        bool visible = depth == 8 ? row[end - 1] > SpriteAlphaThreshold :
                            BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(end - 2)) > SpriteAlphaThreshold * 257;
                        if (visible) MarkVisible(target);
                    }
                    else if (depth < 8 || color == 3)
                    {
                        int bit = x * depth;
                        int sample = (row[bit / 8] >> (8 - depth - bit % 8)) & ((1 << depth) - 1);
                        bool clear = color == 3 ? sample < transparency.Length && transparency[sample] <= SpriteAlphaThreshold :
                            sample == BinaryPrimitives.ReadUInt16BigEndian(transparency);
                        if (!clear) MarkVisible(target);
                    }
                    else
                        for (int k = 0; k < channels; k++)
                        {
                            int start = x * stride + k * (depth / 8);
                            int sample = depth == 8 ? row[start] : BinaryPrimitives.ReadUInt16BigEndian(row.AsSpan(start));
                            if (sample != BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2 * k))) MarkVisible(target);
                        }
                }
                (previous, row) = (row, previous);
            }
        }
    }

    static int Paeth(int left, int above, int diagonal)
    {
        int a = Math.Abs(above - diagonal), b = Math.Abs(left - diagonal);
        int c = Math.Abs(left + above - 2 * diagonal);
        return a <= b && a <= c ? left : b <= c ? above : diagonal;
    }
}
