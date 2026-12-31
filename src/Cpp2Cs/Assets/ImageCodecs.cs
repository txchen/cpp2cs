using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Cpp2Cs.Assets;

static partial class ImageCodecs
{
    internal const int MaxDimension = 16384;

    static readonly uint[] CrcTable = BuildCrcTable();

    static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    static uint Crc32(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        uint c = 0xFFFFFFFFu;
        foreach (byte x in a) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        foreach (byte x in b) c = CrcTable[(c ^ x) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    static readonly byte[] PngSignature = [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool TryReadPngBitDepth(string path, out int width, out int height, out byte bitDepth, out byte colorType)
    {
        width = height = 0;
        bitDepth = colorType = 0;
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[26];
            if (stream.Read(header) < 26) return false;
            if (!header[..8].SequenceEqual(PngSignature)) return false;
            if (BinaryPrimitives.ReadUInt32BigEndian(header[8..]) != 13 || !header[12..16].SequenceEqual("IHDR"u8))
                return false;
            width = BinaryPrimitives.ReadInt32BigEndian(header[16..]);
            height = BinaryPrimitives.ReadInt32BigEndian(header[20..]);
            bitDepth = header[24];
            colorType = header[25];
            return width > 0 && height > 0;
        }
        catch (IOException) { return false; }
    }

    public static bool CanEncodePng(int width, int height, int payloadLength, bool alpha8) =>
        width > 0 && width <= MaxDimension &&
        height > 0 && height <= MaxDimension &&
        (long)width * height * (alpha8 ? 1 : 4) <= payloadLength;

    public static byte[] EncodePng(int width, int height, ReadOnlySpan<byte> pixels, bool alpha8)
    {
        ValidateDimensions(width, height);
        int expected = checked(width * height * (alpha8 ? 1 : 4));
        if (pixels.Length < expected) throw new InvalidDataException("Image payload is smaller than expected.");

        int stride = checked(width * 4);
        byte[] raw = new byte[checked(height * (stride + 1))];
        for (int y = 0; y < height; y++)
        {
            // Unity Texture2D rows are bottom-to-top; flip vertically for standard top-down PNG.
            int srcY = height - 1 - y;
            int dstRow = y * (stride + 1);
            raw[dstRow] = 0; // filter None
            if (alpha8)
            {
                int srcRow = srcY * width;
                for (int x = 0; x < width; x++)
                {
                    int dst = dstRow + 1 + x * 4;
                    raw[dst] = 255;
                    raw[dst + 1] = 255;
                    raw[dst + 2] = 255;
                    raw[dst + 3] = pixels[srcRow + x];
                }
            }
            else
            {
                pixels.Slice(srcY * stride, stride).CopyTo(raw.AsSpan(dstRow + 1, stride));
            }
        }

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                zlib.Write(raw, 0, raw.Length);
            compressed = ms.ToArray();
        }

        using var output = new MemoryStream();
        output.Write(PngSignature);
        Span<byte> ihdr = stackalloc byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr[0..], width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr[4..], height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        ihdr[10] = 0;
        ihdr[11] = 0;
        ihdr[12] = 0;
        WriteChunk(output, "IHDR"u8, ihdr);
        WriteChunk(output, "IDAT"u8, compressed);
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    internal static void WriteChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);
        BinaryPrimitives.WriteUInt32BigEndian(len, Crc32(type, data));
        output.Write(len);
    }

    public static void WriteRgbHalfExr(string path, ReadOnlySpan<byte> rgbHalfPixels, int width, int height)
    {
        ValidateDimensions(width, height);
        int rowBytes = checked(width * 6);
        int totalBytes = checked(rowBytes * height);
        if (rgbHalfPixels.Length != totalBytes)
            throw new InvalidDataException("RGB half-float buffer size does not match image dimensions.");

        using var header = new MemoryStream();
        Span<byte> buf8 = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(buf8[0..], 20000630u); // OpenEXR magic
        BinaryPrimitives.WriteUInt32LittleEndian(buf8[4..], 2u);        // Version 2, scanline
        header.Write(buf8);

        void Attr(string name, string kind, ReadOnlySpan<byte> data)
        {
            header.Write(Encoding.ASCII.GetBytes(name));
            header.WriteByte(0);
            header.Write(Encoding.ASCII.GetBytes(kind));
            header.WriteByte(0);
            Span<byte> len = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)data.Length);
            header.Write(len);
            header.Write(data);
        }

        using (var channels = new MemoryStream())
        {
            Span<byte> chInfo = stackalloc byte[16];
            foreach (byte c in new[] { (byte)'B', (byte)'G', (byte)'R' })
            {
                channels.WriteByte(c);
                channels.WriteByte(0);
                chInfo.Clear();
                BinaryPrimitives.WriteInt32LittleEndian(chInfo[0..], 1);  // HALF
                BinaryPrimitives.WriteInt32LittleEndian(chInfo[8..], 1);  // xSampling
                BinaryPrimitives.WriteInt32LittleEndian(chInfo[12..], 1); // ySampling
                channels.Write(chInfo);
            }
            channels.WriteByte(0);
            Attr("channels", "chlist", channels.ToArray());
        }

        Attr("compression", "compression", [0]); // NO_COMPRESSION
        Span<byte> window = stackalloc byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(window[0..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(window[4..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(window[8..], width - 1);
        BinaryPrimitives.WriteInt32LittleEndian(window[12..], height - 1);
        Attr("dataWindow", "box2i", window);
        Attr("displayWindow", "box2i", window);
        Attr("lineOrder", "lineOrder", [0]); // INCREASING_Y
        Span<byte> one = stackalloc byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(one, 1.0f);
        Attr("pixelAspectRatio", "float", one);
        Span<byte> center = stackalloc byte[8];
        Attr("screenWindowCenter", "v2f", center);
        Attr("screenWindowWidth", "float", one);
        header.WriteByte(0); // end of header

        byte[] headerBytes = header.ToArray();
        ulong firstOffset = checked((ulong)headerBytes.Length + (ulong)height * 8UL);
        ulong scanlineSize = checked((ulong)rowBytes + 8UL);

        using var file = File.Create(path);
        file.Write(headerBytes);
        for (int y = 0; y < height; y++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buf8, checked(firstOffset + (ulong)y * scanlineSize));
            file.Write(buf8);
        }

        byte[] plane = new byte[width * 2];
        for (int y = 0; y < height; y++)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buf8[0..], y);
            BinaryPrimitives.WriteInt32LittleEndian(buf8[4..], rowBytes);
            file.Write(buf8);
            var row = rgbHalfPixels.Slice(y * rowBytes, rowBytes);
            // Channel order in header: B (offset 4), G (offset 2), R (offset 0)
            foreach (int chOffset in new[] { 4, 2, 0 })
            {
                for (int x = 0; x < width; x++)
                {
                    plane[x * 2] = row[x * 6 + chOffset];
                    plane[x * 2 + 1] = row[x * 6 + chOffset + 1];
                }
                file.Write(plane);
            }
        }
    }

    public static byte[] DecodeHdrToRgbHalf(int textureFormat, int width, int height, int imageCount, ReadOnlySpan<byte> payload, int mipCount = 1)
    {
        if (textureFormat is not (17 or 20 or 24))
            throw new InvalidDataException($"Unsupported HDR texture format {textureFormat}.");
        ValidateDimensions(width, height);
        if (imageCount < 1 || imageCount > 6) throw new InvalidDataException("Invalid HDR image face count.");
        if (mipCount < 1 || mipCount > 16) throw new InvalidDataException("Invalid HDR mip count.");
        int totalHeight = checked(height * imageCount);
        ValidateDimensions(width, totalHeight);

        long faceStride = 0;
        for (int mip = 0; mip < mipCount; mip++)
        {
            long mw = Math.Max(1L, (long)width >> mip);
            long mh = Math.Max(1L, (long)height >> mip);
            long mipBytes = textureFormat switch
            {
                17 => checked(mw * mh * 8L),
                20 => checked(mw * mh * 16L),
                24 => checked(((mw + 3L) / 4L) * ((mh + 3L) / 4L) * 16L),
                _ => throw new InvalidDataException($"Unsupported HDR texture format {textureFormat}.")
            };
            faceStride = checked(faceStride + mipBytes);
        }
        long requiredInput = checked(faceStride * imageCount);
        if (payload.Length < requiredInput)
            throw new InvalidDataException("Truncated HDR texture payload.");

        long outputLength = checked((long)width * totalHeight * 6L);
        if (outputLength > SpriteBinary.MaxSlice)
            throw new InvalidDataException("Decoded HDR texture exceeds maximum buffer size.");

        byte[] output = new byte[(int)outputLength];

        if (textureFormat == 17) // RGBAHalf (8 bytes/pixel)
        {
            for (int face = 0; face < imageCount; face++)
            {
                int srcFace = checked((int)(face * faceStride));
                for (int y = 0; y < height; y++)
                {
                    int dstY = face * height + y;
                    for (int x = 0; x < width; x++)
                    {
                        int s = srcFace + (y * width + x) * 8;
                        int d = (dstY * width + x) * 6;
                        payload.Slice(s, 6).CopyTo(output.AsSpan(d, 6));
                    }
                }
            }
            return output;
        }

        if (textureFormat == 20) // RGBAFloat (16 bytes/pixel)
        {
            for (int face = 0; face < imageCount; face++)
            {
                int srcFace = checked((int)(face * faceStride));
                for (int y = 0; y < height; y++)
                {
                    int dstY = face * height + y;
                    for (int x = 0; x < width; x++)
                    {
                        int s = srcFace + (y * width + x) * 16;
                        int d = (dstY * width + x) * 6;
                        for (int c = 0; c < 3; c++)
                        {
                            float v = BinaryPrimitives.ReadSingleLittleEndian(payload.Slice(s + c * 4, 4));
                            BinaryPrimitives.WriteHalfLittleEndian(output.AsSpan(d + c * 2, 2), (Half)v);
                        }
                    }
                }
            }
            return output;
        }

        // BC6H unsigned (Unity TextureFormat.BC6H)
        int blocksX = (width + 3) / 4;
        int blocksY = (height + 3) / 4;
        Span<ushort> blockRgb = stackalloc ushort[16 * 3];
        for (int face = 0; face < imageCount; face++)
        {
            int srcFace = checked((int)(face * faceStride));
            for (int by = 0; by < blocksY; by++)
            {
                for (int bx = 0; bx < blocksX; bx++)
                {
                    DecodeBc6hBlock(payload.Slice(srcFace + (by * blocksX + bx) * 16, 16), signed: false, blockRgb);
                    for (int py = 0; py < 4; py++)
                    {
                        int y = by * 4 + py;
                        if (y >= height) continue;
                        int dstY = face * height + y;
                        for (int px = 0; px < 4; px++)
                        {
                            int x = bx * 4 + px;
                            if (x >= width) continue;
                            int bi = (py * 4 + px) * 3;
                            int d = (dstY * width + x) * 6;
                            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(d, 2), blockRgb[bi]);
                            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(d + 2, 2), blockRgb[bi + 1]);
                            BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(d + 4, 2), blockRgb[bi + 2]);
                        }
                    }
                }
            }
        }
        return output;
    }

    static void ValidateDimensions(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            throw new InvalidDataException($"Invalid image dimensions {width}x{height}.");
    }

    // Pure C# BC6H block decoder per Khronos Data Format Specification (BPTC / BC6H).
    static readonly byte[] Bc6hWeights3 = [0, 9, 18, 27, 37, 46, 55, 64];
    static readonly byte[] Bc6hWeights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    static readonly byte[] Bc6hAnchor2 =
    [
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15,
        15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2
    ];

    static readonly ushort[] Bc6hPartitions2 =
    [
        0xCCCC, 0x8888, 0xEEEE, 0xECC8, 0xC880, 0xFEEC, 0xFEC8, 0xEC80,
        0xC800, 0xFFEC, 0xFE80, 0xE800, 0xFFE8, 0xFF00, 0xFFF0, 0xF000,
        0xF710, 0x008E, 0x7100, 0x08CE, 0x008C, 0x7310, 0x3100, 0x8CCE,
        0x088C, 0x3110, 0x6666, 0x366C, 0x17E8, 0x0FF0, 0x718E, 0x399C
    ];

    public static void DecodeBc6hBlock(ReadOnlySpan<byte> block, bool signed, Span<ushort> outputRgb)
    {
        ulong lo = BinaryPrimitives.ReadUInt64LittleEndian(block);
        ulong hi = BinaryPrimitives.ReadUInt64LittleEndian(block[8..]);
        int Bits(int pos, int count)
        {
            if (count == 0) return 0;
            uint mask = (1u << count) - 1u;
            if (pos + count <= 64) return (int)((lo >> pos) & mask);
            if (pos >= 64) return (int)((hi >> (pos - 64)) & mask);
            int lowCount = 64 - pos;
            ulong combined = (lo >> pos) | (hi << lowCount);
            return (int)(combined & mask);
        }
        static int SignExtend(int value, int bits)
        {
            int shift = 32 - bits;
            return (value << shift) >> shift;
        }
        static int ReverseBits(int v, int count)
        {
            int r = 0;
            for (int i = 0; i < count; i++) r = (r << 1) | ((v >> i) & 1);
            return r;
        }

        int mode2 = Bits(0, 2);
        int mode5 = Bits(0, 5);
        bool twoSubset;
        bool transformed;
        int epBits;
        int drBits = 0, dgBits = 0, dbBits = 0;
        int r0, g0, b0, r1, g1, b1, r2 = 0, g2 = 0, b2 = 0, r3 = 0, g3 = 0, b3 = 0;
        int partition = 0;
        int bitPos;

        if (mode2 == 0) // Mode 0: 2 subsets, 10-bit endpoints, 5-bit deltas
        {
            twoSubset = true; transformed = true; epBits = 10; drBits = dgBits = dbBits = 5;
            r0 = Bits(5, 10); g0 = Bits(15, 10); b0 = Bits(25, 10);
            r1 = Bits(35, 5); g1 = Bits(45, 5); b1 = Bits(55, 5);
            r2 = Bits(65, 5); g2 = Bits(41, 4) | (Bits(2, 1) << 4); b2 = Bits(61, 4) | (Bits(3, 1) << 4);
            r3 = Bits(71, 5); g3 = Bits(51, 4) | (Bits(40, 1) << 4); b3 = Bits(50, 1) | (Bits(60, 1) << 1) | (Bits(70, 1) << 2) | (Bits(76, 1) << 3) | (Bits(4, 1) << 4);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode2 == 1) // Mode 1: 2 subsets, 7-bit endpoints, 6-bit deltas
        {
            twoSubset = true; transformed = true; epBits = 7; drBits = dgBits = dbBits = 6;
            r0 = Bits(5, 7); g0 = Bits(15, 7); b0 = Bits(25, 7);
            r1 = Bits(35, 6); g1 = Bits(45, 6); b1 = Bits(55, 6);
            r2 = Bits(65, 6); g2 = Bits(41, 4) | (Bits(24, 1) << 4) | (Bits(2, 1) << 5);
            b2 = Bits(61, 4) | (Bits(14, 1) << 4) | (Bits(22, 1) << 5);
            r3 = Bits(71, 6); g3 = Bits(51, 4) | (Bits(3, 2) << 4);
            b3 = Bits(12, 2) | (Bits(23, 1) << 2) | (Bits(32, 1) << 3) | (Bits(34, 1) << 4) | (Bits(33, 1) << 5);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 2) // Mode 2: 2 subsets, 11-bit endpoints, (5,4,4) deltas
        {
            twoSubset = true; transformed = true; epBits = 11; drBits = 5; dgBits = 4; dbBits = 4;
            r0 = Bits(5, 10) | (Bits(40, 1) << 10); g0 = Bits(15, 10) | (Bits(49, 1) << 10); b0 = Bits(25, 10) | (Bits(59, 1) << 10);
            r1 = Bits(35, 5); g1 = Bits(45, 4); b1 = Bits(55, 4);
            r2 = Bits(65, 5); g2 = Bits(41, 4); b2 = Bits(61, 4);
            r3 = Bits(71, 5); g3 = Bits(51, 4); b3 = Bits(50, 1) | (Bits(60, 1) << 1) | (Bits(70, 1) << 2) | (Bits(76, 1) << 3);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 6) // Mode 3: 2 subsets, 11-bit endpoints, (4,5,4) deltas
        {
            twoSubset = true; transformed = true; epBits = 11; drBits = 4; dgBits = 5; dbBits = 4;
            r0 = Bits(5, 10) | (Bits(39, 1) << 10); g0 = Bits(15, 10) | (Bits(50, 1) << 10); b0 = Bits(25, 10) | (Bits(59, 1) << 10);
            r1 = Bits(35, 4); g1 = Bits(45, 5); b1 = Bits(55, 4);
            r2 = Bits(65, 4); g2 = Bits(41, 4) | (Bits(75, 1) << 4); b2 = Bits(61, 4);
            r3 = Bits(71, 4); g3 = Bits(51, 4) | (Bits(40, 1) << 4); b3 = Bits(69, 1) | (Bits(60, 1) << 1) | (Bits(70, 1) << 2) | (Bits(76, 1) << 3);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 10) // Mode 4: 2 subsets, 11-bit endpoints, (4,4,5) deltas
        {
            twoSubset = true; transformed = true; epBits = 11; drBits = 4; dgBits = 4; dbBits = 5;
            r0 = Bits(5, 10) | (Bits(39, 1) << 10); g0 = Bits(15, 10) | (Bits(49, 1) << 10); b0 = Bits(25, 10) | (Bits(60, 1) << 10);
            r1 = Bits(35, 4); g1 = Bits(45, 4); b1 = Bits(55, 5);
            r2 = Bits(65, 4); g2 = Bits(41, 4); b2 = Bits(61, 4) | (Bits(40, 1) << 4);
            r3 = Bits(71, 4); g3 = Bits(51, 4); b3 = Bits(50, 1) | (Bits(69, 1) << 1) | (Bits(70, 1) << 2) | (Bits(76, 1) << 3) | (Bits(75, 1) << 4);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 14) // Mode 5: 2 subsets, 9-bit endpoints, (5,5,5) deltas
        {
            twoSubset = true; transformed = true; epBits = 9; drBits = dgBits = dbBits = 5;
            r0 = Bits(5, 9); g0 = Bits(15, 9); b0 = Bits(25, 9);
            r1 = Bits(35, 5); g1 = Bits(45, 5); b1 = Bits(55, 5);
            r2 = Bits(65, 5); g2 = Bits(41, 4) | (Bits(24, 1) << 4); b2 = Bits(61, 4) | (Bits(14, 1) << 4);
            r3 = Bits(71, 5); g3 = Bits(51, 4) | (Bits(40, 1) << 4); b3 = Bits(50, 1) | (Bits(60, 1) << 1) | (Bits(70, 1) << 2) | (Bits(76, 1) << 3) | (Bits(34, 1) << 4);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 18) // Mode 6: 2 subsets, 8-bit endpoints, (6,5,5) deltas
        {
            twoSubset = true; transformed = true; epBits = 8; drBits = 6; dgBits = 5; dbBits = 5;
            r0 = Bits(5, 8); g0 = Bits(15, 8); b0 = Bits(25, 8);
            r1 = Bits(35, 6); g1 = Bits(45, 5); b1 = Bits(55, 5);
            r2 = Bits(65, 6); g2 = Bits(41, 4) | (Bits(24, 1) << 4); b2 = Bits(61, 4) | (Bits(14, 1) << 4);
            r3 = Bits(71, 6); g3 = Bits(51, 4) | (Bits(13, 1) << 4); b3 = Bits(50, 1) | (Bits(60, 1) << 1) | (Bits(23, 1) << 2) | (Bits(33, 1) << 3) | (Bits(34, 1) << 4);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 22) // Mode 7: 2 subsets, 8-bit endpoints, (5,6,5) deltas
        {
            twoSubset = true; transformed = true; epBits = 8; drBits = 5; dgBits = 6; dbBits = 5;
            r0 = Bits(5, 8); g0 = Bits(15, 8); b0 = Bits(25, 8);
            r1 = Bits(35, 5); g1 = Bits(45, 6); b1 = Bits(55, 5);
            r2 = Bits(65, 5); g2 = Bits(41, 4) | (Bits(24, 1) << 4) | (Bits(23, 1) << 5); b2 = Bits(61, 4) | (Bits(14, 1) << 4);
            r3 = Bits(71, 5); g3 = Bits(51, 4) | (Bits(40, 1) << 4) | (Bits(33, 1) << 5); b3 = Bits(13, 1) | (Bits(60, 1) << 1) | (Bits(70, 1) << 2) | (Bits(76, 1) << 3) | (Bits(34, 1) << 4);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 26) // Mode 8: 2 subsets, 8-bit endpoints, (5,5,6) deltas
        {
            twoSubset = true; transformed = true; epBits = 8; drBits = 5; dgBits = 5; dbBits = 6;
            r0 = Bits(5, 8); g0 = Bits(15, 8); b0 = Bits(25, 8);
            r1 = Bits(35, 5); g1 = Bits(45, 5); b1 = Bits(55, 6);
            r2 = Bits(65, 5); g2 = Bits(41, 4) | (Bits(24, 1) << 4); b2 = Bits(61, 4) | (Bits(14, 1) << 4) | (Bits(23, 1) << 5);
            r3 = Bits(71, 5); g3 = Bits(51, 4) | (Bits(40, 1) << 4); b3 = Bits(50, 1) | (Bits(13, 1) << 1) | (Bits(70, 1) << 2) | (Bits(76, 1) << 3) | (Bits(34, 1) << 4) | (Bits(33, 1) << 5);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 30) // Mode 9: 2 subsets, 6-bit endpoints, untransformed
        {
            twoSubset = true; transformed = false; epBits = 6;
            r0 = Bits(5, 6); g0 = Bits(15, 6); b0 = Bits(25, 6);
            r1 = Bits(35, 6); g1 = Bits(45, 6); b1 = Bits(55, 6);
            r2 = Bits(65, 6); g2 = Bits(41, 4) | (Bits(24, 1) << 4) | (Bits(21, 1) << 5);
            b2 = Bits(61, 4) | (Bits(14, 1) << 4) | (Bits(22, 1) << 5);
            r3 = Bits(71, 6); g3 = Bits(51, 4) | (Bits(11, 1) << 4) | (Bits(31, 1) << 5);
            b3 = Bits(12, 2) | (Bits(23, 1) << 2) | (Bits(32, 1) << 3) | (Bits(34, 1) << 4) | (Bits(33, 1) << 5);
            partition = Bits(77, 5); bitPos = 82;
        }
        else if (mode5 == 3) // Mode 10: 1 subset, 10-bit endpoints, untransformed
        {
            twoSubset = false; transformed = false; epBits = 10;
            r0 = Bits(5, 10); g0 = Bits(15, 10); b0 = Bits(25, 10);
            r1 = Bits(35, 10); g1 = Bits(45, 10); b1 = Bits(55, 10);
            bitPos = 65;
        }
        else if (mode5 == 7) // Mode 11: 1 subset, 11-bit endpoints, 9-bit deltas
        {
            twoSubset = false; transformed = true; epBits = 11; drBits = dgBits = dbBits = 9;
            r0 = Bits(5, 10) | (Bits(44, 1) << 10); g0 = Bits(15, 10) | (Bits(54, 1) << 10); b0 = Bits(25, 10) | (Bits(64, 1) << 10);
            r1 = Bits(35, 9); g1 = Bits(45, 9); b1 = Bits(55, 9);
            bitPos = 65;
        }
        else if (mode5 == 11) // Mode 12: 1 subset, 12-bit endpoints, 8-bit deltas
        {
            twoSubset = false; transformed = true; epBits = 12; drBits = dgBits = dbBits = 8;
            r0 = Bits(5, 10) | (ReverseBits(Bits(43, 2), 2) << 10);
            g0 = Bits(15, 10) | (ReverseBits(Bits(53, 2), 2) << 10);
            b0 = Bits(25, 10) | (ReverseBits(Bits(63, 2), 2) << 10);
            r1 = Bits(35, 8); g1 = Bits(45, 8); b1 = Bits(55, 8);
            bitPos = 65;
        }
        else if (mode5 == 15) // Mode 13: 1 subset, 16-bit endpoints, 4-bit deltas
        {
            twoSubset = false; transformed = true; epBits = 16; drBits = dgBits = dbBits = 4;
            r0 = Bits(5, 10) | (ReverseBits(Bits(39, 6), 6) << 10);
            g0 = Bits(15, 10) | (ReverseBits(Bits(49, 6), 6) << 10);
            b0 = Bits(25, 10) | (ReverseBits(Bits(59, 6), 6) << 10);
            r1 = Bits(35, 4); g1 = Bits(45, 4); b1 = Bits(55, 4);
            bitPos = 65;
        }
        else
        {
            // Reserved mode: spec requires all zeros
            outputRgb.Clear();
            return;
        }

        if (signed)
        {
            r0 = SignExtend(r0, epBits); g0 = SignExtend(g0, epBits); b0 = SignExtend(b0, epBits);
        }
        if (transformed)
        {
            int mask = (1 << epBits) - 1;
            r1 = (r0 + SignExtend(r1, drBits)) & mask;
            g1 = (g0 + SignExtend(g1, dgBits)) & mask;
            b1 = (b0 + SignExtend(b1, dbBits)) & mask;
            if (signed) { r1 = SignExtend(r1, epBits); g1 = SignExtend(g1, epBits); b1 = SignExtend(b1, epBits); }
            if (twoSubset)
            {
                r2 = (r0 + SignExtend(r2, drBits)) & mask;
                g2 = (g0 + SignExtend(g2, dgBits)) & mask;
                b2 = (b0 + SignExtend(b2, dbBits)) & mask;
                r3 = (r0 + SignExtend(r3, drBits)) & mask;
                g3 = (g0 + SignExtend(g3, dgBits)) & mask;
                b3 = (b0 + SignExtend(b3, dbBits)) & mask;
                if (signed)
                {
                    r2 = SignExtend(r2, epBits); g2 = SignExtend(g2, epBits); b2 = SignExtend(b2, epBits);
                    r3 = SignExtend(r3, epBits); g3 = SignExtend(g3, epBits); b3 = SignExtend(b3, epBits);
                }
            }
        }
        else if (signed)
        {
            r1 = SignExtend(r1, epBits); g1 = SignExtend(g1, epBits); b1 = SignExtend(b1, epBits);
            if (twoSubset)
            {
                r2 = SignExtend(r2, epBits); g2 = SignExtend(g2, epBits); b2 = SignExtend(b2, epBits);
                r3 = SignExtend(r3, epBits); g3 = SignExtend(g3, epBits); b3 = SignExtend(b3, epBits);
            }
        }

        static int Unquantize(int val, int bits, bool isSigned)
        {
            if (!isSigned)
            {
                if (bits >= 15) return val;
                if (val == 0) return 0;
                if (val == (1 << bits) - 1) return 0xFFFF;
                return ((val << 16) + 0x8000) >> bits;
            }
            if (bits >= 16) return val;
            bool neg = val < 0;
            if (neg) val = -val;
            int u = val == 0 ? 0 : val >= (1 << (bits - 1)) - 1 ? 0x7FFF : ((val << 15) + 0x4000) >> (bits - 1);
            return neg ? -u : u;
        }

        static ushort FinishUnquantize(int val, bool isSigned)
        {
            if (!isSigned)
                return (ushort)((val * 31) >> 6);
            int s = val < 0 ? 0x8000 : 0;
            int a = val < 0 ? -val : val;
            int scaled = (a * 31) >> 5;
            return (ushort)(s | scaled);
        }

        r0 = Unquantize(r0, epBits, signed); g0 = Unquantize(g0, epBits, signed); b0 = Unquantize(b0, epBits, signed);
        r1 = Unquantize(r1, epBits, signed); g1 = Unquantize(g1, epBits, signed); b1 = Unquantize(b1, epBits, signed);
        if (twoSubset)
        {
            r2 = Unquantize(r2, epBits, signed); g2 = Unquantize(g2, epBits, signed); b2 = Unquantize(b2, epBits, signed);
            r3 = Unquantize(r3, epBits, signed); g3 = Unquantize(g3, epBits, signed); b3 = Unquantize(b3, epBits, signed);
        }

        int indexBits = twoSubset ? 3 : 4;
        var weights = twoSubset ? Bc6hWeights3 : Bc6hWeights4;
        ushort partMask = twoSubset ? Bc6hPartitions2[partition] : (ushort)0;
        int anchor2 = twoSubset ? Bc6hAnchor2[partition] : -1;

        for (int i = 0; i < 16; i++)
        {
            int count = (i == 0 || i == anchor2) ? indexBits - 1 : indexBits;
            int idx = Bits(bitPos, count);
            bitPos += count;
            int w = weights[idx];
            int subset = twoSubset ? ((partMask >> i) & 1) : 0;
            int er0 = subset == 0 ? r0 : r2, er1 = subset == 0 ? r1 : r3;
            int eg0 = subset == 0 ? g0 : g2, eg1 = subset == 0 ? g1 : g3;
            int eb0 = subset == 0 ? b0 : b2, eb1 = subset == 0 ? b1 : b3;
            int r = ((64 - w) * er0 + w * er1 + 32) >> 6;
            int g = ((64 - w) * eg0 + w * eg1 + 32) >> 6;
            int b = ((64 - w) * eb0 + w * eb1 + 32) >> 6;
            outputRgb[i * 3] = FinishUnquantize(r, signed);
            outputRgb[i * 3 + 1] = FinishUnquantize(g, signed);
            outputRgb[i * 3 + 2] = FinishUnquantize(b, signed);
        }
    }
}
