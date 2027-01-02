using Iced.Intel;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Theory]
    [InlineData("direct", true)]
    [InlineData("copy", true)]
    [InlineData("partial", false)]
    [InlineData("overwrite", false)]
    [InlineData("ambiguous", false)]
    [InlineData("unknown", false)]
    [InlineData("truncate", false)]
    [InlineData("clobber", false)]
    public void FoldedStructGetterRequiresOneOwnerAndAnIntactResult(string shape, bool resolved)
    {
        var sample = new BinarySample();
        sample.Set(19, 64, 2);
        sample.Set(20, 12, 3);
        sample.Tables[5].AddRange(BinarySample.Words(sample.Name("Measure"), 0, 3, -1, -1, 0x06000002, 0x96, 65535));
        for (int i = 1; i <= 2; i++)
        {
            sample.Tables[19].AddRange(BinarySample.Words(sample.Name(i == 1 ? "SpanResult" : "Other"), 0, i + 2, -1, 2, -1, -1, 1,
                0, i + 1, 0, 0, 0, 0, 0, 0, 1, 0, 0, 0, 1, 0x02000001 + i));
            sample.Tables[5].AddRange(BinarySample.Words(sample.Name(i == 1 ? "get_End" : "get_Size"), i, 0, -1, -1, 0x06000002 + i, 0x86, 65535));
            sample.Pointer(800 + (2 + i) * 8, 500 + i * 16);
            sample.Data(500 + i * 16, i, 0, 0x110000);
            sample.Pointer(600 + i * 8, 640);
        }
        sample.Pointer(800, 264); sample.Pointer(808, 368); sample.Pointer(816, 384);
        sample.Data(640, 48);
        sample.Read((pe, metadata) =>
        {
            if (shape == "ambiguous") metadata.Methods[3] = metadata.Methods[3] with { Owner = 1 };
            const ulong entry = 0x1000;
            ulong[] addresses = [entry, 0x2000, 0x3000, 0x3000];
            var reg = new Registration(0, 0, pe.Base + 8192 + 800, 5, 0, 0, [], addresses, [], [[], [], []], 30, 0, 0, pe.Base + 8192 + 600);
            var types = new RuntimeTypes(pe, metadata, reg);
            var targets = addresses.Index().ToLookup(p => p.Item, p => new NativeTarget(p.Index));
            var owners = Enumerable.Range(0, 3).ToDictionary(types.Name);
            var decoder = new Amd64();
            var ops = new List<Instruction>();
            ulong ip = entry;
            void Emit(params byte[] bytes)
            {
                var op = decoder.Decode(bytes, ip);
                ops.Add(op);
                ip = op.NextIP;
            }
            void Call(int target) => Emit([0xe8, .. BinarySample.Words(target - (int)ip - 5)]);
            Emit(0x48, 0x83, 0xec, 0x68);
            Emit(0x48, 0x8d, 0x4c, 0x24, 0x40);
            Call(shape == "unknown" ? 0x4000 : 0x2000);
            if (shape == "direct") Emit(0x48, 0x89, 0xc1);
            else if (shape == "truncate") Emit(0x89, 0xc1);
            else
            {
                Emit(0x48, 0x8d, 0x4c, 0x24, 0x20);
                Emit(0x0f, 0x10, 0x00);
                Emit(0x0f, 0x11, 0x44, 0x24, 0x20);
                Emit(0x0f, 0x10, 0x48, 0x10);
                if (shape == "clobber") Emit(0x0f, 0x57, 0xc9);
                if (shape != "partial") Emit(0x0f, 0x11, 0x4c, 0x24, 0x30);
                if (shape == "overwrite") Emit(0xc6, 0x44, 0x24, 0x21, 0x00);
            }
            Emit(0x31, 0xd2);
            Call(0x3000);
            var calls = CallAnalysis.Analyze(metadata, types, reg, 0, [new(entry, [.. ops], [])], [], targets, owners, _ => [], (_, _) => { });
            Assert.Equal(resolved, calls[^1].Result != null);
            if (resolved)
            {
                string getter = Assert.Single(calls[^1].Candidates);
                Assert.Equal("Sample.dll!SpanResult::get_End()->System.Double", getter);
                using var peCandidate = Compile("struct SpanResult {} class DoubleConstReturnSample { static SpanResult Measure() => default; static double Read() { Measure(); return 0; } }", "Sample");
                var findings = IlCalls.Compare(Body(1) with { Calls = calls }, 0, peCandidate, Token(peCandidate, "Read"));
                Assert.Contains(findings, f => f.Code == "CALLEE_MISSING" && f.Expected == getter);
            }
            else Assert.Equal(2, calls[^1].Candidates.Length);
            return 0;
        });
    }
}
