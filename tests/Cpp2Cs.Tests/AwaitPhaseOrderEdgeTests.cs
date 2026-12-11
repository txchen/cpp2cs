using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public class AwaitPhaseOrderEdgeTests
{
    const ulong ImageBase = 0x180000000UL;
    const ulong EntryRip = ImageBase + 0x1000UL;

    static readonly MetadataReference[] References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
    ];

    static PEReader Compile(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "Sample",
            [tree],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        return new PEReader(ImmutableArray.Create(stream.ToArray()));
    }

    static (MethodContract Contract, CilBody Decoded) ReadMoveNext(PEReader pe, string ownerMethodName)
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
            return (CilContract.Read(pe, h, decoded: decoded), decoded);
        }
        throw new InvalidOperationException($"MoveNext for {ownerMethodName} not found.");
    }

    static BasicBlock DecodeBlock(ulong startRip, Action<Assembler> emit, FlowEdge[] edges)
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

    static MethodContract NativeMoveNext(
        string declaringType,
        BasicBlock[] blocks,
        FieldAccess[] fields,
        CallSite[] calls,
        SwitchMap[]? switches = null)
    {
        var flow = blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges)).ToArray();
        return new MethodContract(
            "Sample.dll!0x06000020",
            $"Sample.dll!{declaringType}::MoveNext()->System.Void",
            blocks[0].Start,
            new("Sample.dll", declaringType, 0x06000020, 0, null))
        {
            Flow = flow,
            Blocks = blocks,
            Fields = fields,
            Calls = calls,
            Switches = switches ?? [],
            CompleteExtent = true,
            OpaqueHandler = true
        };
    }

    static MethodContract OneAwaitNative(string phase0Call, string phase1Call, string? extraPhase0Call = null)
    {
        ulong bD = EntryRip;
        ulong bC = EntryRip + 0x40;
        ulong bI = EntryRip + 0x100;
        ulong bS = EntryRip + 0x180;
        ulong bA = EntryRip + 0x200;

        var d = DecodeBlock(bD, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.je(bC); }, [new("taken", bC, []), new("otherwise", bI, [])]);
        var i = DecodeBlock(bI, a => { a.nop(); a.nop(); a.test(al, al); a.jne(bA); }, [new("taken", bA, []), new("otherwise", bS, [])]);
        var s = DecodeBlock(bS, a => { a.mov(__dword_ptr[rcx + 0x10], 0); a.ret(); }, []);
        var c = DecodeBlock(bC, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bA); }, [new("goto", bA, [])]);
        var after = DecodeBlock(bA, a => { a.nop(); a.ret(); }, []);

        List<CallSite> calls = [new(i.Instructions[0].IP, [phase0Call]), new(after.Instructions[0].IP, [phase1Call])];
        if (extraPhase0Call != null)
            calls.Add(new(i.Instructions[1].IP, [extraPhase0Call]));

        return NativeMoveNext(
            "EdgeWorker+<Run>d__1",
            [d, c, i, s, after],
            [
                new(d.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                new(s.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0"),
                new(c.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
            ],
            [.. calls]);
    }

    const string EdgeSource = """
        using System;
        using System.Collections.Generic;
        using System.Threading.Tasks;

        public class BaseRunner
        {
            public virtual void RunStep() { }
        }

        public class DerivedRunner : BaseRunner
        {
            public override void RunStep() { }
        }

        public class EdgeWorker
        {
            public List<int> Items = new();
            public BaseRunner BaseRef = new DerivedRunner();
            public DerivedRunner DerivedRef = new DerivedRunner();

            public void BeforeCall() { }
            public void MidCall() { }
            public void AfterCall() { }
            public void Cleanup() { }

            public async Task AfterTryCatchLeaveInverted()
            {
                try
                {
                    AfterCall();
                }
                catch (InvalidOperationException)
                {
                    Cleanup();
                }
                await Task.Yield();
                foreach (var _ in Items)
                {
                    Cleanup();
                }
                BeforeCall();
            }

            public async Task NestedTryTwoAwaitsMatch()
            {
                try
                {
                    BeforeCall();
                    await Task.Yield();
                    MidCall();
                    await Task.Yield();
                    AfterCall();
                }
                finally
                {
                    Cleanup();
                }
            }

            public async Task NestedTryTwoAwaitsSwapped()
            {
                try
                {
                    BeforeCall();
                    await Task.Yield();
                    AfterCall();
                    await Task.Yield();
                    MidCall();
                }
                finally
                {
                    Cleanup();
                }
            }

            public async Task OuterWorkThenNestedTryMatch()
            {
                BeforeCall();
                try
                {
                    await Task.Yield();
                    MidCall();
                    await Task.Yield();
                    AfterCall();
                }
                finally
                {
                    Cleanup();
                }
            }

            public async Task OuterWorkThenNestedTrySwapped()
            {
                BeforeCall();
                try
                {
                    await Task.Yield();
                    AfterCall();
                    await Task.Yield();
                    MidCall();
                }
                finally
                {
                    Cleanup();
                }
            }

            public async Task VirtualSlotInverted()
            {
                AfterCall();
                await Task.Yield();
                DerivedRef.RunStep();
            }

            public async Task VirtualSlotNonUnique()
            {
                BaseRef.RunStep();
                await Task.Yield();
                DerivedRef.RunStep();
            }
        }
        """;

    [Fact]
    public void FollowsCilLeaveEdgesAndDoesNotTaintNormalBlocksFromCatch()
    {
        using var pe = Compile(EdgeSource);
        var (cand, decoded) = ReadMoveNext(pe, "AfterTryCatchLeaveInverted");
        var native = OneAwaitNative(
            "Sample.dll!EdgeWorker::BeforeCall()->System.Void",
            "Sample.dll!EdgeWorker::AfterCall()->System.Void");

        var findings = AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase);
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, f => f.Expected == "phase 0: Sample.dll!EdgeWorker::BeforeCall()->System.Void" && f.Actual == "phase 1: Sample.dll!EdgeWorker::BeforeCall()->System.Void");
        Assert.Contains(findings, f => f.Expected == "phase 1: Sample.dll!EdgeWorker::AfterCall()->System.Void" && f.Actual == "phase 0: Sample.dll!EdgeWorker::AfterCall()->System.Void");
    }

    [Fact]
    public void ResolvesTwoStageCilDispatchIntoNestedTryFinally()
    {
        using var pe = Compile(EdgeSource);

        ulong bD0 = EntryRip;
        ulong bD1 = EntryRip + 0x20;
        ulong bInit = EntryRip + 0x100;
        ulong bS0 = EntryRip + 0x140;
        ulong bC0 = EntryRip + 0x180;
        ulong bMid = EntryRip + 0x1C0;
        ulong bS1 = EntryRip + 0x200;
        ulong bC1 = EntryRip + 0x240;
        ulong bEnd = EntryRip + 0x280;

        var d0 = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.je(bC0); }, [new("taken", bC0, []), new("otherwise", bD1, [])]);
        var d1 = DecodeBlock(bD1, a => { a.lea(ecx, __[eax - 1]); a.test(ecx, ecx); a.je(bC1); }, [new("taken", bC1, []), new("otherwise", bInit, [])]);
        var init = DecodeBlock(bInit, a => { a.nop(); a.test(al, al); a.jne(bMid); }, [new("taken", bMid, []), new("otherwise", bS0, [])]);
        var s0 = DecodeBlock(bS0, a => { a.mov(__dword_ptr[rcx + 0x10], 0); a.ret(); }, []);
        var c0 = DecodeBlock(bC0, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bMid); }, [new("goto", bMid, [])]);
        var mid = DecodeBlock(bMid, a => { a.nop(); a.test(al, al); a.jne(bEnd); }, [new("taken", bEnd, []), new("otherwise", bS1, [])]);
        var s1 = DecodeBlock(bS1, a => { a.mov(__dword_ptr[rcx + 0x10], 1); a.ret(); }, []);
        var c1 = DecodeBlock(bC1, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bEnd); }, [new("goto", bEnd, [])]);
        var end = DecodeBlock(bEnd, a => { a.nop(); a.ret(); }, []);

        var native = NativeMoveNext(
            "EdgeWorker+<NestedTryTwoAwaitsMatch>d__2",
            [d0, d1, init, s0, c0, mid, s1, c1, end],
            [
                new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                new(s0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0"),
                new(c0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
                new(s1.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "1"),
                new(c1.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
            ],
            [
                new(init.Instructions[0].IP, ["Sample.dll!EdgeWorker::BeforeCall()->System.Void"]),
                new(mid.Instructions[0].IP, ["Sample.dll!EdgeWorker::MidCall()->System.Void"]),
                new(end.Instructions[0].IP, ["Sample.dll!EdgeWorker::AfterCall()->System.Void"]),
            ]);

        var (matchCand, matchDecoded) = ReadMoveNext(pe, "NestedTryTwoAwaitsMatch");
        Assert.Empty(AwaitPhaseOrderParity.Compare(native, matchCand, matchDecoded, ImageBase));

        var (swapCand, swapDecoded) = ReadMoveNext(pe, "NestedTryTwoAwaitsSwapped");
        var findings = AwaitPhaseOrderParity.Compare(native, swapCand, swapDecoded, ImageBase);
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, f => f.Expected == "phase 1: Sample.dll!EdgeWorker::MidCall()->System.Void" && f.Actual == "phase 2: Sample.dll!EdgeWorker::MidCall()->System.Void");
        Assert.Contains(findings, f => f.Expected == "phase 2: Sample.dll!EdgeWorker::AfterCall()->System.Void" && f.Actual == "phase 1: Sample.dll!EdgeWorker::AfterCall()->System.Void");

        // Two-stage dispatch: outer work before try, both states 0 & 1 enter inner try then re-dispatch
        var (twoStageMatch, twoStageMatchDec) = ReadMoveNext(pe, "OuterWorkThenNestedTryMatch");
        Assert.Empty(AwaitPhaseOrderParity.Compare(native, twoStageMatch, twoStageMatchDec, ImageBase));

        var (twoStageSwap, twoStageSwapDec) = ReadMoveNext(pe, "OuterWorkThenNestedTrySwapped");
        var twoStageFindings = AwaitPhaseOrderParity.Compare(native, twoStageSwap, twoStageSwapDec, ImageBase);
        Assert.Equal(2, twoStageFindings.Length);
        Assert.Contains(twoStageFindings, f => f.Expected == "phase 1: Sample.dll!EdgeWorker::MidCall()->System.Void" && f.Actual == "phase 2: Sample.dll!EdgeWorker::MidCall()->System.Void");
        Assert.Contains(twoStageFindings, f => f.Expected == "phase 2: Sample.dll!EdgeWorker::AfterCall()->System.Void" && f.Actual == "phase 1: Sample.dll!EdgeWorker::AfterCall()->System.Void");
    }

    [Fact]
    public void RejectsStaleNativeMemVolatileCallUnrelatedSwitchAndNarrowTest()
    {
        ulong b0 = EntryRip;
        ulong bCont = EntryRip + 0x40;
        ulong bInit = EntryRip + 0x80;
        var cont = DecodeBlock(bCont, a => { a.ret(); }, []);
        var init = DecodeBlock(bInit, a => { a.ret(); }, []);

        // 1. Stale mem cleared when base register RCX is overwritten before cmp [rcx+0x10], 0
        var staleBase = DecodeBlock(b0, a =>
        {
            a.mov(eax, __dword_ptr[rcx + 0x10]);
            a.mov(rcx, rdx);
            a.cmp(__dword_ptr[rcx + 0x10], 0);
            a.je(bCont);
        }, [new("taken", bCont, []), new("otherwise", bInit, [])]);
        Assert.Null(StateDispatch.TryExtractNative(
            NativeMoveNext("EdgeWorker+<S>d__1", [staleBase, cont, init], [new(staleBase.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)], []),
            isAsync: true));

        // 2. Volatile register EAX and volatile mem base RCX cleared across a call
        var afterCall = DecodeBlock(b0, a =>
        {
            a.mov(eax, __dword_ptr[rcx + 0x10]);
            a.call(EntryRip + 0x200);
            a.test(eax, eax);
            a.je(bCont);
        }, [new("taken", bCont, []), new("otherwise", bInit, [])]);
        Assert.Null(StateDispatch.TryExtractNative(
            NativeMoveNext("EdgeWorker+<S>d__1", [afterCall, cont, init], [new(afterCall.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)], []),
            isAsync: true));

        // 3. Narrow 8-bit test al, al must not alias 32-bit state register EAX
        var narrowTest = DecodeBlock(b0, a =>
        {
            a.mov(eax, __dword_ptr[rcx + 0x10]);
            a.test(al, al);
            a.je(bCont);
        }, [new("taken", bCont, []), new("otherwise", bInit, [])]);
        Assert.Null(StateDispatch.TryExtractNative(
            NativeMoveNext("EdgeWorker+<S>d__1", [narrowTest, cont, init], [new(narrowTest.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)], []),
            isAsync: true));

        // 4. Unrelated SwitchMap indexing untracked RBX is rejected; tracked RAX is accepted
        var unrelatedSw = DecodeBlock(b0, a =>
        {
            a.mov(eax, __dword_ptr[rcx + 0x10]);
            a.mov(edx, __dword_ptr[r8 + rbx * 4]);
            a.jmp(rdx);
        }, [new("case", bCont, [0]), new("default", bInit, [])]);
        var unrelatedMap = new SwitchMap(unrelatedSw.Instructions[^1].IP, [new("case", bCont, [0])], bInit);
        Assert.Null(StateDispatch.TryExtractNative(
            NativeMoveNext("EdgeWorker+<S>d__1", [unrelatedSw, cont, init], [new(unrelatedSw.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)], [], [unrelatedMap]),
            isAsync: true));

        var trackedSw = DecodeBlock(b0, a =>
        {
            a.mov(eax, __dword_ptr[rcx + 0x10]);
            a.mov(edx, __dword_ptr[r8 + rax * 4]);
            a.jmp(rdx);
        }, [new("case", bCont, [0]), new("default", bInit, [])]);
        var trackedMap = new SwitchMap(trackedSw.Instructions[^1].IP, [new("case", bCont, [0])], bInit);
        var extracted = StateDispatch.TryExtractNative(
            NativeMoveNext("EdgeWorker+<S>d__1", [trackedSw, cont, init], [new(trackedSw.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)], [], [trackedMap]),
            isAsync: true);
        Assert.NotNull(extracted);
        Assert.Equal(new long[] { -1, 0 }, extracted!.OrderedStates);
    }

    [Fact]
    public void EnforcesSameVirtualSlotUniqueness()
    {
        using var pe = Compile(EdgeSource);
        const string baseRun = "Sample.dll!BaseRunner::RunStep()->System.Void";
        const string derivedRun = "Sample.dll!DerivedRunner::RunStep()->System.Void";
        static bool SameSlot(string a, string b) =>
            (a == baseRun && b == derivedRun) || (a == derivedRun && b == baseRun);

        // Unique virtual-slot family detects phase inversion (native devirtualized to DerivedRunner, CIL calls BaseRunner)
        var (invCand, invDecoded) = ReadMoveNext(pe, "VirtualSlotInverted");
        var uniqueNative = OneAwaitNative(derivedRun, "Sample.dll!EdgeWorker::AfterCall()->System.Void");
        var findings = AwaitPhaseOrderParity.Compare(uniqueNative, invCand, invDecoded, ImageBase, SameSlot);
        Assert.Contains(findings, f => f.Expected == $"phase 0: {derivedRun}" && f.Actual == $"phase 1: {derivedRun}");

        // Non-unique virtual-slot family in candidate (two calls in the same virtual-slot family across phases) must NOT mismatch
        var (nonUniqueCand, nonUniqueDecoded) = ReadMoveNext(pe, "VirtualSlotNonUnique");
        var nonUniqueNative = OneAwaitNative(derivedRun, "Sample.dll!EdgeWorker::AfterCall()->System.Void");
        Assert.Empty(AwaitPhaseOrderParity.Compare(nonUniqueNative, nonUniqueCand, nonUniqueDecoded, ImageBase, SameSlot));

        // Non-unique virtual-slot family in native (both DerivedRunner.RunStep and BaseRunner.RunStep in phase 0) must NOT match via fallback
        var dupNative = OneAwaitNative(derivedRun, "Sample.dll!EdgeWorker::AfterCall()->System.Void", extraPhase0Call: baseRun);
        var dupFindings = AwaitPhaseOrderParity.Compare(dupNative, invCand, invDecoded, ImageBase, SameSlot);
        Assert.DoesNotContain(dupFindings, f => f.Expected.Contains(derivedRun, StringComparison.Ordinal));
    }
}
