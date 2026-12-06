using Iced.Intel;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Cpp2Cs.Tests;

public partial class ParityTests
{
    [Fact]
    public void ApplyDebugPriorityWithoutChangingTheFindingCode()
    {
        var standard = Reports.Policy(null);
        const string method = "Sample.dll!Sensor::Check()->System.Void";
        Assert.False(standard.Downgrade(method, "Check", true));
        Assert.True(standard.Downgrade(method, "OnValidate", true));
        var selected = standard with { DebugMethods = [method] };
        Assert.True(selected.Downgrade(method, "Check", false));
        var included = selected with { IncludeDebug = true };
        Assert.False(included.Downgrade(method, "OnDrawGizmos", true));
        Assert.NotEqual(selected.Hash, included.Hash);
    }

    [Fact]
    public void CompareWideIntegerStoresWithoutRounding()
    {
        using var pe = Compile("class Sample { long Count; void Set() { Count = 9007199254740992L; } }");
        int token = Token(pe, "Set");
        var store = new FieldAccess(128, "this", "Count", "System.Int64", OpAccess.Write, "9007199254740992");
        Assert.Empty(FieldParity.Compare(Body(token) with { Fields = [store] }, 128, pe, token));
        Assert.Equal("INT_FIELD_WRITE_MISMATCH", Assert.Single(FieldParity.Compare(Body(token) with { Fields = [store with { Value = "9007199254740993" }] }, 128, pe, token)).Code);
    }

    [Fact]
    public void CompareStaticDefaultsOnlyForTheDeclaringType()
    {
        using var pe = Compile("class Sample { static Sample() {} }");
        int token = Token(pe, ".cctor");
        var field = new FieldAccess(128, "static", "Duration", "System.Single", OpAccess.Write, "0.5f") { DeclaringType = "Sample" };
        var original = Body(token) with { Fields = [field] };
        Assert.Equal("FLOAT_FIELD_WRITE_MISMATCH", Assert.Single(FieldParity.Compare(original, 128, pe, token)).Code);
        Assert.Empty(FieldParity.Compare(original with { Fields = [field with { Value = "0f" }, field with { DeclaringType = "Child" }] }, 128, pe, token));
    }

    static MethodContract RangeSample()
    {
        var s = new BinarySample();
        s.Set(19, 0, s.Name("Query")); s.Set(19, 28, 1); s.Tables[19][68] = 1;
        s.Set(5, 0, s.Name("Cone")); s.Set(5, 24, 0x86); s.Data(272, 8 << 16);
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Range"), 3, 0x04000001));
        s.Word(176, 4); s.Pointer(184, 800);
        foreach (var (n, offset) in new[] {264,368,384,900}.Index()) s.Pointer(800 + 8*n, offset);
        s.Data(900, 0, 0, 12 << 16); s.Pointer(280, 920); s.Data(920, 16);
        Convert.FromHexString("f30f1041100f57c90f2ec17706b809000000c3b807000000c3").CopyTo(s.Image, 512);
        return s.Root();
    }

    [Fact]
    public void CompareACachedVirtualRemovalWithAReparentMutation()
    {
        var s = new BinarySample();
        s.Set(19, 0, s.Name("ViewSynchronizer")); s.Set(19, 28, 1); s.Tables[19][64] = 2;
        s.Set(5, 0, s.Name("Sync")); s.Set(5, 24, 0x86); s.Data(272, 1 << 16);
        s.Tables[5].AddRange(s.Tables[5].ToArray()); s.Set(5, 32, s.Name("Remove")); s.Set(5, 52, 0x06000002); s.Set(5, 56, 0x46); s.Set(5, 60, 0);
        s.Word(48, 2); s.Pointer(56, 1600); s.Word(1600, BinarySample.Base + 4096); s.Word(1608, BinarySample.Base + 4352); s.Word(1400, 0x60000003);
        List<byte> code = [0x48,0x83,0xec,0x28,0x48,0x8b,1,0x4c,0x8b,0x98,0x38,1,0,0,0x48,0x8b,0x15];
        code.AddRange(BinarySample.Words(0x2000 + 1400 - (0x1000 + code.Count + 4))); code.AddRange([0x41,0xff,0xd3,0x48,0x83,0xc4,0x28,0xc3]); code.ToArray().CopyTo(s.Image, 512); s.Image[768] = 0xc3;
        var native = s.Root();
        const string source = "class ViewSynchronizer { public virtual void Remove() {} void Reparent() {} public void Sync() { BODY } }";
        using var valid = Compile(source.Replace("BODY", "Remove();"), "Sample"); using var changed = Compile(source.Replace("BODY", "Reparent();"), "Sample");
        var options = Reports.Policy(null) with { CriticalCalls = ["Sample.dll!ViewSynchronizer::Reparent()->System.Void"] };
        Assert.Empty(IlCalls.Compare(native, BinarySample.Base, valid, Token(valid, "Sync"), options: options));
        Assert.Equal(["CALLEE_MISSING", "EXTRA_CRITICAL_CALL"], IlCalls.Compare(native, BinarySample.Base, changed, Token(changed, "Sync"), options: options).Select(f => f.Code));
    }

    [CatalogTheory]
    [InlineData("BITMASK_SWITCH_MISMATCH", "SWITCH_CASE_ID_MISSING")]
    public void CompareSparseCasesAtTheirInputValues(params string[] codes)
    {
        using var pe = Compile("class Sample { static bool Bits(int x) => x == 3 || x == 4 || x == 8; static bool LostBit(int x) => x == 3 || x == 4; static int Id(int x) => x == 100 || x == 200 || x == 300 || x == 400 ? 1 : 0; static int LostId(int x) => x == 100 || x == 200 || x == 400 ? 1 : 0; }");
        CilBody Read(string name) { var reader = pe.GetMetadataReader(); var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff)); return CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader); }
        BasicBlock[] Blocks(byte[] code) => ControlFlow.Split(new(Decoder.Create(64, code, 0).ToArray(), [], true, false), 0, new HashSet<ulong>());
        var bits = Blocks(Convert.FromHexString("8d51fdf7c2faffffff0f94c083f9070f95c220d0c3"));
        var mask = Body(1) with { Entry = 0, Blocks = bits, ValueSwitches = SparseSwitch.Values(bits), Returns = [new(bits[0].Instructions[^1].IP, "System.Boolean", null)] };
        Assert.Empty(DispatchParity.Compare(mask, Read("Bits"), false));
        Assert.Equal(codes[0], Assert.Single(DispatchParity.Compare(mask, Read("LostBit"), false)).Code);
        List<byte> code = [];
        foreach (int id in new[] { 100, 200, 300, 400 }) { code.AddRange([0x81, 0xf9]); code.AddRange(BitConverter.GetBytes(id)); code.AddRange([0x74, (byte)(33 - code.Count)]); }
        code.AddRange([0x31,0xc0,0xc3,0xb8,1,0,0,0,0xc3]);
        var chain = Blocks([.. code]);
        var ids = Body(1) with { Entry = 0, Blocks = chain, Returns = [new(34,"System.Int32","0"),new(40,"System.Int32","1")] };
        Assert.Empty(DispatchParity.Compare(ids, Read("Id"), false));
        Assert.Equal(codes[1], Assert.Single(DispatchParity.Compare(ids, Read("LostId"), false)).Code);
    }

    [CatalogTheory]
    [InlineData("CONST_FLOAT_MISSING", "CONST_FLOAT_MULTIPLICITY", "TRUNCATED_FLOAT_MISSING")]
    public void CountNontrivialLiteralsOnlyOnRequest(params string[] codes)
    {
        LiteralUse Constant(ulong site) => new(site, 4, BitConverter.SingleToUInt32Bits(3.25f), "3.25f");
        var original = Body(1) with { Literals = [Constant(128), Constant(132)], Flow = [new(128, [128,132], [])] };
        var less = original with { Literals = [Constant(128)] };
        Assert.Empty(LiteralParity.Floats(original, less, 128, false));
        Assert.Equal(codes[1], Assert.Single(LiteralParity.Floats(original, less, 128, true)).Code);
        var empty = less with { Literals = [] };
        Assert.Equal(codes[0], Assert.Single(LiteralParity.Floats(original, empty, 128, false)).Code);
        var partial = original with { CompleteExtent = false, Fragments = [new(0, 4, 0)] };
        Assert.Equal(codes[2], Assert.Single(LiteralParity.Floats(partial, empty, 128, false)).Code);
    }

    [CatalogTheory]
    [InlineData("BRANCH_INT_RETURN_MISMATCH", "SWITCH_INT_RETURN_MISSING")]
    public void CompareReturnValuesOnReachableAcyclicExits(params string[] codes)
    {
        using var pe = Compile("class Sample { int Choose(bool flag) { if (flag) return 7; return 9; } int Stub(bool flag) => 7; }");
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var original = Read("Choose"); var stub = Read("Stub");
        Assert.Empty(ReturnParity.Compare(original, original));
        Assert.Equal(codes[0], Assert.Single(ReturnParity.Compare(original, stub)).Code);
        var target = original.Flow.Single(b => b.Sites.Contains(original.Returns.Single(r => r.Value == "9").Site));
        var table = original with { Switches = [new(0, [new("case", target.Start, [3])], 0)] };
        Assert.Equal(codes[1], Assert.Single(ReturnParity.Compare(table, stub)).Code);
    }

    [CatalogTheory]
    [InlineData("SHIM_METHOD_MISSING", "SHIM_UNITY_API_MISSING")]
    public void FollowOnlyTheReachedReplacementToDepthFour(params string[] codes)
    {
        const string source = "namespace UnityEngine { public class Transform { public void SetParent(Transform parent) {} } } class Adapter { static void Run(UnityEngine.Transform t) => One(t); static void One(UnityEngine.Transform t) => Two(t); static void Two(UnityEngine.Transform t) => Three(t); static void Three(UnityEngine.Transform t) { BODY } }";
        using var valid = Compile(source.Replace("BODY", "t.SetParent(t);"), "UnityEngine.CoreModule");
        using var changed = Compile(source.Replace("BODY", ""), "UnityEngine.CoreModule");
        string target = "UnityEngine.CoreModule.dll!UnityEngine.Transform::SetParent(UnityEngine.Transform)->System.Void";
        var original = Body(1) with { Calls = [new CallSite(128, [target]) { Result = new("System.Void", default, false, null) }] };
        Finding[] Compare(PEReader pe, bool reached, bool present)
        {
            var reader = pe.GetMetadataReader(); var names = new CallNames(reader);
            return ShimParity.Compare(original, reached, pe, present ? MetadataTokens.MethodDefinitionHandle(Token(pe, "Run") & 0xffffff) : null, reader.MethodDefinitions.ToDictionary(h => names.Method(h)!), Reports.Policy(null));
        }
        Assert.Empty(Compare(valid, true, true));
        Assert.Empty(Compare(valid, false, false));
        Assert.Equal(codes[0], Assert.Single(Compare(changed, true, false)).Code);
        Assert.Equal(codes[1], Assert.Single(Compare(changed, true, true)).Code);
    }

    [CatalogTheory]
    [InlineData("GENERIC_COMP_MISMATCH", "BUTTON_LISTENER_MISSING")]
    public void RequireClosedComponentAndButtonListenerEvidence(params string[] codes)
    {
        CallSite Lookup(string type) => new(128, [$"UnityEngine.CoreModule.dll!UnityEngine.Component::GetComponent<{type}>()->{type}"]) { Result = new(type, default, false, null), GenericArguments = [type] };
        CallSite Call(string target) => new(132, [target]) { Result = new("System.Void", default, false, null) };
        var original = Body(1) with { Calls = [Lookup("Anchor"), Call("UnityEngine.UI.dll!UnityEngine.UI.Button::get_onClick()->UnityEngine.UI.Button+ButtonClickedEvent"), Call("UnityEngine.CoreModule.dll!UnityEngine.Events.UnityEvent::AddListener(UnityEngine.Events.UnityAction)->System.Void")] };
        var changed = Body(1) with { Calls = [Lookup("View")] };
        HashSet<string> Targets(MethodContract body) => body.Calls.SelectMany(c => c.Candidates).ToHashSet();
        Assert.Empty(ComponentParity.Compare(original, original, Targets(original), 128));
        Assert.Equal([codes[0], codes[1]], ComponentParity.Compare(original, changed, Targets(changed), 128).Select(f => f.Code));
    }

    [CatalogTheory]
    [InlineData("FIELD_MISSING", "FIELD_MULTIPLICITY_MISMATCH", "ORDER_MISMATCH")]
    public void PreserveForeignReadCountAndClearOrder(params string[] codes)
    {
        var read = new FieldAccess(129, "arg0", "Anchor", "View", OpAccess.Read, null) { DeclaringType = "Projection" };
        var write = new FieldAccess(135, "this", "Enabled", "System.Boolean", OpAccess.Write, "true") { DeclaringType = "Sample" };
        var clear = new CallSite(136, ["System.Private.CoreLib.dll!System.Collections.Generic.List`1<System.Int32>::Clear()->System.Void"]);
        var original = Body(1) with { Flow = [new(128, [129,132,135,136], [])], Fields = [read, read with { Site = 132 }, write], Calls = [clear] };
        var changed = original with { Fields = [read, write with { Site = 137 }] };
        Assert.Equal(codes[2], Assert.Single(EffectParity.Compare(original, changed, 128, true)).Code);
        Assert.Equal(codes[1], Assert.Single(EffectParity.Compare(original with { Calls = [] }, changed with { Calls = [] }, 128, false)).Code);
        Assert.Empty(EffectParity.Compare(original with { Calls = [] }, changed with { Calls = [] }, 128, true));
        using var pe = Compile("class Sample { static int Read() => 0; }");
        Assert.Equal(codes[0], Assert.Single(FieldParity.Compare(original with { Fields = [read] }, 128, pe, Token(pe, "Read"))).Code);
    }

    [CatalogTheory]
    [InlineData("VECTOR_COMPONENT_MISMATCH")]
    public void BindTheReturnedVectorLaneToItsGetter(string code)
    {
        const string source = "namespace UnityEngine { struct Vector3 { public float x, y, z; } } class Sample { UnityEngine.Vector3 Position => default; float Read() => Position.LANE; }";
        using var x = Compile(source.Replace("LANE", "x")); using var y = Compile(source.Replace("LANE", "y"));
        MethodContract Read(PEReader pe) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "Read") & 0xffffff));
        var original = Read(x); original = original with { Vectors = [new(original.Calls.Single().Site, "x")] };
        Assert.Empty(EffectParity.Compare(original, Read(x), 0, false));
        Assert.Equal(code, Assert.Single(EffectParity.Compare(original, Read(y), 0, false)).Code);
    }

    [CatalogTheory]
    [InlineData("NULL_ELSE_FALLTHROUGH")]
    public void DetectNullElseFallthroughOnlyWhenNativeTrapsAndElseHasSideEffect(string code)
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            class Item { public bool Flag; public int Value; public void DoB() { Value = 9; } }
            class Holder { public Item Child; }
            sealed class OtherHolder { public Item Child; }
            class Sample
            {
                int State;
                Item Config;
                void DoA() { State = 1; }
                void DoB() { State = 2; }
                void FallthroughCall(Item x) { if (x != null && x.Flag) DoA(); else DoB(); }
                void FallthroughWrite(Item x) { if (x != null && x.Flag) DoA(); else State = 3; }
                void FallthroughArrayWrite(Item x, int[] z) { if (x != null && x.Flag) DoA(); else z[0] = 1; }
                void FallthroughField() { if (Config != null && Config.Flag) DoA(); else DoB(); }
                void FallthroughList(List<int> items) { if (items != null && items.Count > 0) DoA(); else DoB(); }
                void FallthroughAfterBenign(Item x) { if (x != null) DoA(); if (x != null && x.Flag) DoA(); else DoB(); }
                void FallthroughAfterArgFieldReassign(Holder h, Item replacement) { if (h.Child.Flag) DoA(); h.Child = replacement; if (h.Child != null && h.Child.Flag) DoA(); else DoB(); }
                void FallthroughAfterAliasedFieldReassign(Holder h, Holder other, Item replacement) { bool seen = h.Child.Flag; other.Child = replacement; if (h.Child != null && (seen || h.Child.Flag)) DoA(); else DoB(); }
                void DominatedAfterUnrelatedSealedFieldWrite(Holder h, OtherHolder other, Item replacement) { bool seen = h.Child.Flag; other.Child = replacement; if (h.Child != null && (seen || h.Child.Flag)) DoA(); else DoB(); }
                void FallthroughInLoop(Item x, int n) { for (int i = 0; i < n; i++) { if (x != null && x.Flag) DoA(); else DoB(); } }
                void ElseNullFaultCall(Item x) { if (x != null && x.Flag) DoA(); else x.DoB(); }
                void ElseNullFaultWrite(Item x) { if (x != null && x.Flag) DoA(); else x.Value = 1; }
                void DominatedByPriorDeref(Item x) { if (x.Flag) DoA(); if (x != null && x.Flag) DoA(); else DoB(); }
                void EnumCheck(DayOfWeek day) { if (day != 0) DoA(); else DoB(); }
                void GenericCheck<T>(T value) { if (value != null) DoA(); }
                void TryCatchNullFault(Item x) { try { if (x != null && x.Flag) DoA(); else x.DoB(); } catch (InvalidOperationException) { DoB(); } }
                void SafeEarlyReturn(Item x) { if (x == null) return; if (x.Flag) DoA(); else DoB(); }
                bool SafeEarlyReturnBool(Item x) { if (x == null) return false; return x.Flag; }
                void PostIfContinuation(Item x) { if (x != null && x.Flag) DoA(); DoB(); }
            }
            """;
        using var pe = Compile(source);
        (MethodContract Contract, CilBody Decoded) Read(PEReader image, string name)
        {
            var reader = image.GetMetadataReader();
            var handle = MetadataTokens.MethodDefinitionHandle(Token(image, name) & 0xffffff);
            var body = image.GetMethodBody(reader.GetMethodDefinition(handle).RelativeVirtualAddress);
            var decoded = CilBody.Read(body, reader);
            return (CilContract.Read(image, handle, decoded: decoded), decoded);
        }
        Finding[] Check(PEReader image, MethodContract native, string name)
        {
            var (candidate, decoded) = Read(image, name);
            return NullFallthroughParity.Compare(native, candidate, decoded, 0);
        }

        var nativeArgTrap = Body(1) with { CompleteExtent = true, NullTraps = [new(0x1000, "arg0")] };
        var nativeArgFieldTrap = Body(1) with { CompleteExtent = true, NullTraps = [new(0x1000, "arg0.Child")] };
        var nativeFieldTrap = Body(1) with { CompleteExtent = true, NullTraps = [new(0x1000, "this.Config")] };
        var nativeUserNullCheck = Body(1) with { CompleteExtent = true, NullTraps = [] };

        // Positive cases: native traps on null while CIL falls through into a side-effecting else arm.
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgTrap, "FallthroughCall")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgTrap, "FallthroughWrite")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgTrap, "FallthroughArrayWrite")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeFieldTrap, "FallthroughField")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgTrap, "FallthroughList")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgTrap, "FallthroughAfterBenign")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgFieldTrap, "FallthroughAfterArgFieldReassign")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgFieldTrap, "FallthroughAfterAliasedFieldReassign")).Code);
        Assert.Equal(code, Assert.Single(Check(pe, nativeArgTrap, "FallthroughInLoop")).Code);

        // Positive case under Debug optimization (ldc.i4.0 -> bool local -> brfalse).
        var core = Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var debugCompilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("DebugSample",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
            [core, Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(System.Collections.Generic.List<>).Assembly.Location)],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Debug));
        using var debugStream = new MemoryStream();
        Assert.True(debugCompilation.Emit(debugStream).Success);
        using var debugPe = new PEReader(new MemoryStream(debugStream.ToArray()));
        Assert.Equal(code, Assert.Single(Check(debugPe, nativeArgTrap, "FallthroughCall")).Code);

        // Negative cases: guaranteed null fault in else, dominated by prior deref, value-type/generic checks, try/catch opaque handler, safe early-return guards, native user null check, and post-if continuation.
        Assert.Empty(Check(pe, nativeArgTrap, "ElseNullFaultCall"));
        Assert.Empty(Check(pe, nativeArgTrap, "ElseNullFaultWrite"));
        Assert.Empty(Check(pe, nativeArgTrap, "DominatedByPriorDeref"));
        Assert.Empty(Check(pe, nativeArgFieldTrap, "DominatedAfterUnrelatedSealedFieldWrite"));
        Assert.Empty(Read(pe, "EnumCheck").Contract.NullBranches);
        Assert.Empty(Read(pe, "GenericCheck").Contract.NullBranches);
        Assert.Empty(Check(pe, nativeArgTrap, "TryCatchNullFault"));
        Assert.Empty(Check(pe, nativeArgTrap, "SafeEarlyReturn"));
        Assert.Empty(Check(pe, nativeArgTrap, "SafeEarlyReturnBool"));
        Assert.Empty(Check(pe, nativeUserNullCheck, "FallthroughCall"));
        Assert.Empty(Check(pe, nativeArgTrap, "PostIfContinuation"));
    }
}
