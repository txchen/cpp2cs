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
}
