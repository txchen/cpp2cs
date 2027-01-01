using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

sealed class UnicornFactAttribute : FactAttribute
{
    public UnicornFactAttribute()
    {
        try { using var library = new Unicorn(null); }
        catch (InvalidDataException) { Skip = "Install Unicorn 2 to run emulation tests."; }
    }
}

sealed class DynamicSample : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory().FullName;
    readonly BinarySample sample = new();
    readonly string source;
    readonly string assemblies;
    readonly string reference = Path.Combine(AppContext.BaseDirectory, "reference");
    readonly string binary;
    readonly string metadata;
    readonly string report;
    public BinarySample Native => sample;
    public string Candidate => Path.Combine(assemblies, "Sample.dll");
    public string Dummies => Path.Combine(root, "dummy");

    public DynamicSample(int code, string type, string body, string declarations = "", string? fullSource = null, string? dummy = null)
    {
        binary = Path.Combine(root, "image");
        metadata = Path.Combine(root, "metadata");
        report = Path.Combine(root, "result.json");
        assemblies = Directory.CreateDirectory(Path.Combine(root, "build")).FullName;
        source = Directory.CreateDirectory(Path.Combine(root, "src")).FullName;
        string folder = Directory.CreateDirectory(Path.Combine(source, "Sample.dll")).FullName;
        string text = fullSource ?? $"{declarations} public static class DoubleConstReturnSample {{ public static {type} Read({type} x) {body} }}";
        File.WriteAllText(Path.Combine(folder, "Sample.cs"), text);
        List<MetadataReference> refs = [MetadataReference.CreateFromFile(Path.Combine(reference, "System.Runtime.dll"))];
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release);
        if (dummy != null)
        {
            string path = Path.Combine(Directory.CreateDirectory(Dummies).FullName, "Support.dll");
            var library = CSharpCompilation.Create("Support", [CSharpSyntaxTree.ParseText(dummy)], refs, options);
            Assert.True(library.Emit(path).Success);
            refs.Add(MetadataReference.CreateFromFile(path));
        }
        var compilation = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText(text)], refs, options);
        using var output = File.Create(Candidate);
        var emit = compilation.Emit(output);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        sample.Image[1024 + 274] = (byte)code;
        sample.Tables[10].AddRange(Words(sample.Name("x"), 0x08000001, 0));
        sample.Set(5, 12, 0);
        sample.Tables[5][30] = 1;
        if (code == 0x11) Value(type);
    }

    void Value(string type)
    {
        bool enumeration = type == "Choice";
        string[] names = type switch
        {
            "Choice" => ["value__"], "Vector2" => ["X", "Y"],
            "Color" or "Color32" => ["r", "g", "b", "a"], "Rect" => ["x", "y", "width", "height"],
            _ => ["X", "Y", "Z"]
        };
        int width = type == "Color32" ? 1 : 4;
        sample.Tables[19].AddRange(Words(sample.Name(type), 0, 0, -1, 2, -1, -1, 0x109, 0, 1, 0, 0,
            0, 0, 0, 0, 0, names.Length, 0, 0, enumeration ? 3 : 1, 0x02000002));
        sample.Set(20, 12, 2);
        sample.Data(264, 1);
        sample.Word(176, 4);
        sample.Pointer(360, 416);
        sample.Data(416, 0, 0, enumeration ? 0x80006 : width == 1 ? 0x50006 : 0xc0006);
        sample.Word(208, 2);
        sample.Pointer(216, 512);
        sample.Pointer(520, 544);
        sample.Word(224, 2);
        sample.Pointer(232, 576);
        sample.Pointer(576, 304);
        sample.Pointer(584, 592);
        sample.Data(592, 16 + names.Length * width);
        for (int i = 0; i < names.Length; i++)
        {
            sample.Tables[11].AddRange(Words(sample.Name(names[i]), 3, 0x04000001 + i));
            sample.Data(544 + i * 4, 16 + i * width);
        }
    }

    public void Owner(bool value, bool instance, bool returnsVoid)
    {
        sample.Set(19, 28, value ? 0x109 : 1);
        sample.Set(19, 68, 1);
        sample.Set(19, 80, value ? 1 : 0);
        sample.Data(376, value ? 0x110000 : 0x120000);
        sample.Tables[11].AddRange(Words(sample.Name("X"), 3, 0x04000001));
        sample.Pointer(280, 512);
        sample.Data(512, 16);
        sample.Data(304, value ? 20 : 24);
        sample.Word(176, 5);
        sample.Pointer(184, 640);
        for (int i = 0; i < 5; i++) sample.Pointer(640 + 8 * i, new[] { 264, 368, 384, 416, 432 }[i]);
        sample.Data(416, 0, 0, 0x80006);
        sample.Data(432, 0, 0, 0x10000);
        if (instance) sample.Tables[5][24] = 0x86;
        if (returnsVoid) sample.Set(5, 8, 4);
    }

    public void ArrayOf(int code)
    {
        sample.Pointer(264, 416);
        sample.Data(416, 0, 0, code << 16);
    }

    public void Code(string hex) => Convert.FromHexString(hex).CopyTo(sample.Image, 512);

    public void Arm(bool mach, params uint[] instructions)
    {
        byte[] bytes = sample.Image;
        bytes.AsSpan(0, 1024).Clear();
        for (int i = 0; i < instructions.Length; i++)
            Put(bytes, 512 + 4 * i, (int)instructions[i]);
        void Write64(int offset, ulong value) => BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(offset), value);
        if (mach)
        {
            Put(bytes, 0, unchecked((int)0xfeedfacf));
            Put(bytes, 4, 0x0100000c);
            Put(bytes, 12, 6);
            Put(bytes, 16, 2);
            Put(bytes, 20, 144);
        }
        else
        {
            "\u007fELF"u8.CopyTo(bytes);
            bytes[4] = 2;
            bytes[5] = bytes[6] = 1;
            Put(bytes, 16, 3 | 183 << 16);
            Put(bytes, 20, 1);
            Write64(32, 64);
            Put(bytes, 54, 56 | 2 << 16);
        }
        for (int i = 0; i < 2; i++)
        {
            ulong address = Base + 4096u * (uint)(i + 1);
            ulong offset = i == 0 ? 512u : 1024u;
            ulong length = i == 0 ? 512u : 4096u;
            if (mach)
            {
                int p = 32 + i * 72;
                Put(bytes, p, 0x19);
                Put(bytes, p + 4, 72);
                Write64(p + 24, address);
                Write64(p + 32, length);
                Write64(p + 40, offset);
                Write64(p + 48, length);
                Put(bytes, p + 56, 5);
                Put(bytes, p + 60, i == 0 ? 5 : 1);
            }
            else
            {
                int p = 64 + i * 56;
                Put(bytes, p, 1);
                Put(bytes, p + 4, i == 0 ? 5 : 4);
                Write64(p + 8, offset);
                Write64(p + 16, address);
                Write64(p + 32, length);
                Write64(p + 40, length);
            }
        }
    }

    public void Symbols(params string[] names)
    {
        byte[] image = sample.Image;
        bool pe = image[0] == 'M', mach = image[0] == 0xcf;
        const int offset = 2048, symbols = offset + 256, strings = offset + 512;
        image.AsSpan(1024 + offset, 1024).Clear();
        if (pe)
        {
            Put(image, 264, 8192 + offset);
            Put(image, 268, 1024);
            sample.Data(offset + 20, names.Length, names.Length, 8192 + symbols, 8192 + symbols + 64, 8192 + symbols + 128);
        }
        else if (mach)
        {
            Put(image, 16, 3);
            Put(image, 20, 168);
            Words(2, 24, 1024 + symbols, names.Length, 1024 + strings, 512).CopyTo(image, 176);
        }
        else
        {
            Put(image, 40, 1024 + offset);
            Put(image, 58, 64 | 3 << 16);
            sample.Data(offset + 64 + 4, 3);
            sample.Word(offset + 64 + 24, 1024 + strings);
            sample.Word(offset + 64 + 32, 512);
            sample.Data(offset + 128 + 4, 2);
            sample.Word(offset + 128 + 24, 1024 + symbols);
            sample.Word(offset + 128 + 32, (uint)names.Length * 24);
            sample.Data(offset + 128 + 40, 1);
            sample.Word(offset + 128 + 56, 24);
        }
        int position = 1;
        for (int i = 0; i < names.Length; i++)
        {
            int target = 4096 + 256 + i * 16;
            if (pe)
            {
                sample.Data(symbols + 4 * i, target);
                sample.Data(symbols + 64 + 4 * i, 8192 + strings + position);
                image[1024 + symbols + 128 + 2 * i] = (byte)i;
            }
            else
            {
                int row = symbols + i * (mach ? 16 : 24);
                sample.Data(row, position, mach ? 0x10f : 0x10012);
                sample.Word(row + 8, Base + (uint)target);
            }
            var name = System.Text.Encoding.ASCII.GetBytes((mach ? "_" : "") + names[i] + "\0");
            name.CopyTo(image, 1024 + strings + position);
            position += name.Length;
        }
    }

    public JsonElement Run(int expected, params string[] args)
    {
        File.WriteAllBytes(binary, sample.Image);
        File.WriteAllBytes(metadata, sample.Metadata());
        string[] candidate = args.Contains("--in") ? ["--reference", reference, "--in", source] : ["--assemblies", assemblies];
        File.Delete(report);
        int exit = Program.Main(["verify-dynamic", "--binary", binary, "--metadata", metadata, .. candidate,
            "--json", report, .. args.Where(a => a != "--in")]);
        Assert.Equal(expected, exit);
        if (!File.Exists(report)) return default;
        return JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(report));
    }

    public void Dispose() => Directory.Delete(root, true);
}
