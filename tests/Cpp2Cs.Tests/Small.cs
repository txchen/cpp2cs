using System.Buffers.Binary;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs.Tests;

static class Small
{
    public const string Key = "Sample.dll!0x06000001";

    static void Put(byte[] bytes, int offset, int value) =>
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(offset), value);

    static void Short(byte[] bytes, int offset, ushort value) =>
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), value);

    public static byte[] Metadata()
    {
        var strings = "\0Sample.dll\0DoubleConstReturnSample\0Read\0Sample\0"u8.ToArray();
        int method = 256 + strings.Length,
            type = method + 32,
            image = type + 88;
        int assembly = image + 40;
        var bytes = new byte[assembly + 64];
        Put(bytes, 0, unchecked((int)0xFAB11BAF));
        Put(bytes, 4, 27);
        for (int offset = 8; offset < 256; offset += 8)
            Put(bytes, offset, 256);
        Put(bytes, 24, 256);
        Put(bytes, 28, strings.Length);
        strings.CopyTo(bytes, 256);
        Put(bytes, 48, method);
        Put(bytes, 52, 32);
        Put(bytes, 160, type);
        Put(bytes, 164, 88);
        Put(bytes, 168, image);
        Put(bytes, 172, 40);
        Put(bytes, method, Array.IndexOf(strings, (byte)'R', 32));
        Put(bytes, method + 12, -1);
        Put(bytes, method + 16, -1);
        Put(bytes, method + 20, 0x06000001);
        Short(bytes, method + 24, 0x96);
        Short(bytes, method + 28, 65535);
        Put(bytes, type, 12);
        Put(bytes, type + 8, 1);
        Put(bytes, type + 16, 2);
        Put(bytes, type + 12, -1);
        Put(bytes, type + 20, -1);
        Put(bytes, type + 24, -1);
        Put(bytes, type + 28, 0x181);
        Short(bytes, type + 64, 1);
        Put(bytes, type + 84, 0x02000001);
        Put(bytes, image, 1);
        Put(bytes, image + 12, 1);
        Put(bytes, image + 24, -1);
        Put(bytes, image + 28, 1);
        Put(bytes, 176, assembly);
        Put(bytes, 180, 64);
        Put(bytes, assembly + 4, 0x20000001);
        Put(bytes, assembly + 8, -1);
        Put(bytes, assembly + 16, strings.Length - 7);
        return bytes;
    }

    public static byte[] Binary()
    {
        var bytes = new byte[1536];
        Short(bytes, 0, 0x5A4D);
        Put(bytes, 60, 128);
        Put(bytes, 128, 0x4550);
        Short(bytes, 132, 0x8664);
        Short(bytes, 134, 2);
        Short(bytes, 148, 240);
        Short(bytes, 150, 0x2022);
        int opt = 152;
        Short(bytes, opt, 0x20B);
        Put(bytes, opt + 4, 512);
        Put(bytes, opt + 8, 512);
        Put(bytes, opt + 20, 4096);
        const long imageBase = 0x180000000;
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(opt + 24), imageBase);
        Put(bytes, opt + 32, 4096);
        Put(bytes, opt + 36, 512);
        Short(bytes, opt + 40, 6);
        Short(bytes, opt + 48, 6);
        Put(bytes, opt + 56, 12288);
        Put(bytes, opt + 60, 512);
        Short(bytes, opt + 68, 3);
        Put(bytes, opt + 108, 16);
        void Section(int row, string name, int rva, int file, int flags)
        {
            Encoding.ASCII.GetBytes(name).CopyTo(bytes, row);
            Put(bytes, row + 8, 512);
            Put(bytes, row + 12, rva);
            Put(bytes, row + 16, 512);
            Put(bytes, row + 20, file);
            Put(bytes, row + 36, flags);
        }
        Section(392, ".text", 4096, 512, 0x60000020);
        Section(432, ".rdata", 8192, 1024, 0x40000040);
        new byte[] { 0xF2, 0x0F, 0x10, 0x05 }.CopyTo(bytes, 512);
        Put(bytes, 516, 8192 - 4104);
        bytes[520] = 0xC3;
        void Word(int offset, long value) =>
            BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(1024 + offset), value);
        void Pointer(int offset, int target) => Word(offset, imageBase + 8192 + target);
        Word(0, BitConverter.DoubleToInt64Bits(1));
        Word(16, 1);
        Pointer(24, 32);
        Pointer(32, 40);
        Pointer(40, 80);
        Word(48, 1);
        Pointer(56, 72);
        Word(72, imageBase + 4096);
        "Sample.dll\0"u8.CopyTo(bytes.AsSpan(1104));
        int registration = 128;
        Word(registration + 48, 3);
        Pointer(registration + 56, 336);
        Word(registration + 80, 1);
        Pointer(registration + 88, 280);
        Word(registration + 96, 1);
        Pointer(registration + 104, 288);
        Pointer(336, 264);
        Pointer(344, 368);
        Pointer(352, 384);
        bytes[1024 + 378] = 0x12;
        bytes[1024 + 394] = 0x1C;
        bytes[1024 + 274] = 13;
        Pointer(288, 304);
        return bytes;
    }

    public static void Create(
        string root,
        string method = "public static double Read() => throw null;"
    )
    {
        Directory.CreateDirectory(root);
        File.WriteAllBytes(Path.Combine(root, "small.dll"), Binary());
        File.WriteAllBytes(Path.Combine(root, "global-metadata.dat"), Metadata());
        string reference = Path.Combine(
            Directory.CreateDirectory(Path.Combine(root, "refs")).FullName,
            "System.Runtime.dll"
        );
        File.Copy(
            Path.Combine(AppContext.BaseDirectory, "reference", "System.Runtime.dll"),
            reference,
            true
        );
        var compilation = CSharpCompilation.Create(
            "Sample",
            [
                CSharpSyntaxTree.ParseText(
                    "public static class DoubleConstReturnSample { " + method + " }"
                ),
            ],
            [MetadataReference.CreateFromFile(reference)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, optimizationLevel: OptimizationLevel.Release)
        );
        using var file = File.Create(
            Path.Combine(
                Directory.CreateDirectory(Path.Combine(root, "dummy")).FullName,
                "Sample.dll"
            )
        );
        if (!compilation.Emit(file).Success)
            throw new InvalidOperationException("Cannot emit dummy assembly.");
    }
}
