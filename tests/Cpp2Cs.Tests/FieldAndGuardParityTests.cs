using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using Iced.Intel;
using Xunit;
using static Cpp2Cs.Tests.AwaitPhaseFixture;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void BindTransitiveFieldReadsAndWritesThroughALargeForwardedBody()
    {
        string steps = string.Concat(Enumerable.Repeat("x = Step(x);", 56));
        using var pe = Compile($$"""
            class Sample
            {
                int input, output;
                void Run(Sample other) => Process(this, true);
                void Wrong(Sample other) => Process(other, false);
                void Process(Sample target, bool add)
                {
                    int x = target.Read();
                    {{steps}}
                    target.Save(add ? x + 1 : x);
                }
                int Step(int n) => n * 3;
                int Read() => input;
                void Save(int n) => output = n;
            }
            """);
        var native = Body(1) with
        {
            Fields = [
                new(130, "this", "input", "System.Int32", OpAccess.Read, null) { DeclaringType = "Sample" },
                new(136, "this", "output", "System.Int32", OpAccess.Write, null) { DeclaringType = "Sample" }
            ]
        };
        Assert.Empty(FieldParity.Compare(native, 0, pe, Token(pe, "Run")));
        Assert.Collection(FieldParity.Compare(native, 0, pe, Token(pe, "Wrong")),
            f => Assert.Equal(("FIELD_MISSING", "HIGH"), (f.Code, f.Severity)),
            f => Assert.Equal(("FIELD_WRITE_MISSING", "HIGH"), (f.Code, f.Severity)));
    }

    [Fact]
    public void RequireTheBoxedEnumAndConstrainedCallOnTheSameFieldForEveryStore()
    {
        using var pe = Compile("""
            enum Mode { Off, On }
            class Sample
            {
                Mode mode, other;
                string Format() => mode.ToString();
                string Wrong() => other.ToString();
            }
            """);
        const ulong box = 0x3000, unbox = 0x4000, slot = 0x140;
        var pack = DecodeBlock(0x1000, a =>
        {
            a.AddInstruction(Instruction.Create(Code.Mov_r64_rm64, Register.RCX, new MemoryOperand(Register.RIP, 0x2000L)));
            a.lea(rdx, __[rdi + 0x10]);
            a.call(box);
            a.mov(rbx, rax);
            a.test(rax, rax);
            a.je(0x1200);
        }, []);
        var copy = DecodeBlock(pack.Instructions[^1].NextIP, a =>
        {
            a.mov(r8, __qword_ptr[rax]);
            a.mov(rcx, rax);
            a.mov(rdx, __qword_ptr[r8 + 0x148]);
            a.call(__qword_ptr[r8 + 0x140]);
            a.mov(rcx, rbx);
            a.mov(rsi, rax);
            a.call(unbox);
            a.mov(ecx, __dword_ptr[rax]);
            a.mov(__dword_ptr[rdi + 0x10], ecx);
        }, []);
        var write = new FieldAccess(copy.Instructions[^1].IP, "this", "mode", "Mode", OpAccess.Write, null) { DeclaringType = "Sample" };
        FieldAccess Store(ulong offset) => write with
        {
            EnumStringCopyBack = Slice.IsEnumCopyBack(pack.Instructions, copy.Instructions, write,
                [new(pack.Start, new(1, 0, "Mode"))], offset, box, unbox)
        };
        Finding[] Compare(string method, params FieldAccess[] fields) =>
            FieldParity.Compare(Body(1) with { Fields = fields }, 0, pe, Token(pe, method));
        Assert.Empty(Compare("Format", Store(slot)));
        foreach (var findings in new[] { Compare("Wrong", Store(slot)), Compare("Format", Store(slot + 16)),
                     Compare("Format", Store(slot), write with { Site = 0x1100, Value = "1" }) })
        {
            var lost = Assert.Single(findings);
            Assert.Equal(("FIELD_WRITE_MISSING", "HIGH"), (lost.Code, lost.Severity));
        }
    }

    const string OptionalObject = """
        namespace UnityEngine
        {
            public class Object
            {
                public static bool operator !=(Object a, Object b) => !ReferenceEquals(a, b);
                public static bool operator ==(Object a, Object b) => ReferenceEquals(a, b);
            }
        }
        class Option : UnityEngine.Object { public bool Ready; public void Use() {} }

        """;

    [Fact]
    public void KeepTheOptionalGuardAcrossAReloadButRejectAnUncheckedPath()
    {
        using var pe = Compile(OptionalObject + """
            class Sample
            {
                Option option;
                string fallback;
                int state;
                void Run()
                {
                    if (option != null && fallback != null) { option.Use(); state = option.Ready ? 1 : 2; }
                    else state = 3;
                }
            }
            """);
        var method = MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff);
        var reader = pe.GetMetadataReader();
        var body = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(method).RelativeVirtualAddress), reader);
        var cil = CilContract.Read(pe, method, decoded: body);
        var native = Body(1) with
        {
            Flow = [
                new(10, [11], [new("taken", 50, []), new("otherwise", 20, [])]),
                new(20, [21], [new("taken", 50, []), new("otherwise", 30, [])]),
                new(30, [31], [new("next", 40, [])]), new(40, [41], []), new(50, [51], [])
            ],
            GuardedTraps = [new(new(11, "this.option", 50, 20, Unity: true), 30)],
            NullTraps = [new(41, "this.option", 40)]
        };
        Assert.Empty(NullFallthroughParity.Compare(native, cil, body, 0));
        var bypass = native with { Flow = [new(1, [2], [new("taken", 40, []), new("otherwise", 10, [])]), .. native.Flow] };
        var replaced = native with { Fields = [new(31, "this", "option", "Option", OpAccess.Write, "null")] };
        foreach (var broken in new[] { bypass, replaced })
        {
            var lost = Assert.Single(NullFallthroughParity.Compare(broken, cil, body, 0));
            Assert.Equal(("NULL_ELSE_FALLTHROUGH", "HIGH"), (lost.Code, lost.Severity));
        }
    }

    [Fact]
    public void DoNotMatchTheGuardToATrapInAnotherIteratorState()
    {
        using var pe = Compile(OptionalObject + """
            class Sample
            {
                static int state;
                static System.Collections.IEnumerator Run(Option item)
                {
                    item.Use();
                    yield return null;
                    if (item != null && item.Ready) state = 1;
                    else state = 2;
                }
                static System.Collections.IEnumerator Wrong(Option item)
                {
                    if (item != null && item.Ready) state = 1;
                    else state = 2;
                    yield return null;
                    item.Use();
                }
            }
            """);
        var dispatch = DecodeBlock(0x1000, a => { a.mov(eax, __dword_ptr[rcx + 16]); a.test(eax, eax); a.je(0x1100); },
            [new("taken", 0x1100, []), new("otherwise", 0x1020, [])]);
        var next = DecodeBlock(0x1020, a => { a.dec(eax); a.je(0x1200); },
            [new("taken", 0x1200, []), new("otherwise", 0x1300, [])]);
        var initial = DecodeBlock(0x1100, a => a.ret(), []);
        var resume = DecodeBlock(0x1200, a => { a.test(al, al); a.je(0x1300); },
            [new("taken", 0x1300, []), new("otherwise", 0x1240, [])]);
        var use = DecodeBlock(0x1240, a => a.ret(), []);
        var end = DecodeBlock(0x1300, a => a.ret(), []);
        var native = NativeMoveNext("Sample+<Run>d__1", "System.Boolean", [dispatch, next, initial, resume, use, end],
            [new(dispatch.Start, "this", "<>1__state", "System.Int32", OpAccess.Read, null)], []) with
        {
            GuardedTraps = [new(new(resume.Instructions[^1].IP, "this.item", end.Start, use.Start, Unity: true), use.Start)],
            NullTraps = [new(initial.Start, "this.item", initial.Start)]
        };
        var (match, decoded) = ReadStateMachineMoveNext(pe, "Run");
        Assert.Empty(NullFallthroughParity.Compare(native, match, decoded, 0));
        var (wrong, changed) = ReadStateMachineMoveNext(pe, "Wrong");
        var lost = Assert.Single(NullFallthroughParity.Compare(native, wrong, changed, 0));
        Assert.Equal(("NULL_ELSE_FALLTHROUGH", "HIGH"), (lost.Code, lost.Severity));
    }
}
