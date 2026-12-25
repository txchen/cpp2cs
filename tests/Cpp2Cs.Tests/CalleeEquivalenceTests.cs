using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Iced.Intel;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class CalleeEquivalenceTests
{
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

    static int Token(PEReader pe, string methodName, string? typeName = null)
    {
        var reader = pe.GetMetadataReader();
        foreach (var h in reader.MethodDefinitions)
        {
            var m = reader.GetMethodDefinition(h);
            if (reader.GetString(m.Name) != methodName) continue;
            if (typeName != null && reader.GetString(reader.GetTypeDefinition(m.GetDeclaringType()).Name) != typeName) continue;
            return MetadataTokens.GetToken(h);
        }
        throw new InvalidOperationException($"Method {typeName}.{methodName} not found.");
    }

    static MethodContract NativeContract(params string[] callees)
    {
        var calls = callees.Select((c, idx) =>
            new CallSite(BinarySample.Base + 0x1000UL + (ulong)(idx * 8), [c])
            {
                Result = new("System.Void", Register.None, false, null)
            }).ToArray();
        return new MethodContract("Sample.dll!0x06000001", "Sample.dll!Runner::Test()->System.Void", BinarySample.Base + 0x1000UL, new("Sample.dll", "Runner", 0x06000001, 0, null))
        {
            CompleteExtent = true,
            Calls = calls,
            Flow = [new(BinarySample.Base + 0x1000UL, [BinarySample.Base + 0x1000UL], [])]
        };
    }

    [Fact]
    public void ReconcilesAsyncKickoffScaffoldingOnlyWhenCandidateStartsAsyncBuilder()
    {
        const string source = """
            using System.Threading.Tasks;
            public class Runner
            {
                public async Task RunAsync() { await Task.Yield(); }
                public void NotAsync() { }
            }
            """;
        using var pe = Compile(source);
        var native = NativeContract(
            "Sample.dll!Runner+<RunAsync>d__99::MoveNext()->System.Void",
            "mscorlib.dll!System.Runtime.CompilerServices.AsyncTaskMethodBuilder::Start<Runner+<RunAsync>d__99>(Runner+<RunAsync>d__99&)->System.Void");

        Assert.DoesNotContain(IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "RunAsync")), f => f.Code == "CALLEE_MISSING");
        var missing = IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "NotAsync")).Where(f => f.Code == "CALLEE_MISSING").ToArray();
        Assert.Equal(2, missing.Length);

        var mismatchedAsync = NativeContract(
            "Sample.dll!Runner+<FlushAsync>d__4::MoveNext()->System.Void",
            "mscorlib.dll!System.Runtime.CompilerServices.AsyncTaskMethodBuilder::Start<Runner+<UploadScoreAsync>d__7>(Runner+<UploadScoreAsync>d__7&)->System.Void");
        var mismatchedMissing = IlCalls.Compare(mismatchedAsync, BinarySample.Base, pe, Token(pe, "RunAsync")).Where(f => f.Code == "CALLEE_MISSING").ToArray();
        Assert.Equal(2, mismatchedMissing.Length);

        var localGenericCandidates = new HashSet<string>(StringComparer.Ordinal)
        {
            "mscorlib.dll!System.Runtime.CompilerServices.AsyncTaskMethodBuilder::Start<Box`1+<<Outer>g__Inner|2_0>d<System.Int32>>(Box`1+<<Outer>g__Inner|2_0>d<System.Int32>&)->System.Void"
        };
        Assert.True(CalleeEquivalence.Matches(
            "Sample.dll!Box`1+<<Outer>g__Inner|0_0>d<System.Int32>::MoveNext()->System.Void",
            "Sample.dll!Box`1+<<Outer>g__Inner|0_0>d<System.Int32>::MoveNext()->System.Void",
            localGenericCandidates));
        Assert.False(CalleeEquivalence.Matches(
            "Sample.dll!Box`1+<<Outer>g__Other|0_0>d<System.Int32>::MoveNext()->System.Void",
            "Sample.dll!Box`1+<<Outer>g__Other|0_0>d<System.Int32>::MoveNext()->System.Void",
            localGenericCandidates));
    }

    [Fact]
    public void OnlyAwaitableStartExplainsThreadAffinityAndCurrentThread()
    {
        const string start = "UnityEngine.CoreModule.dll!UnityEngine.AwaitableAsyncMethodBuilder::Start<State>(State&)->System.Void";
        var native = NativeContract(
            "UnityEngine.CoreModule.dll!UnityEngine.Awaitable::set_CompletionThreadAffinity(UnityEngine.Awaitable+AwaiterCompletionThreadAffinity)->System.Void",
            "mscorlib.dll!System.Threading.Thread::get_CurrentThread()->System.Threading.Thread",
            "mscorlib.dll!System.Threading.Thread::get_ManagedThreadId()->System.Int32");
        using var pe = Compile("class Runner { public void Test() {} }");
        string[] Missing(string target)
        {
            var candidate = NativeContract(target);
            return IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "Test"), direct: candidate)
                .Where(f => f.Code == "CALLEE_MISSING").Select(f => f.Expected).ToArray();
        }
        Assert.EndsWith("::get_ManagedThreadId()->System.Int32", Assert.Single(Missing(start)));
        Assert.Equal(3, Missing(start.Replace("AwaitableAsync", "AsyncTask")).Length);
    }

    [Fact]
    public void ReconcilesAnonymousTypeAndClosureConstructorsByKind()
    {
        const string source = """
            using System;
            public class Runner
            {
                public object MakeAnon(int x) => new { Value = x };
                public object MakeOtherAnon(string s) => new { Name = s };
                public object NoAnon(int x) => x;
                public Func<int> MakeClosure(int x) => () => x + 1;
                public int NoClosure(int x) => x + 1;
            }
            """;
        using var pe = Compile(source);

        var nativeAnon = NativeContract("Sample.dll!<>f__AnonymousType10`1<System.Int32>::.ctor(System.Int32)->System.Void");
        Assert.DoesNotContain(IlCalls.Compare(nativeAnon, BinarySample.Base, pe, Token(pe, "MakeAnon")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeAnon, BinarySample.Base, pe, Token(pe, "MakeOtherAnon")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeAnon, BinarySample.Base, pe, Token(pe, "NoAnon")), f => f.Code == "CALLEE_MISSING");

        var nativeClosure = NativeContract("Sample.dll!Runner+<>c__DisplayClass99_0::.ctor()->System.Void");
        Assert.DoesNotContain(IlCalls.Compare(nativeClosure, BinarySample.Base, pe, Token(pe, "MakeClosure")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeClosure, BinarySample.Base, pe, Token(pe, "NoClosure")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void ReconcilesArrayClearOnlyForArrayBackedCollectionsNotHashSet()
    {
        const string source = """
            using System.Collections.Generic;
            public class Runner
            {
                public void ClearList(List<int> c) => c.Clear();
                public void ClearQueue(Queue<int> c) => c.Clear();
                public void ClearStack(Stack<int> c) => c.Clear();
                public void ClearDict(Dictionary<int, int> c) => c.Clear();
                public void ClearHashSet(HashSet<int> c) => c.Clear();
            }
            """;
        using var pe = Compile(source);
        var native = NativeContract("mscorlib.dll!System.Array::Clear(System.Array,System.Int32,System.Int32)->System.Void");

        Assert.DoesNotContain(IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "ClearList")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "ClearQueue")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "ClearStack")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "ClearDict")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(native, BinarySample.Base, pe, Token(pe, "ClearHashSet")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void ReconcilesUnityObjectNullOperatorsAndPreservesRealEffects()
    {
        const string source = """
            namespace UnityEngine
            {
                public class Object
                {
                    public static bool operator ==(Object a, Object b) => ReferenceEquals(a, b);
                    public static bool operator !=(Object a, Object b) => !ReferenceEquals(a, b);
                    public static implicit operator bool(Object o) => !ReferenceEquals(o, null);
                    public static void Destroy(Object o) { }
                    public override bool Equals(object o) => ReferenceEquals(this, o);
                    public override int GetHashCode() => 0;
                }
                public class GameObject : Object
                {
                    public void SetActive(bool value) { }
                }
            }
            public class Runner
            {
                public bool CheckImplicit(UnityEngine.Object o) => o;
                public bool CheckNone(UnityEngine.Object o) => false;
            }
            """;
        using var pe = Compile(source);

        var nativeEq = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Object::op_Equality(UnityEngine.Object,UnityEngine.Object)->System.Boolean");
        var nativeNeq = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Object::op_Inequality(UnityEngine.Object,UnityEngine.Object)->System.Boolean");
        var nativeImp = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Object::op_Implicit(UnityEngine.Object)->System.Boolean");
        var nativeSideEffect = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.GameObject::SetActive(System.Boolean)->System.Void");

        Assert.DoesNotContain(IlCalls.Compare(nativeEq, BinarySample.Base, pe, Token(pe, "CheckImplicit")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeNeq, BinarySample.Base, pe, Token(pe, "CheckImplicit")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeImp, BinarySample.Base, pe, Token(pe, "CheckImplicit")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeEq, BinarySample.Base, pe, Token(pe, "CheckNone")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeSideEffect, BinarySample.Base, pe, Token(pe, "CheckImplicit")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void ReconcilesUnityInternalMathHelpersOnlyForMatchingMathType()
    {
        const string source = """
            namespace UnityEngine
            {
                public struct Vector3 { public float x, y, z; }
                public struct Quaternion
                {
                    public static Quaternion identity => default;
                    public static Quaternion Euler(Vector3 v) => default;
                }
                public struct Matrix4x4
                {
                    public static Matrix4x4 TRS(Vector3 p, Quaternion q, Vector3 s) => default;
                }
            }
            public class Runner
            {
                public UnityEngine.Quaternion MakeQuat(UnityEngine.Vector3 v) => UnityEngine.Quaternion.Euler(v);
                public UnityEngine.Quaternion ReadIdentity() => UnityEngine.Quaternion.identity;
                public UnityEngine.Matrix4x4 MakeMat(UnityEngine.Vector3 v, UnityEngine.Quaternion q) => UnityEngine.Matrix4x4.TRS(v, q, v);
                public void Empty() { }
            }
            """;
        using var pe = Compile(source);

        var nativeQuat = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Quaternion::Internal_FromEulerRad(UnityEngine.Vector3)->UnityEngine.Quaternion");
        var nativeMat = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Matrix4x4::Internal_TRS(UnityEngine.Vector3&,UnityEngine.Quaternion&,UnityEngine.Vector3&)->UnityEngine.Matrix4x4");

        Assert.DoesNotContain(IlCalls.Compare(nativeQuat, BinarySample.Base, pe, Token(pe, "MakeQuat")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeMat, BinarySample.Base, pe, Token(pe, "MakeMat")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeQuat, BinarySample.Base, pe, Token(pe, "ReadIdentity")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeQuat, BinarySample.Base, pe, Token(pe, "MakeMat")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeQuat, BinarySample.Base, pe, Token(pe, "Empty")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void ReconcilesConstrainedValueTypeVirtualDispatch()
    {
        const string source = """
            public enum Mode { Alpha, Beta }
            public struct CustomId
            {
                public int Value;
                public override string ToString() => Value.ToString();
                public override int GetHashCode() => Value;
                public override bool Equals(object o) => o is CustomId other && other.Value == Value;
            }
            public class Runner
            {
                public string FormatStruct(CustomId id) => id.ToString();
                public int HashStruct(CustomId id) => id.GetHashCode();
                public bool EqStruct(CustomId id, object o) => id.Equals(o);
                public string FormatEnum(Mode m) => m.ToString();
                static string Format<T>(T value) => value.ToString();
                public string FormatEnumViaGeneric(Mode m) => Format(m);
                public string Empty() => "";
            }
            """;
        using var pe = Compile(source);

        var nativeToString = NativeContract("Sample.dll!CustomId::ToString()->System.String");
        var nativeHash = NativeContract("Sample.dll!CustomId::GetHashCode()->System.Int32");
        var nativeEq = NativeContract("Sample.dll!CustomId::Equals(System.Object)->System.Boolean");
        var nativeEnum = NativeContract("mscorlib.dll!System.Enum::ToString()->System.String");

        Assert.DoesNotContain(IlCalls.Compare(nativeToString, BinarySample.Base, pe, Token(pe, "FormatStruct")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeHash, BinarySample.Base, pe, Token(pe, "HashStruct")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeEq, BinarySample.Base, pe, Token(pe, "EqStruct")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeEnum, BinarySample.Base, pe, Token(pe, "FormatEnum")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeEnum, BinarySample.Base, pe, Token(pe, "FormatEnumViaGeneric")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeToString, BinarySample.Base, pe, Token(pe, "Empty")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void DetectsDiscardedBoolTryReturnAndAbstainsOnNonBoolOrOutParam()
    {
        Assert.True(DiscardedQueryParity.IsQueryCallee("Sample.dll!Runner::TryClose()->System.Boolean"));
        Assert.True(DiscardedQueryParity.IsQueryCallee("Sample.dll!Runner::TryAdd(System.Int32)->System.Boolean"));
        Assert.False(DiscardedQueryParity.IsQueryCallee("Sample.dll!Runner::TryGetCount()->System.Int32"));
        Assert.False(DiscardedQueryParity.IsQueryCallee("Sample.dll!Runner::TryGetValue(System.Int32&)->System.Boolean"));
        Assert.False(DiscardedQueryParity.IsQueryCallee("Sample.dll!Runner::Tryhard()->System.Boolean"));

        var s = new BinarySample();
        // 0: RunTryConsumed at 0x1000
        // 1: RunTryDiscarded at 0x1040
        // 2: RunNonBoolTryConsumed at 0x1080
        // 3: TryClose (bool) at 0x1100
        // 4: TryGetCount (int) at 0x1120
        // 5: SideEffect (void) at 0x1140
        s.Set(19, 0, s.Name("Runner")); s.Set(19, 28, 0); s.Set(19, 36, 0); s.Tables[19][64] = 6;
        s.Set(5, 0, s.Name("RunTryConsumed")); s.Set(5, 8, 4); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunTryDiscarded"), 0, 4, 0, -1, 0x06000002, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunNonBoolTryConsumed"), 0, 4, 0, -1, 0x06000003, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("TryClose"), 0, 3, 0, -1, 0x06000004, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("TryGetCount"), 0, 0, 0, -1, 0x06000005, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("SideEffect"), 0, 4, 0, -1, 0x06000006, 0x86, 65535));

        s.Word(176, 5); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1920 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 2 << 16); // System.Boolean
        s.Data(1920, 0, 0, 1 << 16); // System.Void

        s.Word(48, 6); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1040);
        s.Word(2116, BinarySample.Base + 0x1080);
        s.Word(2124, BinarySample.Base + 0x1100);
        s.Word(2132, BinarySample.Base + 0x1120);
        s.Word(2140, BinarySample.Base + 0x1140);

        // m0 (0x1000): call TryClose (0x1100); test al, al; je +5; call SideEffect (0x1140); add rsp,28h; ret
        byte[] m0 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0xf7, 0x00, 0x00, 0x00,
            0x84, 0xc0,
            0x74, 0x05,
            0xe8, 0x2e, 0x01, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m0.CopyTo(s.Image, 512);

        // m1 (0x1040): call TryClose (0x1100); call SideEffect (0x1140); add rsp,28h; ret
        byte[] m1 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0xb7, 0x00, 0x00, 0x00,
            0xe8, 0xf2, 0x00, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m1.CopyTo(s.Image, 512 + 0x40);

        // m2 (0x1080): call TryGetCount (0x1120); test eax, eax; je +5; call SideEffect (0x1140); add rsp,28h; ret
        byte[] m2 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0x97, 0x00, 0x00, 0x00,
            0x85, 0xc0,
            0x74, 0x05,
            0xe8, 0xae, 0x00, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m2.CopyTo(s.Image, 512 + 0x80);

        s.Image[512 + 0x100] = 0xc3;
        s.Image[512 + 0x120] = 0xc3;
        s.Image[512 + 0x140] = 0xc3;

        var (nativeConsumed, nativeDiscarded, nativeNonBool) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000001")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0]);
        });

        Assert.Single(nativeConsumed.ConsumedQueryCalls);
        Assert.Empty(nativeDiscarded.ConsumedQueryCalls);
        Assert.Empty(nativeNonBool.ConsumedQueryCalls);

        const string source = """
            public class Runner
            {
                public bool TryClose() => true;
                public int TryGetCount() => 1;
                public void SideEffect() { }
                public void PopTryClose() { TryClose(); }
                public void UseTryClose() { if (TryClose()) SideEffect(); }
                public void PopTryGetCount() { TryGetCount(); }
            }
            """;
        using var pe = Compile(source);
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        var finding = Assert.Single(DiscardedQueryParity.Compare(nativeConsumed, ReadCil("PopTryClose"), BinarySample.Base));
        Assert.Equal("DISCARDED_QUERY_RETURN", finding.Code);
        Assert.Equal("HIGH", finding.Severity);
        Assert.Empty(DiscardedQueryParity.Compare(nativeDiscarded, ReadCil("PopTryClose"), BinarySample.Base));
        Assert.Empty(DiscardedQueryParity.Compare(nativeConsumed, ReadCil("UseTryClose"), BinarySample.Base));
        Assert.Empty(DiscardedQueryParity.Compare(nativeNonBool, ReadCil("PopTryGetCount"), BinarySample.Base));
    }

    [Fact]
    public void NormalizeOnlyCoreLibrariesForSystemMembers()
    {
        using var pe = Compile("""
            class Runner {
                int Run(System.Collections.Generic.Stack<int> stack) => stack.Pop();
            }
            """);
        const string suffix = "!System.Collections.Generic.Stack`1<System.Int32>::Pop()->System.Int32";
        Finding[] Compare(string name) => IlCalls.Compare(NativeContract(name), BinarySample.Base, pe, Token(pe, "Run"));
        foreach (string image in new[] { "System", "System.Core", "System.Runtime", "mscorlib", "netstandard", "System.Private.CoreLib", "System.Collections" })
            Assert.DoesNotContain(Compare(image + ".dll" + suffix), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(Compare("Custom.dll" + suffix), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(Compare("System.dll" + suffix.Replace("Pop", "Peek")), f => f.Code == "CALLEE_MISSING");
        Assert.Equal("System.dll!Widget::Run()", CalleeEquivalence.NormalizeBcl("System.dll!Widget::Run()"));
    }

    [Fact]
    public void PromoteOnlyInheritedMembersWithExactSignatures()
    {
        using var pe = Compile("""
            class BaseOp { public bool Done => true; public void Cancel() {} }
            class DerivedOp<T> : BaseOp {}
            class Hidden : BaseOp { public new void Cancel() {} }
            class Other { public void Cancel() {} }
            class Runner {
                void Run(DerivedOp<int> op) => op.Cancel();
                bool Read(DerivedOp<int> op) => op.Done;
            }
            """);
        Finding[] Compare(string method, string name) => IlCalls.Compare(NativeContract("Sample.dll!" + name), BinarySample.Base,
            pe, Token(pe, method), options: Reports.Policy(null, extraGameCalls: true), originalMethod: _ => true);
        Assert.Empty(Compare("Run", "DerivedOp`1<System.Int32>::Cancel()->System.Void"));
        Assert.Empty(Compare("Read", "DerivedOp`1<System.Int32>::get_Done()->System.Boolean"));
        foreach (string name in new[] { "Hidden::Cancel()", "Other::Cancel()", "DerivedOp`1<System.Int32>::Pause()",
            "DerivedOp`1<System.Int32>::Cancel(System.Int32)", "DerivedOp`1<System.Int32>::Cancel<System.Int32>()" })
            Assert.Contains(Compare("Run", name + "->System.Void"), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void ReconcilesDevirtualizedBaseAndInterfaceCallsOnlyWhenHierarchyProvesIt()
    {
        const string source = """
            public interface IWorker
            {
                void Run();
            }

            public class BaseWorker : IWorker
            {
                public virtual void Execute(int step) { }
                public virtual void Run() { }
                public virtual void Shadow() { }
            }

            public class DerivedWorker : BaseWorker
            {
                public override void Execute(int step) { }
                public override void Run() { }
                public new virtual void Shadow() { }
                public virtual void Extra() { }
                public void CallBaseDirect(int step) => base.Execute(step);
            }

            public class SiblingWorker : BaseWorker
            {
                public override void Execute(int step) { }
                public virtual void Extra() { }
            }

            public class UnrelatedWorker
            {
                public virtual void Execute(int step) { }
                public virtual void Run() { }
            }

            public class Runner
            {
                public void ViaBase(BaseWorker w, int step) => w.Execute(step);
                public void ViaInterface(IWorker w) => w.Run();
                public void ViaBaseShadow(BaseWorker w) => w.Shadow();
                public void ViaDerivedShadow(DerivedWorker w) => w.Shadow();
                public void ViaDerivedExtra(DerivedWorker w) => w.Extra();
            }
            """;
        using var pe = Compile(source);

        var nativeDerivedExecute = NativeContract("Sample.dll!DerivedWorker::Execute(System.Int32)->System.Void");
        var nativeDerivedRun = NativeContract("Sample.dll!DerivedWorker::Run()->System.Void");
        var nativeDerivedShadow = NativeContract("Sample.dll!DerivedWorker::Shadow()->System.Void");
        var nativeBaseShadow = NativeContract("Sample.dll!BaseWorker::Shadow()->System.Void");
        var nativeUnrelatedExecute = NativeContract("Sample.dll!UnrelatedWorker::Execute(System.Int32)->System.Void");
        var nativeSiblingExtra = NativeContract("Sample.dll!SiblingWorker::Extra()->System.Void");

        // Positive: devirtualized Derived::M satisfied by callvirt Base::M or callvirt Interface::M.
        Assert.DoesNotContain(IlCalls.Compare(nativeDerivedExecute, BinarySample.Base, pe, Token(pe, "ViaBase", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeDerivedRun, BinarySample.Base, pe, Token(pe, "ViaInterface", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");

        // Negative: unrelated, sibling, shadowed `new virtual`, non-virtual base.Execute (OpCodes.Call), and reverse direction must NOT match.
        Assert.Contains(IlCalls.Compare(nativeUnrelatedExecute, BinarySample.Base, pe, Token(pe, "ViaBase", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeSiblingExtra, BinarySample.Base, pe, Token(pe, "ViaDerivedExtra", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeDerivedShadow, BinarySample.Base, pe, Token(pe, "ViaBaseShadow", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeDerivedExecute, BinarySample.Base, pe, Token(pe, "CallBaseDirect", "DerivedWorker"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeBaseShadow, BinarySample.Base, pe, Token(pe, "ViaDerivedShadow", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void ReconcilesTrailingOptionalParameterOverloadGrowthAndRejectsRequiredParameters()
    {
        const string extSource = """
            public static class ExtApi
            {
                public static void Shake(float duration, int mode = 1, bool fade = true) { }
                public static void ShakeRequired(float duration, int mode) { }
            }
            """;
        var extCompilation = CSharpCompilation.Create(
            "ExtLib",
            [CSharpSyntaxTree.ParseText(extSource)],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var extStream = new MemoryStream();
        var extEmit = extCompilation.Emit(extStream);
        Assert.True(extEmit.Success, string.Join(Environment.NewLine, extEmit.Diagnostics));
        byte[] extBytes = extStream.ToArray();

        const string source = """
            public static class LocalHelper
            {
                public static void Notify(int id, string tag = "default", bool urgent = false) { }
                public static void NotifyRequired(int id, string tag) { }
                public static void NotifyFloat(float id, string tag = "default") { }
            }

            public class Runner
            {
                public void CallLocalOptional(int id) => LocalHelper.Notify(id);
                public void CallLocalRequired(int id) => LocalHelper.NotifyRequired(id, "a");
                public void CallLocalFloat(float id) => LocalHelper.NotifyFloat(id);
                public void CallExtOptional(float d) => ExtApi.Shake(d);
                public void CallExtRequired(float d) => ExtApi.ShakeRequired(d, 1);
            }
            """;
        var mainCompilation = CSharpCompilation.Create(
            "Sample",
            [CSharpSyntaxTree.ParseText(source)],
            [.. References, MetadataReference.CreateFromImage(extBytes)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var mainStream = new MemoryStream();
        var mainEmit = mainCompilation.Emit(mainStream);
        Assert.True(mainEmit.Success, string.Join(Environment.NewLine, mainEmit.Diagnostics));
        using var pe = new PEReader(ImmutableArray.Create(mainStream.ToArray()));
        var candidateAssembly = mainCompilation.Assembly;

        // Same-assembly trailing optional parameters match prefix call; required parameters and mismatched prefixes do not.
        var nativeLocalShort = NativeContract("Sample.dll!LocalHelper::Notify(System.Int32)->System.Void");
        var nativeLocalRequiredShort = NativeContract("Sample.dll!LocalHelper::NotifyRequired(System.Int32)->System.Void");
        var nativeLocalFloatAsInt = NativeContract("Sample.dll!LocalHelper::NotifyFloat(System.Int32)->System.Void");
        Assert.DoesNotContain(IlCalls.Compare(nativeLocalShort, BinarySample.Base, pe, Token(pe, "CallLocalOptional"), candidateAssembly: candidateAssembly), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeLocalRequiredShort, BinarySample.Base, pe, Token(pe, "CallLocalRequired"), candidateAssembly: candidateAssembly), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeLocalFloatAsInt, BinarySample.Base, pe, Token(pe, "CallLocalFloat"), candidateAssembly: candidateAssembly), f => f.Code == "CALLEE_MISSING");

        // External-assembly trailing optional parameters match prefix call; required parameters do not.
        var nativeExtShort = NativeContract("ExtLib.dll!ExtApi::Shake(System.Single)->System.Void");
        var nativeExtRequiredShort = NativeContract("ExtLib.dll!ExtApi::ShakeRequired(System.Single)->System.Void");
        Assert.DoesNotContain(IlCalls.Compare(nativeExtShort, BinarySample.Base, pe, Token(pe, "CallExtOptional"), candidateAssembly: candidateAssembly), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeExtRequiredShort, BinarySample.Base, pe, Token(pe, "CallExtRequired"), candidateAssembly: candidateAssembly), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void ReconcilesUnity6InternalStructAndEngineWrappersStrictly()
    {
        const string source = """
            namespace UnityEngine
            {
                public struct Vector2
                {
                    public float x, y;
                    public Vector2 normalized => default;
                    public void Normalize() { }
                }
                public struct Vector3
                {
                    public float x, y, z;
                    public Vector3 normalized => default;
                    public void Normalize() { }
                }
                public struct Plane { }
                public struct Ray { }
                public struct Bounds
                {
                    public bool Contains(Vector3 p) => false;
                    public Vector3 ClosestPoint(Vector3 p) => default;
                    public float SqrDistance(Vector3 p) => 0f;
                    public bool IntersectRay(Ray r) => false;
                }
                public static class GeometryUtility
                {
                    public static bool TestPlanesAABB(Plane[] planes, Bounds bounds) => false;
                }
            }

            public class Runner
            {
                public bool CheckContains(UnityEngine.Bounds b, UnityEngine.Vector3 p) => b.Contains(p);
                public UnityEngine.Vector3 CheckClosest(UnityEngine.Bounds b, UnityEngine.Vector3 p) => b.ClosestPoint(p);
                public float CheckSqrDist(UnityEngine.Bounds b, UnityEngine.Vector3 p) => b.SqrDistance(p);
                public bool CheckRay(UnityEngine.Bounds b, UnityEngine.Ray r) => b.IntersectRay(r);
                public bool CheckPlanes(UnityEngine.Plane[] pl, UnityEngine.Bounds b) => UnityEngine.GeometryUtility.TestPlanesAABB(pl, b);
                public UnityEngine.Vector2 Norm2Prop(UnityEngine.Vector2 v) => v.normalized;
                public void Norm2Method(UnityEngine.Vector2 v) => v.Normalize();
                public UnityEngine.Vector3 Norm3Prop(UnityEngine.Vector3 v) => v.normalized;
                public void Empty() { }
            }
            """;
        using var pe = Compile(source);

        var nativeContains = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Bounds::Internal_Contains(UnityEngine.Vector3&)->System.Boolean");
        var nativeClosest = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Bounds::Internal_ClosestPoint(UnityEngine.Vector3&)->UnityEngine.Vector3");
        var nativeSqrDist = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Bounds::Internal_SqrDistance(UnityEngine.Vector3&)->System.Single");
        var nativeRay = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Bounds::IntersectRayAABB(UnityEngine.Ray&,UnityEngine.Bounds&,System.Single&)->System.Boolean");
        var nativePlanes = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.GeometryUtility::Internal_TestPlanesAABB(System.ReadOnlySpan`1<UnityEngine.Plane>,UnityEngine.Bounds&)->System.Boolean");
        var nativeNorm2 = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Vector2::Normalize(UnityEngine.Vector2&)->UnityEngine.Vector2");
        var nativeNorm3 = NativeContract("UnityEngine.CoreModule.dll!UnityEngine.Vector3::Normalize(UnityEngine.Vector3&)->UnityEngine.Vector3");

        Assert.DoesNotContain(IlCalls.Compare(nativeContains, BinarySample.Base, pe, Token(pe, "CheckContains")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeClosest, BinarySample.Base, pe, Token(pe, "CheckClosest")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeSqrDist, BinarySample.Base, pe, Token(pe, "CheckSqrDist")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeRay, BinarySample.Base, pe, Token(pe, "CheckRay")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativePlanes, BinarySample.Base, pe, Token(pe, "CheckPlanes")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeNorm2, BinarySample.Base, pe, Token(pe, "Norm2Prop")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeNorm2, BinarySample.Base, pe, Token(pe, "Norm2Method")), f => f.Code == "CALLEE_MISSING");
        Assert.DoesNotContain(IlCalls.Compare(nativeNorm3, BinarySample.Base, pe, Token(pe, "Norm3Prop")), f => f.Code == "CALLEE_MISSING");

        // Negative: distinct Bounds methods or mismatched Vector2/Vector3 must NOT cross-match.
        Assert.Contains(IlCalls.Compare(nativeContains, BinarySample.Base, pe, Token(pe, "CheckClosest")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeClosest, BinarySample.Base, pe, Token(pe, "CheckContains")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeNorm2, BinarySample.Base, pe, Token(pe, "Norm3Prop")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeNorm3, BinarySample.Base, pe, Token(pe, "Norm2Prop")), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativePlanes, BinarySample.Base, pe, Token(pe, "Empty")), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void RuntimeTypesDevirtualizationRejectsNonVirtualNewAndShadowedInterfaceSlots()
    {
        // Types in Sample.dll:
        //   0: BaseWorker (virtual Act at slot 4)
        //   1: DerivedWorker : BaseWorker (override Act at slot 4)
        //   2: HiddenWorker : BaseWorker (non-virtual `new` Act, slot=65535)
        //   3: NewSlotWorker : BaseWorker (`new virtual` Act, Flags=0x1C6, slot=5)
        //   4: IFoo (interface, virtual Act at slot 0)
        //   5: IBar (interface, virtual Act at slot 0)
        //   6: ExplicitWorker : IFoo, IBar (vtable[0]=IFoo.Act explicit, vtable[1]=Act public for IBar)
        var s = new BinarySample();
        int emptyNs = s.Name("");

        void InitType(int typeIndex, string name, int selfDesc, int parentDesc, uint flags, int methodStart, ushort methodCount, int vtableStart = 0, ushort vtableCount = 0, int ifaceOffStart = 0, ushort ifaceOffCount = 0)
        {
            while (s.Tables[19].Count < (typeIndex + 1) * 88)
                s.Tables[19].AddRange(new byte[88]);
            int o = typeIndex * 88;
            s.Set(19, o + 0, s.Name(name));
            s.Set(19, o + 4, emptyNs);
            s.Set(19, o + 8, selfDesc);
            s.Set(19, o + 12, -1);
            s.Set(19, o + 16, parentDesc);
            s.Set(19, o + 20, selfDesc);
            s.Set(19, o + 24, -1);
            s.Set(19, o + 28, unchecked((int)flags));
            s.Set(19, o + 36, methodStart);
            s.Set(19, o + 56, vtableStart);
            s.Set(19, o + 60, ifaceOffStart);
            s.Set(19, o + 64, methodCount);
            s.Set(19, o + 72, vtableCount << 16);
            s.Set(19, o + 76, ifaceOffCount << 16);
            s.Set(19, o + 80, 0);
            s.Set(19, o + 84, 0x02000001 + typeIndex);
        }

        // Type descriptors: 0..6 = types 0..6 (IL2CPP_TYPE_CLASS = 0x12), 7 = System.Void (1)
        s.Word(176, 8);
        s.Pointer(184, 1840);
        for (int t = 0; t < 7; t++)
        {
            int descOff = 1920 + t * 16;
            s.Pointer(1840 + 8 * t, descOff);
            s.Data(descOff, t, 0, 0x12 << 16);
        }
        s.Pointer(1840 + 8 * 7, 2048);
        s.Data(2048, 0, 0, 1 << 16); // System.Void

        // Methods (0..7):
        //   0: BaseWorker::Act (Virtual|NewSlot, slot 4)
        //   1: DerivedWorker::Act (Virtual override, slot 4)
        //   2: HiddenWorker::Act (non-virtual new, slot 65535)
        //   3: NewSlotWorker::Act (Virtual|NewSlot, slot 5)
        //   4: IFoo::Act (Virtual|Abstract|NewSlot, slot 0)
        //   5: IBar::Act (Virtual|Abstract|NewSlot, slot 0)
        //   6: ExplicitWorker::IFoo.Act (Virtual|Final|NewSlot, slot 0)
        //   7: ExplicitWorker::Act (Virtual|Final|NewSlot, slot 1)
        s.Tables[5].Clear();
        void AddMethod(string name, int owner, int token, ushort flags, ushort slot) =>
            s.Tables[5].AddRange(BinarySample.Words(s.Name(name), owner, 7, 0, -1, token, flags, slot));

        AddMethod("Act", 0, 0x06000001, 0x01C6, 4);
        AddMethod("Act", 1, 0x06000002, 0x00C6, 4);
        AddMethod("Act", 2, 0x06000003, 0x0086, ushort.MaxValue);
        AddMethod("Act", 3, 0x06000004, 0x01C6, 5);
        AddMethod("Act", 4, 0x06000005, 0x05C6, 0);
        AddMethod("Act", 5, 0x06000006, 0x05C6, 0);
        AddMethod("IFoo.Act", 6, 0x06000007, 0x01E1, 0);
        AddMethod("Act", 6, 0x06000008, 0x01E6, 1);

        // Vtable for ExplicitWorker (start=0, count=2): slot 0 -> method 6 (IFoo.Act), slot 1 -> method 7 (Act)
        static int VtableMethod(int m) => unchecked((int)((3u << 29) | ((uint)m << 1) | 1u));
        s.Tables[17].Clear();
        s.Tables[17].AddRange(BinarySample.Words(VtableMethod(6), VtableMethod(7)));

        // InterfaceOffsets for ExplicitWorker (start=0, count=2): (IFoo desc 4, offset 0), (IBar desc 5, offset 1)
        s.Tables[18].Clear();
        s.Tables[18].AddRange(BinarySample.Words(4, 0, 5, 1));

        InitType(0, "BaseWorker", 0, -1, 0, methodStart: 0, methodCount: 1);
        InitType(1, "DerivedWorker", 1, 0, 0, methodStart: 1, methodCount: 1);
        InitType(2, "HiddenWorker", 2, 0, 0, methodStart: 2, methodCount: 1);
        InitType(3, "NewSlotWorker", 3, 0, 0, methodStart: 3, methodCount: 1);
        InitType(4, "IFoo", 4, -1, 0x20, methodStart: 4, methodCount: 1);
        InitType(5, "IBar", 5, -1, 0x20, methodStart: 5, methodCount: 1);
        InitType(6, "ExplicitWorker", 6, -1, 0, methodStart: 6, methodCount: 2, vtableStart: 0, vtableCount: 2, ifaceOffStart: 0, ifaceOffCount: 2);
        s.Set(20, 12, 7);

        s.Word(208, 7); s.Pointer(216, 2200);
        s.Word(224, 7); s.Pointer(232, 2264);
        for (int t = 0; t < 7; t++)
        {
            s.Pointer(2200 + 8 * t, 2400);
            s.Pointer(2264 + 8 * t, 2400);
        }
        s.Word(48, 8);
        s.Pointer(56, 2100);
        for (int i = 0; i < 8; i++)
            s.Word(2100 + 8 * i, BinarySample.Base + 0x1000 + (ulong)(i * 16));

        const string managedSource = """
            public interface IFoo { void Act(); }
            public interface IBar { void Act(); }
            public class BaseWorker { public virtual void Act() { } }
            public class Runner
            {
                public void CallBase(BaseWorker w) => w.Act();
                public void CallFoo(IFoo f) => f.Act();
                public void CallBar(IBar b) => b.Act();
            }
            """;
        using var pe = Compile(managedSource);

        s.Read((binPe, meta) =>
        {
            var rt = new RuntimeTypes(binPe, meta, Registrations.Find(binPe, meta));
            const string baseAct = "Sample.dll!BaseWorker::Act()->System.Void";
            const string derivedAct = "Sample.dll!DerivedWorker::Act()->System.Void";
            const string hiddenAct = "Sample.dll!HiddenWorker::Act()->System.Void";
            const string newSlotAct = "Sample.dll!NewSlotWorker::Act()->System.Void";
            const string iFooAct = "Sample.dll!IFoo::Act()->System.Void";
            const string iBarAct = "Sample.dll!IBar::Act()->System.Void";
            const string explicitAct = "Sample.dll!ExplicitWorker::Act()->System.Void";

            Assert.True(rt.IsDevirtualizedCall(derivedAct, baseAct));
            Assert.False(rt.IsDevirtualizedCall(hiddenAct, baseAct));
            Assert.False(rt.IsDevirtualizedCall(newSlotAct, baseAct));
            Assert.True(rt.IsDevirtualizedCall(explicitAct, iBarAct));
            Assert.False(rt.IsDevirtualizedCall(explicitAct, iFooAct));

            Assert.DoesNotContain(IlCalls.Compare(NativeContract(derivedAct), BinarySample.Base, pe, Token(pe, "CallBase", "Runner"), originalMethod: _ => true, isDevirtualized: rt.IsDevirtualizedCall), f => f.Code == "CALLEE_MISSING");
            Assert.Contains(IlCalls.Compare(NativeContract(hiddenAct), BinarySample.Base, pe, Token(pe, "CallBase", "Runner"), originalMethod: _ => true, isDevirtualized: rt.IsDevirtualizedCall), f => f.Code == "CALLEE_MISSING");
            Assert.Contains(IlCalls.Compare(NativeContract(newSlotAct), BinarySample.Base, pe, Token(pe, "CallBase", "Runner"), originalMethod: _ => true, isDevirtualized: rt.IsDevirtualizedCall), f => f.Code == "CALLEE_MISSING");
            Assert.DoesNotContain(IlCalls.Compare(NativeContract(explicitAct), BinarySample.Base, pe, Token(pe, "CallBar", "Runner"), originalMethod: _ => true, isDevirtualized: rt.IsDevirtualizedCall), f => f.Code == "CALLEE_MISSING");
            Assert.Contains(IlCalls.Compare(NativeContract(explicitAct), BinarySample.Base, pe, Token(pe, "CallFoo", "Runner"), originalMethod: _ => true, isDevirtualized: rt.IsDevirtualizedCall), f => f.Code == "CALLEE_MISSING");
            return 0;
        });
    }

    [Fact]
    public void LocalDevirtualizationRejectsExplicitInterfaceImplementationMismatchAndRespectsAuthoritativeCallback()
    {
        const string source = """
            public interface IFoo { void Act(); }
            public interface IBar { void Act(); }
            public class DualWorker : IFoo, IBar
            {
                void IFoo.Act() { }
                public void Act() { }
            }
            public class Runner
            {
                public void ViaFoo(IFoo f) => f.Act();
                public void ViaBar(IBar b) => b.Act();
            }
            """;
        using var pe = Compile(source);

        var nativePublicAct = NativeContract("Sample.dll!DualWorker::Act()->System.Void");

        // Local fallback: public DualWorker::Act implements IBar::Act, NOT IFoo::Act (which is explicitly implemented by IFoo.Act).
        Assert.DoesNotContain(IlCalls.Compare(nativePublicAct, BinarySample.Base, pe, Token(pe, "ViaBar", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativePublicAct, BinarySample.Base, pe, Token(pe, "ViaFoo", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");

        // Authoritative isDevirtualized callback without assembly aliases must not fall back to local metadata.
        Assert.Contains(IlCalls.Compare(nativePublicAct, BinarySample.Base, pe, Token(pe, "ViaBar", "Runner"), originalMethod: _ => true, isDevirtualized: (_, _) => false), f => f.Code == "CALLEE_MISSING");
    }

    [Fact]
    public void LocalDevirtualizationRejectsIntermediateNewSlotBreakInInheritanceChain()
    {
        const string source = """
            public class GrandBase { public virtual void Act() { } }
            public class Mid : GrandBase { public new virtual void Act() { } }
            public class Leaf : Mid { public override void Act() { } }
            public class Runner
            {
                public void ViaGrandBase(GrandBase g) => g.Act();
                public void ViaMid(Mid m) => m.Act();
            }
            """;
        using var pe = Compile(source);

        var nativeLeafAct = NativeContract("Sample.dll!Leaf::Act()->System.Void");

        Assert.DoesNotContain(IlCalls.Compare(nativeLeafAct, BinarySample.Base, pe, Token(pe, "ViaMid", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
        Assert.Contains(IlCalls.Compare(nativeLeafAct, BinarySample.Base, pe, Token(pe, "ViaGrandBase", "Runner"), originalMethod: _ => true), f => f.Code == "CALLEE_MISSING");
    }
}
