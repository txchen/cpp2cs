using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Xunit;
using static Cpp2Cs.Tests.AwaitPhaseFixture;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    static (MethodContract Contract, CilBody Body) Expression(PEReader pe, string name)
    {
        var reader = pe.GetMetadataReader();
        var handle = MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff);
        var decoded = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(handle).RelativeVirtualAddress), reader);
        return (CilContract.Read(pe, handle, decoded: decoded), decoded);
    }

    [Theory]
    [InlineData("2", "Low", "0.5f", "Key:", true)]
    [InlineData("1", "Low", "0.5f", "Key:", false)]
    [InlineData("2", "Mid", "0.5f", "Key:", false)]
    [InlineData("2", "Low", "0.6f", "Key:", false)]
    [InlineData("2", "Low", "0.5f", "Other:", false)]
    public void BindConcatenatedKeysToTheSameThresholdArms(string index, string word, string limit, string prefix, bool matches)
    {
        using var pe = Compile($$"""
            class Sample
            {
                static string Lookup(string key) => key;
                static string Run(float level)
                {
                    int index = level < 0.25f ? {{index}} : level < {{limit}} ? 1 : 0;
                    string suffix = new[] { "High", "Mid", "{{word}}" }[index];
                    return Lookup("{{prefix}}" + suffix);
                }
            }
            """);
        const string target = "Example.dll!Sample::Lookup(System.String)->System.String";
        static CallSite Lookup(ulong site, string key) => new(site, [target])
        {
            Result = new("System.String", Register.RAX, false, null),
            Arguments = [new(0, "key", "System.String", new("usage", key))]
        };
        var native = Body(1) with
        {
            Flow = [new(128, [129], [new("taken", 140, []), new("otherwise", 130, [])]),
                new(130, [131], [new("taken", 150, []), new("otherwise", 160, [])]),
                new(140, [141], []), new(150, [151], []), new(160, [161], [])],
            FloatBranches = [new(129, "#3E800000", "arg0", 4), new(131, "arg0", "#3F000000", 1)],
            Calls = [Lookup(141, "Key:Low"), Lookup(151, "Key:Mid"), Lookup(161, "Key:High")]
        };
        var handle = MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff);
        var bodies = CilClosure.Read(pe, handle, new HashSet<string> { target }).ToArray();
        Finding[] Missing(MethodContract body) => [.. LiteralParity.Strings(body, pe, handle, bodies, 0, null, null, null)];
        Assert.Equal(matches, Missing(native).Length == 0);
        var swapped = native with { Calls = [Lookup(141, "Key:High"), Lookup(151, "Key:Mid"), Lookup(161, "Key:Low")] };
        Assert.NotEmpty(Missing(swapped));
    }

    [Fact]
    public void MatchTheRawNullEdgeOnTheSameCallResult()
    {
        using var pe = Compile("""
            class Node { public Node Get() => this; public Node Use(bool flag) => this; }
            class Sample
            {
                Node node;
                void Run() { node.Get()?.Use(true); node = null; }
                void Changed() { node.Get()?.Use(false); node = null; }
            }
            """);
        var (cil, _) = Expression(pe, "Run");
        var first = DecodeBlock(128, a => { a.call(300); a.test(rax, rax); a.je(200); }, []);
        ulong next = first.Instructions[^1].NextIP;
        var second = DecodeBlock(next, a => a.call(400), [new("next", 200, [])]);
        var producer = cil.Calls[0] with { Site = 128 };
        var consumer = cil.Calls[1] with
        {
            Site = next,
            Arguments = [new(0, "receiver", "Node", new("receiver", "Node", Origin: "result:80")), cil.Calls[1].Arguments[1]]
        };
        var native = Body(1) with { Blocks = [first, second], Calls = [producer, consumer] };
        bool Match(MethodContract source, string name)
        {
            var (candidate, decoded) = Expression(pe, name);
            int branch = Array.FindIndex(decoded.Instructions, i => i.Op.Name == "brtrue.s");
            return UnityNullParity.MatchesConditionalCall(source, candidate, decoded.Instructions, branch);
        }
        Assert.True(Match(native, "Run"));
        Assert.False(Match(native, "Changed"));
        var opposite = DecodeBlock(128, a => { a.call(300); a.test(rax, rax); a.jne(200); }, []);
        Assert.False(Match(native with { Blocks = [opposite, second] }, "Run"));
        Assert.False(Match(native with { Calls = [producer, producer with { Site = 500 }, consumer] }, "Run"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequireAnExactQuotientAndRemainderBeforeMatchingDivision(bool signed)
    {
        using var pe = Compile("""
            class Sample
            {
                static int Pair(int x, int y) => x + y;
                static int Run(int n) => Pair(n / 10, n % 10);
                static int Wrong(int n) => Pair(n / 10, n % 11);
            }
            """);
        var guard = Decoder.Create(64, Convert.FromHexString("85F67840"), 128).ToArray();
        var entry = new BasicBlock(128, guard, [new("taken", 196, []), new("otherwise", 132, [])]);
        Finding[] Compare(string method, string code)
        {
            var ops = Decoder.Create(64, Convert.FromHexString(code), 132).ToArray();
            var product = ops.Single(op => op.OpCount == 3);
            var native = Body(1) with
            {
                Blocks = [entry, new(132, ops, [])],
                ArithmeticOps = [new(product.IP, "int-const", "muldiv", "mul", "", 0, 10, "10")]
            };
            var (cil, decoded) = Expression(pe, method);
            return ArithmeticOpParity.Compare(native, cil, 0, win64Body: decoded);
        }
        string prefix = signed ? "B8CDCCCCCCF7EE03D6C1FA038BCAC1E91F03D1" : "B8CDCCCCCCF7E6C1EA03";
        const string product = "6BC20A";
        string correct = prefix + product + "2BF0B800000000";
        Assert.Empty(Compare("Run", correct));
        if (!signed)
        {
            const string divide = "B8CDCCCCCCF7E68BDAC1EB03";
            const string call = "488B0D00000000895C2420E800000000";
            const string multiply = "6BC30A";
            string middle = divide + call + multiply;
            Assert.Empty(Compare("Run", "8BFE" + middle + "2BF8B800000000"));
            Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(Compare("Run", "8BCE" + middle + "2BC8B800000000")).Code);
        }
        foreach (var broken in new[] { Compare("Wrong", correct), Compare("Run", correct.Replace("CDCCCCCC", "CECCCCCC")),
                     Compare("Run", prefix + product + "2BF8B800000000"), Compare("Run", prefix + product + "2BF08BC8") })
            Assert.Equal("ARITHMETIC_OP_MISMATCH", Assert.Single(broken).Code);
    }
}
