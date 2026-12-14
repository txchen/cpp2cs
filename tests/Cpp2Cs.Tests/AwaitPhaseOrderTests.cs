using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static Iced.Intel.AssemblerRegisters;

namespace Cpp2Cs.Tests;

public class AwaitPhaseOrderTests
{
    const ulong ImageBase = 0x180000000UL;
    const ulong EntryRip = ImageBase + 0x1000UL;

    static readonly MetadataReference[] References =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p))
    ];

    static PEReader Compile(string source, bool optimize = true)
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

    static (MethodContract Contract, CilBody Decoded) ReadStateMachineMoveNext(PEReader pe, string ownerMethodName)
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
        string returnType,
        BasicBlock[] blocks,
        FieldAccess[] fields,
        CallSite[] calls,
        SwitchMap[]? switches = null)
    {
        var flow = blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges)).ToArray();
        return new MethodContract(
            "Sample.dll!0x06000010",
            $"Sample.dll!{declaringType}::MoveNext()->{returnType}",
            blocks[0].Start,
            new("Sample.dll", declaringType, 0x06000010, 0, null))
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

    static MethodContract BuildOneAwaitNative(
        bool continuationAtLowerRva,
        string phase0Call,
        string phase1Call,
        string? phase0FieldWrite = null,
        string? phase1FieldWrite = null,
        bool includeFastPathFallthrough = true)
    {
        // Layout with optional lower-RVA continuation block (simulating MSVC/IL2CPP PGO/cold layout)
        ulong bDispatch = EntryRip;
        ulong bCont = continuationAtLowerRva ? EntryRip + 0x40 : EntryRip + 0x100;
        ulong bInit = continuationAtLowerRva ? EntryRip + 0x100 : EntryRip + 0x40;
        ulong bSuspend = EntryRip + 0x180;
        ulong bAfter = EntryRip + 0x200;

        var dispatchBlk = DecodeBlock(bDispatch, a =>
        {
            a.mov(eax, __dword_ptr[rcx + 0x10]);
            a.test(eax, eax);
            a.je(bCont);
        }, [new("taken", bCont, []), new("otherwise", bInit, [])]);
        ulong stateReadIp = dispatchBlk.Instructions[0].IP;

        var initBlk = DecodeBlock(bInit, a =>
        {
            a.nop();
            a.nop();
            a.test(al, al);
            a.jne(bAfter);
        }, includeFastPathFallthrough
            ? [new("taken", bAfter, []), new("otherwise", bSuspend, [])]
            : [new("next", bSuspend, [])]);

        var suspendBlk = DecodeBlock(bSuspend, a =>
        {
            a.mov(__dword_ptr[rcx + 0x10], 0);
            a.ret();
        }, []);

        var contBlk = DecodeBlock(bCont, a =>
        {
            a.mov(__dword_ptr[rcx + 0x10], -1);
            a.jmp(bAfter);
        }, [new("goto", bAfter, [])]);

        var afterBlk = DecodeBlock(bAfter, a =>
        {
            a.nop();
            a.nop();
            a.ret();
        }, []);

        List<FieldAccess> fields =
        [
            new(stateReadIp, "this", "<>1__state", "System.Int32", OpAccess.Read, null) { DeclaringType = "Worker+<Run>d__1" },
            new(suspendBlk.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0") { DeclaringType = "Worker+<Run>d__1" },
            new(contBlk.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1") { DeclaringType = "Worker+<Run>d__1" },
        ];
        if (phase0FieldWrite != null)
            fields.Add(new(initBlk.Instructions[1].IP, "this.<>4__this", phase0FieldWrite, "System.Boolean", OpAccess.Write, "true") { DeclaringType = "Worker" });
        if (phase1FieldWrite != null)
            fields.Add(new(afterBlk.Instructions[1].IP, "this.<>4__this", phase1FieldWrite, "System.Boolean", OpAccess.Write, "true") { DeclaringType = "Worker" });

        List<CallSite> calls =
        [
            new(initBlk.Instructions[0].IP, [phase0Call]),
            new(afterBlk.Instructions[0].IP, [phase1Call]),
        ];

        return NativeMoveNext("Worker+<Run>d__1", "System.Void", [dispatchBlk, contBlk, initBlk, suspendBlk, afterBlk], [.. fields], [.. calls]);
    }

    const string AsyncFixtureSource = """
        using System.Collections;
        using System.Threading.Tasks;

        public class Worker
        {
            public bool Ready;
            public bool Running;
            public int StepCount;

            public void BeforeCall() { }
            public void MidCall() { }
            public void AfterCall() { }
            public void Cleanup() { }

            public async Task MatchingOneAwait()
            {
                BeforeCall();
                await Task.Yield();
                AfterCall();
                Ready = true;
            }

            public async Task InvertedCalls()
            {
                AfterCall();
                await Task.Yield();
                BeforeCall();
            }

            public async Task InvertedFieldWrite()
            {
                BeforeCall();
                Ready = true;
                await Task.Yield();
                AfterCall();
            }

            public async Task MultiAwaitMatch()
            {
                BeforeCall();
                await Task.Yield();
                MidCall();
                await Task.Yield();
                AfterCall();
            }

            public async Task MultiAwaitSwapped()
            {
                BeforeCall();
                await Task.Yield();
                AfterCall();
                await Task.Yield();
                MidCall();
            }

            public async Task LoopStraddlingAwait()
            {
                while (Running)
                {
                    BeforeCall();
                    StepCount++;
                    await Task.Yield();
                }
                AfterCall();
            }

            public async Task SharedCallTwoPhases()
            {
                BeforeCall();
                await Task.Yield();
                BeforeCall();
                AfterCall();
            }

            public async Task TryFinallyCleanup()
            {
                try
                {
                    BeforeCall();
                    await Task.Yield();
                    AfterCall();
                }
                finally
                {
                    Cleanup();
                }
            }

            public IEnumerator IteratorMatch()
            {
                BeforeCall();
                yield return null;
                AfterCall();
            }

            public IEnumerator IteratorInverted()
            {
                AfterCall();
                yield return null;
                BeforeCall();
            }
        }
        """;

    [CatalogTheory]
    [InlineData("AWAIT_PHASE_ORDER_MISMATCH")]
    public void DetectsPreAndPostAwaitCallInversion(string code)
    {
        using var pe = Compile(AsyncFixtureSource);
        var (cand, decoded) = ReadStateMachineMoveNext(pe, "InvertedCalls");
        var native = BuildOneAwaitNative(
            continuationAtLowerRva: true,
            phase0Call: "Sample.dll!Worker::BeforeCall()->System.Void",
            phase1Call: "Sample.dll!Worker::AfterCall()->System.Void");

        var findings = AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase);
        Assert.Equal(2, findings.Length);
        Assert.All(findings, f => { Assert.Equal(code, f.Code); Assert.Equal("HIGH", f.Severity); });
        Assert.Contains(findings, f => f.Expected == "phase 0: Sample.dll!Worker::BeforeCall()->System.Void" && f.Actual == "phase 1: Sample.dll!Worker::BeforeCall()->System.Void");
        Assert.Contains(findings, f => f.Expected == "phase 1: Sample.dll!Worker::AfterCall()->System.Void" && f.Actual == "phase 0: Sample.dll!Worker::AfterCall()->System.Void");
    }

    [Fact]
    public void DetectsHoistedThisFieldWriteInversion()
    {
        using var pe = Compile(AsyncFixtureSource);
        var (cand, decoded) = ReadStateMachineMoveNext(pe, "InvertedFieldWrite");
        var native = BuildOneAwaitNative(
            continuationAtLowerRva: true,
            phase0Call: "Sample.dll!Worker::BeforeCall()->System.Void",
            phase1Call: "Sample.dll!Worker::AfterCall()->System.Void",
            phase1FieldWrite: "Ready");

        var finding = Assert.Single(AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase));
        Assert.Equal("AWAIT_PHASE_ORDER_MISMATCH", finding.Code);
        Assert.Equal("phase 1: Worker::Ready", finding.Expected);
        Assert.Equal("phase 0: Worker::Ready", finding.Actual);
    }

    [Fact]
    public void DetectsMultiAwaitPhase1VsPhase2Swap()
    {
        using var pe = Compile(AsyncFixtureSource);
        var (cand, decoded) = ReadStateMachineMoveNext(pe, "MultiAwaitSwapped");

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
        var d1 = DecodeBlock(bD1, a => { a.dec(eax); a.je(bC1); }, [new("taken", bC1, []), new("otherwise", bInit, [])]);
        var init = DecodeBlock(bInit, a => { a.nop(); a.test(al, al); a.jne(bMid); }, [new("taken", bMid, []), new("otherwise", bS0, [])]);
        var s0 = DecodeBlock(bS0, a => { a.mov(__dword_ptr[rcx + 0x10], 0); a.ret(); }, []);
        var c0 = DecodeBlock(bC0, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bMid); }, [new("goto", bMid, [])]);
        var mid = DecodeBlock(bMid, a => { a.nop(); a.test(al, al); a.jne(bEnd); }, [new("taken", bEnd, []), new("otherwise", bS1, [])]);
        var s1 = DecodeBlock(bS1, a => { a.mov(__dword_ptr[rcx + 0x10], 1); a.ret(); }, []);
        var c1 = DecodeBlock(bC1, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bEnd); }, [new("goto", bEnd, [])]);
        var end = DecodeBlock(bEnd, a => { a.nop(); a.ret(); }, []);

        var native = NativeMoveNext(
            "Worker+<MultiAwaitMatch>d__3",
            "System.Void",
            [d0, d1, init, s0, c0, mid, s1, c1, end],
            [
                new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                new(s0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0"),
                new(c0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
                new(s1.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "1"),
                new(c1.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
            ],
            [
                new(init.Instructions[0].IP, ["Sample.dll!Worker::BeforeCall()->System.Void"]),
                new(mid.Instructions[0].IP, ["Sample.dll!Worker::MidCall()->System.Void"]),
                new(end.Instructions[0].IP, ["Sample.dll!Worker::AfterCall()->System.Void"]),
            ]);

        var findings = AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase);
        Assert.Equal(2, findings.Length);
        Assert.Contains(findings, f => f.Expected == "phase 1: Sample.dll!Worker::MidCall()->System.Void" && f.Actual == "phase 2: Sample.dll!Worker::MidCall()->System.Void");
        Assert.Contains(findings, f => f.Expected == "phase 2: Sample.dll!Worker::AfterCall()->System.Void" && f.Actual == "phase 1: Sample.dll!Worker::AfterCall()->System.Void");

        // Matching multi-await produces zero findings
        var (matchCand, matchDecoded) = ReadStateMachineMoveNext(pe, "MultiAwaitMatch");
        Assert.Empty(AwaitPhaseOrderParity.Compare(native, matchCand, matchDecoded, ImageBase));
    }

    [Fact]
    public void DetectsIteratorYieldReturnInversionAndAllowsMatchingIterator()
    {
        using var pe = Compile(AsyncFixtureSource);

        ulong bD0 = EntryRip;
        ulong bD1 = EntryRip + 0x20;
        ulong bDef = EntryRip + 0x40;
        ulong bState1 = EntryRip + 0x60; // lower RVA than state 0
        ulong bState0 = EntryRip + 0x100;

        var d0 = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.je(bState0); }, [new("taken", bState0, []), new("otherwise", bD1, [])]);
        var d1 = DecodeBlock(bD1, a => { a.dec(eax); a.je(bState1); }, [new("taken", bState1, []), new("otherwise", bDef, [])]);
        var def = DecodeBlock(bDef, a => { a.xor(eax, eax); a.ret(); }, []);
        var s0 = DecodeBlock(bState0, a => { a.nop(); a.mov(__dword_ptr[rcx + 0x10], 1); a.mov(al, 1); a.ret(); }, []);
        var s1 = DecodeBlock(bState1, a => { a.nop(); a.mov(__dword_ptr[rcx + 0x10], -1); a.xor(eax, eax); a.ret(); }, []);

        var native = NativeMoveNext(
            "Worker+<IteratorMatch>d__7",
            "System.Boolean",
            [d0, d1, def, s1, s0],
            [
                new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                new(s0.Instructions[1].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "1"),
                new(s1.Instructions[1].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
            ],
            [
                new(s0.Instructions[0].IP, ["Sample.dll!Worker::BeforeCall()->System.Void"]),
                new(s1.Instructions[0].IP, ["Sample.dll!Worker::AfterCall()->System.Void"]),
            ]);

        var (matchCand, matchDecoded) = ReadStateMachineMoveNext(pe, "IteratorMatch");
        Assert.Empty(AwaitPhaseOrderParity.Compare(native, matchCand, matchDecoded, ImageBase));

        var (invCand, invDecoded) = ReadStateMachineMoveNext(pe, "IteratorInverted");
        var findings = AwaitPhaseOrderParity.Compare(native, invCand, invDecoded, ImageBase);
        Assert.Equal(2, findings.Length);
        Assert.All(findings, f => Assert.Equal("AWAIT_PHASE_ORDER_MISMATCH", f.Code));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AllowsMatchingAsyncWithLowerRvaContinuationAndFastPath(bool optimize)
    {
        using var pe = Compile(AsyncFixtureSource, optimize);
        var (cand, decoded) = ReadStateMachineMoveNext(pe, "MatchingOneAwait");
        var native = BuildOneAwaitNative(
            continuationAtLowerRva: true,
            phase0Call: "Sample.dll!Worker::BeforeCall()->System.Void",
            phase1Call: "Sample.dll!Worker::AfterCall()->System.Void",
            phase1FieldWrite: "Ready",
            includeFastPathFallthrough: true);

        Assert.Empty(AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase));
    }

    [Fact]
    public void ExcludesCrossAwaitLoopSharedCallAndTryFinallyCleanup()
    {
        using var pe = Compile(AsyncFixtureSource);

        // 1. Cross-await while loop: BeforeCall() and StepCount++ straddle await -> excluded
        {
            var (cand, decoded) = ReadStateMachineMoveNext(pe, "LoopStraddlingAwait");
            ulong bD0 = EntryRip;
            ulong bLoopHdr = EntryRip + 0x40;
            ulong bLoopBody = EntryRip + 0x80;
            ulong bSuspend = EntryRip + 0xC0;
            ulong bCont = EntryRip + 0x100;
            ulong bExit = EntryRip + 0x140;

            var d0 = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.je(bCont); }, [new("taken", bCont, []), new("otherwise", bLoopHdr, [])]);
            var loopHdr = DecodeBlock(bLoopHdr, a => { a.test(al, al); a.je(bExit); }, [new("taken", bExit, []), new("otherwise", bLoopBody, [])]);
            var loopBody = DecodeBlock(bLoopBody, a => { a.nop(); a.nop(); a.test(al, al); a.jne(bLoopHdr); }, [new("taken", bLoopHdr, []), new("otherwise", bSuspend, [])]);
            var suspend = DecodeBlock(bSuspend, a => { a.mov(__dword_ptr[rcx + 0x10], 0); a.ret(); }, []);
            var cont = DecodeBlock(bCont, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bLoopHdr); }, [new("goto", bLoopHdr, [])]);
            var exit = DecodeBlock(bExit, a => { a.nop(); a.ret(); }, []);

            var native = NativeMoveNext(
                "Worker+<LoopStraddlingAwait>d__5",
                "System.Void",
                [d0, loopHdr, loopBody, suspend, cont, exit],
                [
                    new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                    new(loopBody.Instructions[1].IP, "this.<>4__this", "StepCount", "System.Int32", OpAccess.Write, null) { DeclaringType = "Worker" },
                    new(suspend.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0"),
                    new(cont.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
                ],
                [
                    new(loopBody.Instructions[0].IP, ["Sample.dll!Worker::BeforeCall()->System.Void"]),
                    new(exit.Instructions[0].IP, ["Sample.dll!Worker::AfterCall()->System.Void"]),
                ]);
            Assert.Empty(AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase));
        }

        // 2. Anchor called in two phases is excluded
        {
            var (cand, decoded) = ReadStateMachineMoveNext(pe, "SharedCallTwoPhases");
            var native = BuildOneAwaitNative(
                continuationAtLowerRva: true,
                phase0Call: "Sample.dll!Worker::BeforeCall()->System.Void",
                phase1Call: "Sample.dll!Worker::AfterCall()->System.Void");
            Assert.Empty(AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase));
        }

        // 3. try/finally cleanup block is excluded
        {
            var (cand, decoded) = ReadStateMachineMoveNext(pe, "TryFinallyCleanup");
            var native = BuildOneAwaitNative(
                continuationAtLowerRva: true,
                phase0Call: "Sample.dll!Worker::Cleanup()->System.Void",
                phase1Call: "Sample.dll!Worker::AfterCall()->System.Void");
            Assert.Empty(AwaitPhaseOrderParity.Compare(native, cand, decoded, ImageBase));
        }
    }

    [Fact]
    public void ClassifiesPhasesViaJneDispatchAndFlagReuseWhenResumeIsAtLowerRva()
    {
        using var pe = Compile(AsyncFixtureSource);

        // 1. Single-await with `jne` dispatch: fallthrough (lower RVA) is state == 0 resume, taken (higher RVA) is state == -1 setup
        {
            ulong bEntry = EntryRip + 0x80;
            ulong bCont = EntryRip + 0x20; // lower RVA than entry AND setup!
            ulong bAfter = EntryRip + 0x50;
            ulong bInit = EntryRip + 0x120;
            ulong bSuspend = EntryRip + 0x160;

            var entryBlk = DecodeBlock(bEntry, a =>
            {
                a.mov(eax, __dword_ptr[rcx + 0x10]);
                a.test(eax, eax);
                a.jne(bInit);
            }, [new("taken", bInit, []), new("otherwise", bCont, [])]);
            var contBlk = DecodeBlock(bCont, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bAfter); }, [new("goto", bAfter, [])]);
            var afterBlk = DecodeBlock(bAfter, a => { a.nop(); a.nop(); a.ret(); }, []);
            var initBlk = DecodeBlock(bInit, a => { a.nop(); a.test(al, al); a.jne(bAfter); }, [new("taken", bAfter, []), new("otherwise", bSuspend, [])]);
            var suspendBlk = DecodeBlock(bSuspend, a => { a.mov(__dword_ptr[rcx + 0x10], 0); a.ret(); }, []);

            // Deliberately place lower-RVA continuation blocks FIRST in Blocks array (matching PhysicalMethods sorted-by-IP order)
            var blocks = new[] { contBlk, afterBlk, entryBlk, initBlk, suspendBlk };
            var flow = blocks.Select(b => new ContractBlock(b.Start, [.. b.Instructions.Select(i => i.IP)], b.Edges)).ToArray();
            var native = new MethodContract(
                "Sample.dll!0x06000010",
                "Sample.dll!Worker+<MatchingOneAwait>d__1::MoveNext()->System.Void",
                bEntry,
                new("Sample.dll", "Worker+<MatchingOneAwait>d__1", 0x06000010, 0, null))
            {
                Flow = flow,
                Blocks = blocks,
                Fields =
                [
                    new(entryBlk.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                    new(suspendBlk.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0"),
                    new(contBlk.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
                    new(afterBlk.Instructions[1].IP, "this.<>4__this", "Ready", "System.Boolean", OpAccess.Write, "true") { DeclaringType = "Worker" },
                ],
                Calls =
                [
                    new(initBlk.Instructions[0].IP, ["Sample.dll!Worker::BeforeCall()->System.Void"]),
                    new(afterBlk.Instructions[0].IP, ["Sample.dll!Worker::AfterCall()->System.Void"]),
                ],
                CompleteExtent = true,
                OpaqueHandler = true
            };

            var (matchCand, matchDecoded) = ReadStateMachineMoveNext(pe, "MatchingOneAwait");
            Assert.Empty(AwaitPhaseOrderParity.Compare(native, matchCand, matchDecoded, ImageBase));

            var (invCand, invDecoded) = ReadStateMachineMoveNext(pe, "InvertedCalls");
            var invFindings = AwaitPhaseOrderParity.Compare(native, invCand, invDecoded, ImageBase);
            Assert.Equal(2, invFindings.Length);
            Assert.All(invFindings, f => Assert.Equal("AWAIT_PHASE_ORDER_MISMATCH", f.Code));
        }

        // 2. Multi-await with `test eax, eax; jne bNotZero` where `bNotZero` reuses RFLAGS via `jg bCheck1` before falling through to initial `state == -1`
        {
            ulong bD0 = EntryRip;
            ulong bC0 = EntryRip + 0x20; // lower RVA than bInit
            ulong bNotZero = EntryRip + 0x40;
            ulong bCheck1 = EntryRip + 0x60;
            ulong bInit = EntryRip + 0x100;
            ulong bS0 = EntryRip + 0x140;
            ulong bMid = EntryRip + 0x180;
            ulong bS1 = EntryRip + 0x1C0;
            ulong bC1 = EntryRip + 0x200;
            ulong bEnd = EntryRip + 0x240;

            var d0 = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.jne(bNotZero); }, [new("taken", bNotZero, []), new("otherwise", bC0, [])]);
            var notZero = DecodeBlock(bNotZero, a => { a.jg(bCheck1); }, [new("taken", bCheck1, []), new("otherwise", bInit, [])]);
            var check1 = DecodeBlock(bCheck1, a => { a.cmp(eax, 1); a.je(bC1); }, [new("taken", bC1, []), new("otherwise", bInit, [])]);
            var init = DecodeBlock(bInit, a => { a.nop(); a.test(al, al); a.jne(bMid); }, [new("taken", bMid, []), new("otherwise", bS0, [])]);
            var s0 = DecodeBlock(bS0, a => { a.mov(__dword_ptr[rcx + 0x10], 0); a.ret(); }, []);
            var c0 = DecodeBlock(bC0, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bMid); }, [new("goto", bMid, [])]);
            var mid = DecodeBlock(bMid, a => { a.nop(); a.test(al, al); a.jne(bEnd); }, [new("taken", bEnd, []), new("otherwise", bS1, [])]);
            var s1 = DecodeBlock(bS1, a => { a.mov(__dword_ptr[rcx + 0x10], 1); a.ret(); }, []);
            var c1 = DecodeBlock(bC1, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bEnd); }, [new("goto", bEnd, [])]);
            var end = DecodeBlock(bEnd, a => { a.nop(); a.ret(); }, []);

            var native = NativeMoveNext(
                "Worker+<MultiAwaitMatch>d__3",
                "System.Void",
                [d0, c0, notZero, check1, init, s0, mid, s1, c1, end],
                [
                    new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                    new(s0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0"),
                    new(c0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
                    new(s1.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "1"),
                    new(c1.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
                ],
                [
                    new(init.Instructions[0].IP, ["Sample.dll!Worker::BeforeCall()->System.Void"]),
                    new(mid.Instructions[0].IP, ["Sample.dll!Worker::MidCall()->System.Void"]),
                    new(end.Instructions[0].IP, ["Sample.dll!Worker::AfterCall()->System.Void"]),
                ]);

            var (matchCand, matchDecoded) = ReadStateMachineMoveNext(pe, "MultiAwaitMatch");
            Assert.Empty(AwaitPhaseOrderParity.Compare(native, matchCand, matchDecoded, ImageBase));

            var (swapCand, swapDecoded) = ReadStateMachineMoveNext(pe, "MultiAwaitSwapped");
            var findings = AwaitPhaseOrderParity.Compare(native, swapCand, swapDecoded, ImageBase);
            Assert.Equal(2, findings.Length);
            Assert.All(findings, f => Assert.Equal("AWAIT_PHASE_ORDER_MISMATCH", f.Code));
        }
    }

    [Fact]
    public void ResolvesSecondaryStateTestAvoidsDoubleJumpTableShiftAndInvalidatesOverlappingSpill()
    {
        using var pe = Compile(AsyncFixtureSource);

        // 1. Secondary state test on provisional state-0 target (e.g., closure alloc before shared re-test)
        {
            ulong bD0 = EntryRip;
            ulong bAlloc = EntryRip + 0x20;
            ulong bShared = EntryRip + 0x40;
            ulong bResume0 = EntryRip + 0x60;
            ulong bAfter = EntryRip + 0x90;
            ulong bSetup = EntryRip + 0x100;
            ulong bSuspend = EntryRip + 0x140;

            var d0 = DecodeBlock(bD0, a => { a.mov(r14d, __dword_ptr[rcx + 0x10]); a.test(r14d, r14d); a.je(bShared); }, [new("taken", bShared, []), new("otherwise", bAlloc, [])]);
            var alloc = DecodeBlock(bAlloc, a => { a.nop(); }, [new("next", bShared, [])]);
            var shared = DecodeBlock(bShared, a => { a.test(r14d, r14d); a.jne(bSetup); }, [new("taken", bSetup, []), new("otherwise", bResume0, [])]);
            var resume0 = DecodeBlock(bResume0, a => { a.mov(__dword_ptr[rcx + 0x10], -1); a.jmp(bAfter); }, [new("goto", bAfter, [])]);
            var after = DecodeBlock(bAfter, a => { a.nop(); a.nop(); a.ret(); }, []);
            var setup = DecodeBlock(bSetup, a => { a.nop(); a.test(al, al); a.jne(bAfter); }, [new("taken", bAfter, []), new("otherwise", bSuspend, [])]);
            var suspend = DecodeBlock(bSuspend, a => { a.mov(__dword_ptr[rcx + 0x10], 0); a.ret(); }, []);

            var native = NativeMoveNext(
                "Worker+<MatchingOneAwait>d__1",
                "System.Void",
                [d0, alloc, shared, resume0, after, setup, suspend],
                [
                    new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null),
                    new(suspend.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "0"),
                    new(resume0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Write, "-1"),
                    new(after.Instructions[1].IP, "this.<>4__this", "Ready", "System.Boolean", OpAccess.Write, "true") { DeclaringType = "Worker" },
                ],
                [
                    new(setup.Instructions[0].IP, ["Sample.dll!Worker::BeforeCall()->System.Void"]),
                    new(after.Instructions[0].IP, ["Sample.dll!Worker::AfterCall()->System.Void"]),
                ]);

            var (matchCand, matchDecoded) = ReadStateMachineMoveNext(pe, "MatchingOneAwait");
            Assert.Empty(AwaitPhaseOrderParity.Compare(native, matchCand, matchDecoded, ImageBase));
            var (invCand, invDecoded) = ReadStateMachineMoveNext(pe, "InvertedCalls");
            Assert.Equal(2, AwaitPhaseOrderParity.Compare(native, invCand, invDecoded, ImageBase).Length);
        }

        // 2. Jump table already normalized by PhysicalMethods across linear fallthrough must NOT be shifted a second time
        {
            ulong bD0 = EntryRip;
            ulong bC0 = EntryRip + 0x40;
            ulong bC1 = EntryRip + 0x80;
            ulong bC2 = EntryRip + 0xC0;
            ulong bInit = EntryRip + 0x100;

            var d0Raw = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.sub(eax, 1); a.je(bC1); }, []);
            ulong bSw = d0Raw.Instructions[^1].NextIP;
            var d0 = d0Raw with { Edges = [new("taken", bC1, []), new("otherwise", bSw, [])] };
            var swBlk = DecodeBlock(bSw, a => { a.cmp(eax, 1); a.mov(edx, __dword_ptr[r8 + rax * 4]); a.jmp(rdx); }, [new("case", bC1, [1]), new("case", bC2, [2])]);
            var c0 = DecodeBlock(bC0, a => a.ret(), []);
            var c1 = DecodeBlock(bC1, a => a.ret(), []);
            var c2 = DecodeBlock(bC2, a => a.ret(), []);
            var init = DecodeBlock(bInit, a => a.ret(), []);

            var swMap = new SwitchMap(swBlk.Instructions[^1].IP, [new("case", bC1, [1]), new("case", bC2, [2])], bInit);
            var native = NativeMoveNext(
                "Worker+<Run>d__1",
                "System.Void",
                [d0, swBlk, c0, c1, c2, init],
                [new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)],
                [],
                switches: [swMap]);

            var dispatch = StateDispatch.TryExtractNative(native, isAsync: true);
            Assert.NotNull(dispatch);
            Assert.Equal([-1L, 1L, 2L], dispatch!.OrderedStates);
            Assert.Equal(bC1, dispatch.Entries[1]);
            Assert.Equal(bC2, dispatch.Entries[2]);
            Assert.False(dispatch.Entries.ContainsKey(3));
        }

        // 3. Overlapping byte write at [rsp+0x21] must invalidate 4-byte state spill at [rsp+0x20]
        {
            ulong bD0 = EntryRip;
            ulong bCont = EntryRip + 0x60;
            ulong bInit = EntryRip + 0xA0;

            var d0 = DecodeBlock(bD0, a =>
            {
                a.mov(eax, __dword_ptr[rcx + 0x10]);
                a.mov(__dword_ptr[rsp + 0x20], eax);
                a.xor(eax, eax); // clobber eax
                a.mov(__byte_ptr[rsp + 0x21], 1); // overlaps [rsp+0x20..0x24)!
                a.cmp(__dword_ptr[rsp + 0x20], 0);
                a.je(bCont);
            }, [new("taken", bCont, []), new("otherwise", bInit, [])]);
            var cont = DecodeBlock(bCont, a => a.ret(), []);
            var init = DecodeBlock(bInit, a => a.ret(), []);

            var native = NativeMoveNext(
                "Worker+<Run>d__1",
                "System.Void",
                [d0, cont, init],
                [new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)],
                []);

            Assert.Null(StateDispatch.TryExtractNative(native, isAsync: true));
        }

        // 4. Secondary dispatch exact unsigned borrow flag semantics: state 0 with 'sub eax, 1; jb target' MUST take jb (CF=1)!
        {
            ulong bD0 = EntryRip;
            ulong bSec = EntryRip + 0x40;
            ulong bTaken = EntryRip + 0x80;
            ulong bFall = EntryRip + 0xC0;
            ulong bInit = EntryRip + 0x100;

            var d0 = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.je(bSec); }, [new("taken", bSec, []), new("otherwise", bInit, [])]);
            var sec = DecodeBlock(bSec, a => { a.sub(eax, 1); a.jb(bTaken); }, [new("taken", bTaken, []), new("otherwise", bFall, [])]);
            var taken = DecodeBlock(bTaken, a => a.ret(), []);
            var fall = DecodeBlock(bFall, a => a.ret(), []);
            var init = DecodeBlock(bInit, a => a.ret(), []);

            var native = NativeMoveNext(
                "Worker+<Run>d__1",
                "System.Void",
                [d0, sec, taken, fall, init],
                [new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)],
                []);

            var dispatch = StateDispatch.TryExtractNative(native, isAsync: true);
            Assert.NotNull(dispatch);
            Assert.Equal(bTaken, dispatch!.Entries[0]);
            Assert.Equal(bInit, dispatch.Entries[-1]);
        }

        // 5. Secondary dispatch exact add carry flag semantics: state 0 with 'add eax, -1; jb target' has NO unsigned carry (CF=0 -> fallthrough)!
        {
            ulong bD0 = EntryRip;
            ulong bSec = EntryRip + 0x40;
            ulong bTaken = EntryRip + 0x80;
            ulong bFall = EntryRip + 0xC0;
            ulong bInit = EntryRip + 0x100;

            var d0 = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.je(bSec); }, [new("taken", bSec, []), new("otherwise", bInit, [])]);
            var sec = DecodeBlock(bSec, a => { a.add(eax, -1); a.jb(bTaken); }, [new("taken", bTaken, []), new("otherwise", bFall, [])]);
            var taken = DecodeBlock(bTaken, a => a.ret(), []);
            var fall = DecodeBlock(bFall, a => a.ret(), []);
            var init = DecodeBlock(bInit, a => a.ret(), []);

            var native = NativeMoveNext(
                "Worker+<Run>d__1",
                "System.Void",
                [d0, sec, taken, fall, init],
                [new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)],
                []);

            var dispatch = StateDispatch.TryExtractNative(native, isAsync: true);
            Assert.NotNull(dispatch);
            Assert.Equal(bFall, dispatch!.Entries[0]);
        }

        // 6. Unmodeled rsp write ('mov rsp, rbp' and 'xchg rsp, rbp') MUST clear tracked StackSpill entries!
        foreach (bool useXchg in new[] { false, true })
        {
            ulong bD0 = EntryRip;
            ulong bCont = EntryRip + 0x60;
            ulong bInit = EntryRip + 0xA0;

            var d0 = DecodeBlock(bD0, a =>
            {
                a.mov(eax, __dword_ptr[rcx + 0x10]);
                a.mov(__dword_ptr[rsp + 0x20], eax);
                a.xor(eax, eax);
                if (useXchg) a.xchg(rsp, rbp);
                else a.mov(rsp, rbp);
                a.cmp(__dword_ptr[rsp + 0x20], 0);
                a.je(bCont);
            }, [new("taken", bCont, []), new("otherwise", bInit, [])]);
            var cont = DecodeBlock(bCont, a => a.ret(), []);
            var init = DecodeBlock(bInit, a => a.ret(), []);

            var native = NativeMoveNext(
                "Worker+<Run>d__1",
                "System.Void",
                [d0, cont, init],
                [new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)],
                []);

            Assert.Null(StateDispatch.TryExtractNative(native, isAsync: true));
        }

        // 7. 32-bit zero-extension semantics: state 0 with 'sub eax, 1; test rax, rax; js target' has RAX = 0x00000000FFFFFFFF (SF = 0 -> js NOT taken!)
        {
            ulong bD0 = EntryRip;
            ulong bSec = EntryRip + 0x40;
            ulong bTaken = EntryRip + 0x80;
            ulong bFall = EntryRip + 0xC0;
            ulong bInit = EntryRip + 0x100;

            var d0 = DecodeBlock(bD0, a => { a.mov(eax, __dword_ptr[rcx + 0x10]); a.test(eax, eax); a.je(bSec); }, [new("taken", bSec, []), new("otherwise", bInit, [])]);
            var sec = DecodeBlock(bSec, a => { a.sub(eax, 1); a.test(rax, rax); a.js(bTaken); }, [new("taken", bTaken, []), new("otherwise", bFall, [])]);
            var taken = DecodeBlock(bTaken, a => a.ret(), []);
            var fall = DecodeBlock(bFall, a => a.ret(), []);
            var init = DecodeBlock(bInit, a => a.ret(), []);

            var native = NativeMoveNext(
                "Worker+<Run>d__1",
                "System.Void",
                [d0, sec, taken, fall, init],
                [new(d0.Instructions[0].IP, "this", "<>1__state", "System.Int32", OpAccess.Read, null)],
                []);

            var dispatch = StateDispatch.TryExtractNative(native, isAsync: true);
            Assert.NotNull(dispatch);
            Assert.Equal(bFall, dispatch!.Entries[0]);
        }
    }

    [Theory]
    [InlineData("mscorlib.dll!System.Runtime.CompilerServices.TaskAwaiter::GetResult()->System.Void", true)]
    [InlineData("mscorlib.dll!System.Runtime.CompilerServices.AsyncTaskMethodBuilder::AwaitUnsafeOnCompleted<A,S>(A&,S&)->System.Void", true)]
    [InlineData("UnityEngine.CoreModule.dll!UnityEngine.Debug::LogWarning(System.Object)->System.Void", true)]
    [InlineData("mscorlib.dll!System.String::Concat(System.String,System.String)->System.String", true)]
    [InlineData("mscorlib.dll!System.Object::.ctor()->System.Void", true)]
    [InlineData("UnityEngine.CoreModule.dll!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean", true)]
    [InlineData("UnityEngine.CoreModule.dll!UnityEngine.Transform::SetParent(UnityEngine.Transform)->System.Void", false)]
    [InlineData("Sample.dll!Worker::BeforeCall()->System.Void", false)]
    public void ClassifiesInfrastructureCalls(string callee, bool expected)
    {
        Assert.Equal(expected, AwaitPhaseOrderParity.IsInfrastructureCall(callee));
    }
}
