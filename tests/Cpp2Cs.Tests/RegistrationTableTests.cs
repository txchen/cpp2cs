using System.Buffers.Binary;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class RegistrationTableTests
{
    [Fact]
    public void RequireCalibratedStorageForStaticDefaults()
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var source = CSharpCompilation.Create("Synthetic", [CSharpSyntaxTree.ParseText("class Settings { public static float Scale; }")], [core]);
        var type = source.GetTypeByMetadataName("Settings")!;
        var ops = Iced.Intel.Decoder.Create(64, new byte[] { 0x48, 0x8b, 0x05, 0xf9, 0x0f, 0, 0, 0x48, 0x8b, 0x40, 0x30, 0xc7, 0x40, 0x04, 0, 0, 0, 0x3f, 0xc3 }, 0x1000).ToArray();
        RegistrationTable? Plan(ulong? offset) => RegistrationTable.Prove(ops, 0, _ => null, ip => ip == 0x2000 ? new(1, 0, "Settings") : null, source.GetTypeByMetadataName, (_, _) => null, type, offset, (t, n) => n == 4 ? t.GetMembers("Scale").OfType<IFieldSymbol>().Single() : null);
        Assert.Contains("@Scale = 0.5f", Assert.IsType<RegistrationTable>(Plan(48)).Body);
        Assert.Null(Plan(null));
        Assert.Null(Plan(56));
    }

    [Fact]
    public void LiftEightCapturedReadersOnlyWhenEveryTargetResolves()
    {
        const string template = "public delegate int ReadValue(int[] record); public class Capture { public int Index; public int Read(int[] record) => record[Index]; } public class RecordSerializer { static void Register(string key, ReadValue value) {} static RecordSerializer() BODY }";
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release);
        var tree = CSharpSyntaxTree.ParseText(template.Replace("BODY", "{}"));
        var source = CSharpCompilation.Create("Synthetic", [tree], [core], options);
        var capture = source.GetTypeByMetadataName("Capture")!;
        var callback = capture.GetMembers("Read").OfType<IMethodSymbol>().Single();
        var reader = source.GetTypeByMetadataName("ReadValue")!;
        var register = source.GetTypeByMetadataName("RecordSerializer")!.GetMembers("Register").OfType<IMethodSymbol>().Single();
        Dictionary<ulong, TableMethod> functions = new() { [0x5000] = new(capture.InstanceConstructors.Single(), "capture constructor"), [0x5100] = new(callback, "captured reader"), [0x5200] = new(reader.InstanceConstructors.Single(), "delegate constructor"), [0x5300] = new(register, "register") };
        Dictionary<ulong, Usage> slots = new() { [0x7000] = new(1, 0, "Capture"), [0x7010] = new(1, 1, "ReadValue") };
        for (int n = 0; n < 8; n++) slots.Add((ulong)(0x7100 + 8*n), new(5, n, "key" + n));
        var decoder = Iced.Intel.Decoder.Create(64, ReaderCode(0x1000, 0x7000, 0x5000, 0x5100, 0x5200, 0x5300, 0x6000), 0x1000);
        var ops = decoder.ToArray();
        RegistrationTable? Prove() => RegistrationTable.Prove(ops, 0x6000, functions.GetValueOrDefault, slots.GetValueOrDefault, source.GetTypeByMetadataName, (t, offset) => t.Name == "Capture" && offset == 16 ? t.GetMembers("Index").OfType<IFieldSymbol>().Single() : null);
        var table = Assert.IsType<RegistrationTable>(Prove());
        Assert.Equal(Enumerable.Range(0, 8).Select(n => "key" + n), table.Entries.Select(e => e.Key));
        Assert.All(table.Entries, e => Assert.Equal("captured reader", e.Target));
        var candidate = source.ReplaceSyntaxTree(tree, CSharpSyntaxTree.ParseText(template.Replace("BODY", table.Body)));
        using var output = new MemoryStream();
        var emit = candidate.Emit(output);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        functions.Remove(0x5100);
        Assert.Null(Prove());
    }

    internal static byte[] ReaderCode(int start, int slots, int capture, int reader, int callback, int register, int allocate)
    {
        List<byte> code = [0x48, 0x83, 0xec, 0x48];
        void Relative(byte[] prefix, int address)
        {
            code.AddRange(prefix);
            byte[] displacement = new byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(displacement, address - (start + code.Count + 4));
            code.AddRange(displacement);
        }
        void Call(int target) => Relative([0xe8], target);
        for (int n = 0; n < 8; n++)
        {
            int literal = slots + 256 + 8 * n;
            Relative([0x48, 0x8b, 0x0d], slots); Call(allocate);
            code.AddRange([0x48, 0x89, 0x44, 0x24, 0x20, 0x48, 0x89, 0xc1]); Call(capture);
            code.AddRange([0x48, 0x8b, 0x4c, 0x24, 0x20, 0xc7, 0x41, 0x10, (byte)n, 0, 0, 0]);
            Relative([0x48, 0x8b, 0x0d], slots + 16); Call(allocate);
            code.AddRange([0x48, 0x89, 0x44, 0x24, 0x28, 0x48, 0x89, 0xc1, 0x48, 0x8b, 0x54, 0x24, 0x20]);
            Relative([0x4c, 0x8d, 0x05], reader); Call(callback);
            code.AddRange([0x48, 0x8b, 0x54, 0x24, 0x28]); Relative([0x48, 0x8b, 0x0d], literal); Call(register);
        }
        code.AddRange([0x48, 0x83, 0xc4, 0x48, 0xc3]);
        return code.ToArray();
    }
}
