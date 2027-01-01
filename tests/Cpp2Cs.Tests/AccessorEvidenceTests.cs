using Iced.Intel;
using Xunit;
using static Cpp2Cs.Tests.AwaitPhaseFixture;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Theory]
    [InlineData("entry.child", true)]
    [InlineData("entry.other", false)]
    public void BindBothLoadsInTheFirstGetter(string path, bool matches)
    {
        using var pe = Compile($$"""
            class Leaf { public int count; public int Size => count; }
            class Entry { public Leaf child, other; }
            class Sample
            {
                Entry entry;
                Leaf Current => {{path}};
                int Run() => Current.Size;
            }
            """);
        var native = Body(1) with
        {
            Fields = [new(130, "this", "entry", "Entry", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(132, "this.entry", "child", "Leaf", OpAccess.Read, null) { DeclaringType = "Entry" },
                new(134, "this.entry.child", "count", "System.Int32", OpAccess.Read, null) { DeclaringType = "Leaf" }]
        };
        var findings = FieldParity.Compare(native, 0, pe, Token(pe, "Run"));
        Assert.Equal(matches, !findings.Any(f => f.Expected.EndsWith("Leaf::count", StringComparison.Ordinal)));
    }

    [Fact]
    public void RequireTheFinalGetterToUseTheChildOfTheStaticResult()
    {
        using var pe = Compile("""
            class Leaf { public int count; public int Size => count; }
            class Sample
            {
                static Sample Current { get; set; }
                Leaf child;
                int Run() => Current.child.Size;
                int Wrong() => Current.child == null ? 0 : child.Size;
            }
            """);
        const string path = "static.<Current>k__BackingField";
        var native = Body(1) with
        {
            Fields = [new(130, "static", "<Current>k__BackingField", "Sample", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(132, path, "child", "Leaf", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(134, path + ".child", "count", "System.Int32", OpAccess.Read, null) { DeclaringType = "Leaf" }]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        Assert.Contains(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong")), f => f.Expected.Contains("Leaf::count"));
    }

    [Theory]
    [InlineData("size", true)]
    [InlineData("other", false)]
    public void RequireBothRootAccessorsToUseTheSameInternalStorage(string destination, bool matches)
    {
        using var pe = Compile($$"""
            class Sample
            {
                internal int size, other;
                public int Size { get => size; set => {{destination}} = value; }
            }
            """);
        foreach (var (method, access) in new[] { ("get_Size", OpAccess.Read), ("set_Size", OpAccess.Write) })
        {
            var native = Body(1) with
            {
                Fields = [new(130, "this", "<Size>k__BackingField", "System.Int32", access, null) { DeclaringType = "Sample" }]
            };
            Assert.Equal(matches, FieldParity.Compare(native, 0, pe, Token(pe, method)).Length == 0);
        }
    }

    [Theory]
    [InlineData("first.Value = null;", true)]
    [InlineData("second.Value = null;", false)]
    [InlineData("first = second; first.Value = null;", false)]
    [InlineData("first.Value = second;", false)]
    public void FollowANullStoreThroughAnUnchangedCaptureAndSetter(string assignment, bool matches)
    {
        using var pe = Compile($$"""
            class Entry { public Entry Value { get; set; } }
            class Sample
            {
                System.Func<Entry> Run(Entry first, Entry second, bool reset)
                {
                    if (reset) { {{assignment}} }
                    return () => first;
                }
            }
            """);
        var block = DecodeBlock(128, a => a.mov(__qword_ptr[rdx + 16], 0), []);
        var native = Body(1) with
        {
            Blocks = [block],
            Fields = [new(128, "arg0", "<Value>k__BackingField", "Entry", OpAccess.Write, null) { DeclaringType = "Entry" }]
        };
        var findings = FieldParity.Compare(native, 0, pe, Token(pe, "Run"), abi: new Win64());
        if (matches) Assert.Empty(findings);
        else Assert.Equal("FIELD_WRITE_MISSING", Assert.Single(findings).Code);
    }

    [Fact]
    public void AcceptOnlyTheForwardedStaticReadForAnOpaqueBody()
    {
        using var pe = Compile("""
            class Sample
            {
                static int count, limit;
                int Run() => Compute();
                int Compute() => count;
                int Wrong() => Other();
                int Other() => limit;
            }
            """);
        var native = Body(1) with
        {
            OpaqueHandler = true,
            Fields = [new(130, "static", "count", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" }]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        Assert.Single(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong")));
        var matched = native with { Calls = [new(129, ["Example.dll!Sample::Compute()->System.Int32"])] };
        Assert.Single(FieldParity.Compare(matched, 0, pe, Token(pe, "Run")));
    }

    [Theory]
    [InlineData("first", true)]
    [InlineData("second", false)]
    public void BindAGetterIndependentlyOfAnOpaqueSibling(string receiver, bool matches)
    {
        using var pe = Compile($$"""
            class Node { int count; public int Count => count; }
            class Sample
            {
                Node first, second;
                int Run() => Read();
                int Read() { Touch(); return {{receiver}}.Count; }
                void Touch() { try { System.GC.Collect(); } finally { System.GC.KeepAlive(this); } }
            }
            """);
        var native = Body(1) with
        {
            OpaqueHandler = true,
            Fields = [new(130, "this.first", "count", "System.Int32", OpAccess.Read, null) { DeclaringType = "Node" }]
        };
        Assert.Equal(matches, FieldParity.Compare(native, 0, pe, Token(pe, "Run")).Length == 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RequireAnIntactEnumAddressAcrossScheduledInstructions(bool spill)
    {
        using var pe = Compile("""
            enum Mode { Idle, Busy }
            class Sample
            {
                Mode mode, other;
                string Run(string prefix) => Format(prefix);
                string Format(string prefix) => prefix + mode.ToString();
                string Wrong(string prefix) => Different(prefix);
                string Different(string prefix) => prefix + other.ToString();
            }
            """);
        var before = DecodeBlock(0x1000, a =>
        {
            a.lea(rdx, __[rdi + 16]);
            a.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RCX, new MemoryOperand(Register.RIP, 0x2000L)));
            a.call(0x3000);
            a.mov(rsi, rax);
            a.test(rax, rax);
            a.je(0x1200);
        }, []);
        FieldAccess Store(bool changed)
        {
            var after = DecodeBlock(before.Instructions[^1].NextIP, a =>
            {
                a.mov(r8, __qword_ptr[rax]);
                a.mov(rcx, rax);
                if (spill) a.mov(__qword_ptr[rsp + 64], rbx);
                a.mov(rdx, __qword_ptr[r8 + 0x148]);
                a.call(__qword_ptr[r8 + 0x140]);
                a.mov(rcx, rsi);
                a.mov(rbx, rax);
                a.call(0x4000);
                if (changed) a.mov(rax, rbx);
                else if (spill)
                {
                    a.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.R9, Register.RBX));
                    a.mov(__qword_ptr[rsp + 32], 0);
                }
                else a.xor(r8d, r8d);
                a.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RDX, Register.RBX));
                a.mov(ecx, __dword_ptr[rax]);
                a.mov(__dword_ptr[rdi + 16], ecx);
            }, []);
            var field = new FieldAccess(after.Instructions[^1].IP, "this", "mode", "Mode", OpAccess.Write, null) { DeclaringType = "Sample" };
            return field with
            {
                EnumStringCopyBack = Slice.IsEnumCopyBack(before.Instructions, after.Instructions, field,
                    [new(before.Instructions[1].IP, new(1, 0, "Mode"))], 0x140, 0x3000, 0x4000)
            };
        }

        var native = Body(1) with { Fields = [Store(false)] };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        Assert.Single(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong")));
        Assert.Single(FieldParity.Compare(native with { Fields = [Store(true)] }, 0, pe, Token(pe, "Run")));
    }
}
