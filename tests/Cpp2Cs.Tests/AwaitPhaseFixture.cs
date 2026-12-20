using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

static class AwaitPhaseFixture
{
    public const ulong ImageBase = 0x180000000UL;
    public const ulong EntryRip = ImageBase + 0x1000UL;

    static readonly MetadataReference[] References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
    ];

    public static PEReader Compile(string source, bool optimize = true)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "Sample",
            [tree],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: optimize ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return new PEReader(ImmutableArray.Create(stream.ToArray()));
    }

    public static (MethodContract Contract, CilBody Decoded) ReadStateMachineMoveNext(PEReader pe, string ownerMethodName)
    {
        var reader = pe.GetMetadataReader();
        foreach (var h in reader.MethodDefinitions)
        {
            var m = reader.GetMethodDefinition(h);
            if (reader.GetString(m.Name) != "MoveNext") continue;
            string typeName = reader.GetString(reader.GetTypeDefinition(m.GetDeclaringType()).Name);
            if (!typeName.StartsWith($"<{ownerMethodName}>d__", StringComparison.Ordinal)) continue;
            var body = pe.GetMethodBody(m.RelativeVirtualAddress);
            var decoded = CilBody.Read(body, reader);
            var contract = CilContract.Read(pe, h, decoded: decoded);
            return (contract, decoded);
        }
        throw new InvalidOperationException($"State machine MoveNext for {ownerMethodName} not found.");
    }

    public static BasicBlock DecodeBlock(ulong startRip, Action<Assembler> emit, FlowEdge[] edges)
    {
        var asm = new Assembler(64);
        emit(asm);
        using var ms = new MemoryStream();
        asm.Assemble(new StreamCodeWriter(ms), startRip);
        var decoder = Decoder.Create(64, ms.ToArray(), startRip);
        List<Instruction> list = [];
        while (decoder.IP < startRip + (ulong)ms.Length)
            list.Add(decoder.Decode());
        return new(startRip, [.. list], edges);
    }

    public static MethodContract NativeMoveNext(
        string declaringType,
        string returnType,
        BasicBlock[] blocks,
        FieldAccess[] fields,
        CallSite[] calls,
        SwitchMap[]? switches = null,
        uint token = 0x06000010)
    {
        var flow = blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges)).ToArray();
        return new MethodContract(
            $"Sample.dll!0x{token:X8}",
            $"Sample.dll!{declaringType}::MoveNext()->{returnType}",
            blocks[0].Start,
            new("Sample.dll", declaringType, token, 0, null))
        {
            Flow = flow,
            Blocks = blocks,
            Fields = fields,
            Calls = calls,
            Switches = switches ?? [],
            CompleteExtent = true,
            OpaqueHandler = returnType == "System.Void"
        };
    }
}
