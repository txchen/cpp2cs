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
    [InlineData("ARRAY_INDEX_OFFSET_MISMATCH")]
    public void DetectArrayIndexOffsetMismatchWithoutFlaggingLoopsOrLengthBounds(string code)
    {
        using var pe = Compile("""
            class Table
            {
                public static int Direct(int[] items, int index) => items[index];
                public static int MinusOne(int[] items, int index) => items[index - 1];
                public static int PlusOne(int[] items, int index) => items[index + 1];
                public static int LocalMinusOne(int[] items, int index) { int slot = index - 1; return items[slot]; }
                public static int LastElement(int[] items, int index) => items[items.Length - 1];
                public static int NeighborSum(int[] items, int index) => items[index] + items[index - 1];
                public static int SumLoop(int[] items, int index)
                {
                    int total = 0;
                    for (int i = 0; i < items.Length; i++) total += items[i];
                    return total;
                }
                public static int LoopFromIndex(int[] items, int index)
                {
                    int total = 0;
                    for (int i = index; i < items.Length; i++) total += items[i];
                    return total;
                }
                public static int PartialUnresolved(int[] items, int index) => items[index - 1] + items[items.Length - 1];
            }
            class FieldIndexed
            {
                public int[] items;
                public int slot;
                public int FieldDirect() => items[slot];
                public int FieldMinusOne() => items[slot - 1];
            }
            """);
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));
        var nativeDirect = Body(1) with { CompleteExtent = true, ArrayIndexLoads = [new(128, "arg0", "arg1", 0)] };
        var nativeMinusOne = Body(1) with { CompleteExtent = true, ArrayIndexLoads = [new(128, "arg0", "arg1", -1)] };

        Assert.Empty(ArrayIndexParity.Compare(nativeDirect, ReadCil("Direct"), 0));
        Assert.Empty(ArrayIndexParity.Compare(nativeMinusOne, ReadCil("MinusOne"), 0));
        Assert.Equal(code, Assert.Single(ArrayIndexParity.Compare(nativeDirect, ReadCil("MinusOne"), 0)).Code);
        Assert.Equal(code, Assert.Single(ArrayIndexParity.Compare(nativeDirect, ReadCil("PlusOne"), 0)).Code);
        Assert.Equal(code, Assert.Single(ArrayIndexParity.Compare(nativeDirect, ReadCil("LocalMinusOne"), 0)).Code);
        Assert.Equal(code, Assert.Single(ArrayIndexParity.Compare(nativeMinusOne, ReadCil("Direct"), 0)).Code);
        Assert.Empty(ArrayIndexParity.Compare(nativeDirect, ReadCil("LastElement"), 0));
        Assert.Empty(ArrayIndexParity.Compare(nativeDirect, ReadCil("NeighborSum"), 0));
        Assert.Empty(ArrayIndexParity.Compare(nativeDirect, ReadCil("SumLoop"), 0));
        Assert.Empty(ArrayIndexParity.Compare(nativeMinusOne, ReadCil("LoopFromIndex"), 0));
        Assert.Empty(ArrayIndexParity.Compare(nativeDirect, ReadCil("PartialUnresolved"), 0));

        // Verify native x86-64 extraction for direct [rcx+rdx*4+0x20], folded [rcx+rdx*4+0x1c], dec edx; movsxd rax, edx; [rcx+rax*4+0x20], and mismatched scale.
        MethodContract NativeSlice(string hex)
        {
            var s = new BinarySample();
            s.Set(5, 8, 3);
            s.Set(5, 12, 0);
            s.Tables[5][24] = 0x96; // public static
            s.Tables[5][30] = 2; // 2 parameters: int[] items, int index
            s.Tables[10].AddRange(BinarySample.Words(s.Name("items"), 0x08000001, 4, s.Name("index"), 0x08000002, 3));
            s.Word(176, 5);
            s.Pointer(184, 800);
            foreach (var (n, offset) in new[] { 264, 368, 384, 900, 916 }.Index()) s.Pointer(800 + 8 * n, offset);
            s.Data(900, 0, 0, 8 << 16); // System.Int32
            s.Pointer(916, 900);
            s.Data(924, 0x1d << 16); // SZARRAY of Int32
            Convert.FromHexString(hex).CopyTo(s.Image, 512);
            return s.Root();
        }
        var directNative = NativeSlice("4863c28b448120c3"); // movsxd rax, edx; mov eax, [rcx+rax*4+0x20]; ret
        var foldedMinus = NativeSlice("4863c28b44811cc3"); // movsxd rax, edx; mov eax, [rcx+rax*4+0x1c]; ret
        var decMinus = NativeSlice("ffca4863c28b448120c3"); // dec edx; movsxd rax, edx; mov eax, [rcx+rax*4+0x20]; ret
        var badScale = NativeSlice("4863c20fb6448120c3"); // movsxd rax, edx; movzx eax, byte ptr [rcx+rax*4+0x20]; ret
        Assert.Equal(0, Assert.Single(directNative.ArrayIndexLoads).Offset);
        Assert.Equal(-1, Assert.Single(foldedMinus.ArrayIndexLoads).Offset);
        Assert.Equal(-1, Assert.Single(decMinus.ArrayIndexLoads).Offset);
        Assert.Equal("?", Assert.Single(badScale.ArrayIndexLoads).Index);
        Assert.Empty(ArrayIndexParity.Compare(badScale, ReadCil("MinusOne"), BinarySample.Base));
        Assert.Equal(code, Assert.Single(ArrayIndexParity.Compare(directNative, ReadCil("MinusOne"), BinarySample.Base)).Code);
        Assert.Equal(code, Assert.Single(ArrayIndexParity.Compare(decMinus, ReadCil("Direct"), BinarySample.Base)).Code);

        // Verify native System.Int32 scalar field tracking via movsxd into array index load.
        var fieldSample = new BinarySample();
        fieldSample.Set(19, 0, fieldSample.Name("FieldIndexed"));
        fieldSample.Set(19, 28, 1);
        fieldSample.Tables[19][68] = 2;
        fieldSample.Set(5, 0, fieldSample.Name("Direct"));
        fieldSample.Set(5, 8, 3);
        fieldSample.Tables[5][24] = 0x86; // public instance
        fieldSample.Tables[11].AddRange(BinarySample.Words(fieldSample.Name("items"), 4, 0x04000001, fieldSample.Name("slot"), 3, 0x04000002));
        fieldSample.Word(176, 5);
        fieldSample.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900, 916 }.Index()) fieldSample.Pointer(800 + 8 * n, offset);
        fieldSample.Data(900, 0, 0, 8 << 16); // System.Int32
        fieldSample.Pointer(916, 900);
        fieldSample.Data(924, 0x1d << 16); // SZARRAY of Int32
        fieldSample.Pointer(216, 940);
        fieldSample.Pointer(940, 956);
        fieldSample.Data(956, 16, 24);
        // mov rax, [rcx+0x10]; movsxd rdx, dword ptr [rcx+0x18]; mov eax, [rax+rdx*4+0x20]; ret
        Convert.FromHexString("488b4110486351188b449020c3").CopyTo(fieldSample.Image, 512);
        var fieldNative = fieldSample.Root();
        var fieldLoad = Assert.Single(fieldNative.ArrayIndexLoads);
        Assert.Equal(("this.items", "this.slot", 0), (fieldLoad.Array, fieldLoad.Index, fieldLoad.Offset));
        Assert.Empty(ArrayIndexParity.Compare(fieldNative, ReadCil("FieldDirect"), BinarySample.Base));
        Assert.Equal(code, Assert.Single(ArrayIndexParity.Compare(fieldNative, ReadCil("FieldMinusOne"), BinarySample.Base)).Code);
    }

    [Fact]
    public void FlagFabricatedDestructiveStorageCallsAsExtraCriticalCall()
    {
        using var pe = Compile("""
            namespace UnityEngine { public static class PlayerPrefs { public static void DeleteKey(string key) {} public static void DeleteAll() {} } }
            class Saver
            {
                public static void DeleteFile(string p) => System.IO.File.Delete(p);
                public static void DeleteDir(string p) => System.IO.Directory.Delete(p, true);
                public static void DeletePrefKey(string k) => UnityEngine.PlayerPrefs.DeleteKey(k);
                public static void DeleteAllPrefs() => UnityEngine.PlayerPrefs.DeleteAll();
            }
            """, "UnityEngine.CoreModule");
        var empty = Body(1) with { CompleteExtent = true };
        Assert.Contains(IlCalls.Compare(empty, 0, pe, Token(pe, "DeleteFile")), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Contains(IlCalls.Compare(empty, 0, pe, Token(pe, "DeleteDir")), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Contains(IlCalls.Compare(empty, 0, pe, Token(pe, "DeletePrefKey")), f => f.Code == "EXTRA_CRITICAL_CALL");
        Assert.Contains(IlCalls.Compare(empty, 0, pe, Token(pe, "DeleteAllPrefs")), f => f.Code == "EXTRA_CRITICAL_CALL");

        var nativeWithFileDelete = empty with
        {
            Calls = [new CallSite(0, ["mscorlib.dll!System.IO.File::Delete(System.String)->System.Void"]) { Result = new("System.Void", Register.None, false, null) }]
        };
        Assert.DoesNotContain(IlCalls.Compare(nativeWithFileDelete, 0, pe, Token(pe, "DeleteFile")), f => f.Code == "EXTRA_CRITICAL_CALL");
        var noopHandle = MetadataTokens.MethodDefinitionHandle(Token(pe, "DeleteAllPrefs") & 0xffffff);
        Assert.Empty(ShimParity.Compare(nativeWithFileDelete, true, pe, noopHandle, new Dictionary<string, MethodDefinitionHandle>(), Reports.Policy(null)));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CheckPostTrapMutationsOnlyOnBackEdges(bool indirect)
    {
        var decoder = new Amd64();
        var branch = decoder.Decode([0x74, 0x20], 20);
        var store = decoder.Decode(Convert.FromHexString("48895110"), 22);
        var guard = new BasicBlock(10, [], [new("next", 20, [])]);
        var loop = new BasicBlock(20, [branch, store], [new("next", indirect ? 30UL : 20UL, [])]);
        var tail = new BasicBlock(30, [], [new("goto", 20, [])]);
        bool Protected(BasicBlock block)
        {
            var predecessors = new[] { guard, block, tail }.SelectMany(b => b.Edges.Select(e => (Block: b, e.Target)))
                .ToLookup(e => e.Target, e => e.Block);
            return Slice.GuardProtectsTrap(10, (10, 20), block, branch.IP, predecessors, i => i.IP == store.IP);
        }
        Assert.False(Protected(loop));
        Assert.True(Protected(loop with { Instructions = [branch] }));
        Assert.True(Protected(loop with { Edges = [] }));
    }

    [Fact]
    public void SuppressNullElseFallthroughOnCallvirtDerefCalleeFaultAndNativeMemoryNullCheck()
    {
        const string source = """
            using System.Collections.Generic;
            class ChildNode { public bool Flag; static int _detached; public void Detach() { _detached++; } }
            class Sample
            {
                List<int> _items;
                ChildNode _child;
                ChildNode Config;
                int _state;
                void Guard() { if (Config != null && Config.Flag) _state = 1; else _state = 2; }
                void ClearFirst()
                {
                    _items.Clear();
                    if (_items == null || _items.Count == 0)
                        _items = new List<int>();
                }
                void DetachThenCheck()
                {
                    _child.Detach();
                    if (_child != null && _child.Flag)
                        _state = 1;
                    else
                        _state = 2;
                }
                void RefreshViaHelper()
                {
                    if (_items == null || _items.Count == 0)
                        ResetItems();
                }
                void RefreshViaVirtualHelper()
                {
                    if (_items == null || _items.Count == 0)
                        VirtualResetItems();
                }
                void ResetItems()
                {
                    _items.Clear();
                    _items.Add(1);
                }
                public virtual void VirtualResetItems()
                {
                    _items.Clear();
                    _items.Add(1);
                }
            }
            """;
        using var pe = Compile(source);
        Finding[] Check(string name, string origin, MethodContract? original = null)
        {
            var reader = pe.GetMetadataReader();
            var handle = MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff);
            var decoded = CilBody.Read(pe.GetMethodBody(reader.GetMethodDefinition(handle).RelativeVirtualAddress), reader);
            var candidate = CilContract.Read(pe, handle, decoded: decoded);
            var native = original ?? Body(1) with { CompleteExtent = true, NullTraps = [new(0x1000, origin)] };
            return NullFallthroughParity.Compare(native, candidate, decoded, 0, pe);
        }

        Assert.Empty(Check("ClearFirst", "this._items"));
        Assert.Empty(Check("RefreshViaHelper", "this._items"));
        Assert.Equal("NULL_ELSE_FALLTHROUGH", Assert.Single(Check("DetachThenCheck", "this._child")).Code);
        Assert.Equal("NULL_ELSE_FALLTHROUGH", Assert.Single(Check("RefreshViaVirtualHelper", "this._items")).Code);

        static BinarySample BuildNativeNullSample(byte[] code, int nullThrowRva)
        {
            var s = new BinarySample();
            s.Set(19, 0, s.Name("Holder")); s.Set(19, 28, 1); s.Tables[19][68] = 1;
            s.Set(5, 0, s.Name("Check")); s.Set(5, 24, 0x86); s.Data(272, 1 << 16);
            s.Tables[11].AddRange(BinarySample.Words(s.Name("Config"), 1, 0x04000001));
            s.Pointer(280, 1000); s.Data(1000, 16);
            code.CopyTo(s.Image, 512);
            BinarySample.Put(s.Image, 264, 0x2300);
            BinarySample.Put(s.Image, 268, 64);
            s.Data(768 + 20, 1, 1, 0x2340, 0x2350, 0x2360);
            s.Data(832, nullThrowRva);
            s.Data(848, 0x2380);
            s.Data(864, 0);
            System.Text.Encoding.ASCII.GetBytes("il2cpp_codegen_raise_null_reference_exception\0").CopyTo(s.Image, 1024 + 896);
            return s;
        }

        // Without leading memory null check:
        // 00: 48 8b 41 10    mov rax, [rcx+10h]
        // 04: 48 85 c0       test rax, rax
        // 07: 74 01          je +1 (-> 0a)
        // 09: c3             ret
        // 0a: e8 21 00 00 00 call +0x21 (RVA 0x1030)
        // 0f: cc             int3
        var withoutCheck = BuildNativeNullSample(Convert.FromHexString("488b41104885c07401c3e821000000cc"), 0x1030).Root();
        Assert.Equal("this.Config", Assert.Single(withoutCheck.NullTraps).Origin);
        Assert.Empty(withoutCheck.NullBranches);

        var guarded = BuildNativeNullSample(Convert.FromHexString("488b41104885c074054885c07401c3e81c000000cc"), 0x1030).Root();
        Assert.Contains(guarded.Predicates, p => p.IsNullTrap);
        Assert.Equal("this.Config", Assert.Single(guarded.NullBranches).Origin);
        Assert.Empty(guarded.NullTraps);
        Assert.Empty(Check("Guard", "this.Config", guarded));
        var failure = Assert.Single(Check("Guard", "this.Config", withoutCheck));
        Assert.Equal(("NULL_ELSE_FALLTHROUGH", "HIGH"), (failure.Code, failure.Severity));

        var projected = BuildNativeNullSample(Convert.FromHexString("4883791000740d488b41104885c07405488b4010c3e816000000cc"), 0x1030).Root();
        Assert.Contains(projected.Guards, g => g.Reason == "cold null fault");
        Assert.Empty(projected.NullTraps);

        var bypass = BuildNativeNullSample(Convert.FromHexString("85d27409488b41104885c07409488b41104885c07401c3e814000000cc"), 0x1030).Root();
        Assert.Equal("this.Config", Assert.Single(bypass.NullBranches).Origin);
        Assert.Equal("this.Config", Assert.Single(bypass.NullTraps).Origin);

        var replaced = BuildNativeNullSample(Convert.FromHexString("488b41104885c0740d48895110488b41104885c07401c3e814000000cc"), 0x1030).Root();
        Assert.Equal("this.Config", Assert.Single(replaced.NullTraps).Origin);

        var alias = BuildNativeNullSample(Convert.FromHexString("488b41104885c0741148c7421000000000488b41104885c07401c3e810000000cc"), 0x1030);
        alias.Set(5, 12, 0);
        alias.Tables[5][30] = 1;
        alias.Tables[10].AddRange(BinarySample.Words(alias.Name("other"), 0x08000001, 1));
        var aliased = alias.Root();
        Assert.Contains(aliased.Fields, f => f.IsWrite && f.Receiver == "arg0" && f.Field == "Config");

        var unknown = BuildNativeNullSample(Convert.FromHexString("488b41104885c0741149c7401000000000488b41104885c07401c3e810000000cc"), 0x1030).Root();
        Assert.DoesNotContain(unknown.Fields, f => f.IsWrite);
        foreach (var mutated in new[] { aliased, unknown })
        {
            Assert.Equal("this.Config", Assert.Single(mutated.NullTraps).Origin);
            Assert.Contains(Check("Guard", "this.Config", mutated), f => f.Code == "NULL_ELSE_FALLTHROUGH" && f.Severity == "HIGH");
        }
        var spill = BuildNativeNullSample(Convert.FromHexString("488b41104885c0740e4889542420488b41104885c07401c3e813000000cc"), 0x1030).Root();
        Assert.Contains(spill.Predicates, p => p.IsNullTrap);
        Assert.Empty(spill.NullTraps);

        // With dominating memory-operand user null check (cmp qword ptr [rcx+10h], 0; je ret):
        // 00: 48 83 79 10 00 cmp qword ptr [rcx+10h], 0
        // 05: 74 09          je +9 (-> 10: ret)
        // 07: 48 8b 41 10    mov rax, [rcx+10h]
        // 0b: 48 85 c0       test rax, rax
        // 0e: 74 01          je +1 (-> 11: trap)
        // 10: c3             ret
        // 11: e8 1a 00 00 00 call +0x1a (RVA 0x1030)
        // 16: cc             int3
        var withDominatingCheck = BuildNativeNullSample(Convert.FromHexString("48837910007409488b41104885c07401c3e81a000000cc"), 0x1030).Root();
        Assert.Empty(withDominatingCheck.NullTraps);
        Assert.Equal("this.Config", Assert.Single(withDominatingCheck.NullBranches).Origin);

        // With memory-operand null check on an unrelated branch (does NOT dominate the trap):
        // 00: 85 d2          test edx, edx
        // 02: 74 08          je +8 (-> 0c: unchecked arm)
        // 04: 48 83 79 10 00 cmp qword ptr [rcx+10h], 0
        // 09: 74 0b          je +11 (-> 16: ret)
        // 0b: c3             ret
        // 0c: 48 8b 41 10    mov rax, [rcx+10h]
        // 10: 48 85 c0       test rax, rax
        // 13: 74 02          je +2 (-> 17: trap)
        // 15: c3             ret
        // 16: c3             ret
        // 17: e8 14 00 00 00 call +0x14 (RVA 0x1030)
        // 1c: cc             int3
        var withUnrelatedCheck = BuildNativeNullSample(Convert.FromHexString("85d274084883791000740bc3488b41104885c07402c3c3e814000000cc"), 0x1030).Root();
        Assert.Equal("this.Config", Assert.Single(withUnrelatedCheck.NullTraps).Origin);

        // Shared continuation: if (optional && this.Config == null) return; this.Config.Use();
        // The unchecked !optional path enters the same continuation 0x0b, so the guard's non-null edge does NOT protect the trap.
        // 00: 85 d2          test edx, edx
        // 02: 74 07          je +7 (-> 0b: shared continuation)
        // 04: 48 83 79 10 00 cmp qword ptr [rcx+10h], 0
        // 09: 74 0a          je +10 (-> 15: ret)
        // 0b: 48 8b 41 10    mov rax, [rcx+10h]
        // 0f: 48 85 c0       test rax, rax
        // 12: 74 02          je +2 (-> 16: trap)
        // 14: c3             ret
        // 15: c3             ret
        // 16: e8 15 00 00 00 call +0x15 (RVA 0x1030)
        // 1b: cc             int3
        var withSharedContinuation = BuildNativeNullSample(Convert.FromHexString("85d274074883791000740a488b41104885c07402c3c3e815000000cc"), 0x1030).Root();
        Assert.Equal("this.Config", Assert.Single(withSharedContinuation.NullTraps).Origin);
    }

    [CatalogTheory]
    [InlineData("FLOAT_THRESHOLD_COMPARE_MISSING")]
    public void DetectMissingPreWriteFloatThresholdCompare(string code)
    {
        const string source = """
            class Meter
            {
                double _level;
                void OnEmpty() {}
                public void EdgeTrigger(double next)
                {
                    double prev = _level;
                    bool wasLow = prev < 1e-5;
                    _level = next;
                    if (!wasLow && _level < 1e-5) OnEmpty();
                }
                public void PostWriteOnly(double next)
                {
                    _level = next;
                    if (_level < 1e-5) OnEmpty();
                }
                public void SiblingWriteBeforeRead(bool flag, double next)
                {
                    if (flag) _level = next;
                    if (_level < 1e-5) OnEmpty();
                }
                public void DisjointReturn(bool flag, double next)
                {
                    if (flag)
                    {
                        if (_level < 1e-5) OnEmpty();
                        return;
                    }
                    _level = next;
                }
                public void DoubleBoundary(double next)
                {
                    bool high = _level > 16777216.0;
                    _level = next;
                    if (high) OnEmpty();
                }
                public void NarrowedBoundary(double next)
                {
                    bool high = (float)_level > 16777216f;
                    _level = next;
                    if (high) OnEmpty();
                }
                public void TrivialThreshold(double next)
                {
                    double prev = _level;
                    bool wasZero = prev < 0.0;
                    bool wasOne = prev < 1.0;
                    _level = next;
                    if (!wasZero && !wasOne && _level < 0.0) OnEmpty();
                }
                public void TrivialPostOnly(double next)
                {
                    _level = next;
                    if (_level < 0.0) OnEmpty();
                }
            }
            """;
        using var pe = Compile(source);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        var expected = Read("EdgeTrigger");
        var postOnly = Read("PostWriteOnly");
        var finding = Assert.Single(FieldGuardParity.Compare(expected, postOnly, 0));
        Assert.Equal(code, finding.Code);
        Assert.Equal("HIGH", finding.Severity);
        Assert.Empty(FieldGuardParity.Compare(expected, expected, 0));
        Assert.Equal(code, Assert.Single(FieldGuardParity.Compare(expected, Read("SiblingWriteBeforeRead"), 0)).Code);
        Assert.Empty(FieldGuardParity.Compare(Read("DisjointReturn"), postOnly, 0));
        Assert.Equal(code, Assert.Single(FieldGuardParity.Compare(Read("DoubleBoundary"), Read("NarrowedBoundary"), 0)).Code);
        Assert.Empty(FieldGuardParity.Compare(Read("TrivialThreshold"), Read("TrivialPostOnly"), 0));
    }

    [Fact]
    public void ResolveAndVerifyIndirectVirtualVtableCalls()
    {
        // Build a synthetic binary with System.Object::Equals(object, object) for vtable base calibration (0x138)
        // and a derived actor hierarchy calling a virtual slot via [klass + 0x178] without any static MethodInfo*.
        var s = new BinarySample();
        var typeRow = s.Tables[19].ToArray();
        var methodRow = s.Tables[5].ToArray();
        s.Tables[19].Clear();
        s.Tables[5].Clear();
        s.Set(20, 12, 3);
        s.Word(176, 7); s.Pointer(184, 1840);
        s.Pointer(1840, 264); s.Pointer(1848, 368); s.Pointer(1856, 384);
        s.Pointer(1864, 1904); s.Pointer(1872, 1920); s.Pointer(1880, 1936); s.Pointer(1888, 1952);
        s.Data(1904, 0, 0, 0x1c0000); // type 3: System.Object
        s.Data(1920, 1, 0, 0x120000); // type 4: BaseActor
        s.Data(1936, 2, 0, 0x120000); // type 5: Runner
        s.Data(1952, 0, 0, 0x010000); // type 6: System.Void
        s.Word(48, 5); s.Pointer(56, 1600);
        s.Word(208, 3); s.Pointer(216, 2000); s.Word(224, 3); s.Pointer(232, 2040);
        s.Pointer(2040, 304); s.Pointer(2048, 304); s.Pointer(2056, 304);

        void AddType(int idx, string ns, string name, int parent, int firstMethod, int methodCount, int token)
        {
            int off = idx * 88;
            s.Tables[19].AddRange(typeRow);
            s.Set(19, off, s.Name(name));
            s.Set(19, off + 4, s.Name(ns));
            s.Set(19, off + 8, 3 + idx);
            s.Set(19, off + 16, parent);
            s.Set(19, off + 28, 1);
            s.Set(19, off + 36, firstMethod);
            s.Tables[19][off + 64] = (byte)methodCount;
            s.Set(19, off + 84, token);
        }
        void AddMethod(int idx, string name, int owner, int retType, int paramStart, int paramCount, int token, int flags, int slot, ulong entry)
        {
            int p = idx * 32;
            s.Tables[5].AddRange(methodRow);
            s.Set(5, p, s.Name(name));
            s.Set(5, p + 4, owner);
            s.Set(5, p + 8, retType);
            s.Set(5, p + 12, paramStart);
            s.Set(5, p + 20, token);
            s.Set(5, p + 24, flags);
            s.Set(5, p + 28, (slot & 0xffff) | (paramCount << 16));
            if (entry != 0) s.Word(1600 + idx * 8, entry);
        }

        // Parameters for Object.Equals(object) and Object.Equals(object, object) and Run(BaseActor)
        s.Tables[10].AddRange(BinarySample.Words(s.Name("a"), 0x08000001, 3));
        s.Tables[10].AddRange(BinarySample.Words(s.Name("a"), 0x08000002, 3));
        s.Tables[10].AddRange(BinarySample.Words(s.Name("b"), 0x08000003, 3));
        s.Tables[10].AddRange(BinarySample.Words(s.Name("actor"), 0x08000004, 4));

        // Type 0: System.Object (methods 0: virtual Equals(object) slot 0, 1: static Equals(object, object))
        AddType(0, "System", "Object", -1, 0, 2, 0x02000001);
        AddMethod(0, "Equals", 0, 2, 0, 1, 0x06000001, 0x0046, 0, BinarySample.Base + 0x1000);
        AddMethod(1, "Equals", 0, 2, 1, 2, 0x06000002, 0x0016, 0xffff, BinarySample.Base + 0x1020);
        // Type 1: BaseActor (method 2: virtual AdvanceSample() slot 4)
        AddType(1, "", "BaseActor", 3, 2, 1, 0x02000002);
        AddMethod(2, "AdvanceSample", 1, 6, 0, 0, 0x06000003, 0x0046, 4, BinarySample.Base + 0x1040);
        // Type 2: Runner (method 3: Run(BaseActor), method 4: RunUnknown())
        AddType(2, "", "Runner", 3, 3, 2, 0x02000003);
        AddMethod(3, "Run", 2, 6, 3, 1, 0x06000004, 0x0016, 0xffff, BinarySample.Base + 0x1060);
        AddMethod(4, "RunUnknown", 2, 6, 0, 0, 0x06000005, 0x0016, 0xffff, BinarySample.Base + 0x10A0);

        // Method 0: ret
        s.Image[512] = 0xc3;
        // Method 1 (Object.Equals(a, b)): mov r8, [rcx]; mov rax, [r8+138h]; mov r8, [r8+140h]; jmp rax
        Convert.FromHexString("4c8b01498b80380100004d8b8040010000ffe0").CopyTo(s.Image, 512 + 0x20);
        // Method 2 (BaseActor.AdvanceSample): ret
        s.Image[512 + 0x40] = 0xc3;
        // Method 3 (Runner.Run(BaseActor actor)): sub rsp, 28h; mov rdx, [rcx]; mov rax, [rdx+178h]; mov rdx, [rdx+180h]; call rax; add rsp, 28h; ret
        Convert.FromHexString("4883ec28488b11488b8278010000488b9280010000ffd04883c428c3").CopyTo(s.Image, 512 + 0x60);
        // Method 4 (Runner.RunUnknown()): sub rsp, 28h; mov rdx, [r8]; mov rax, [rdx+178h]; mov rdx, [rdx+180h]; mov rcx, r8; call rax; add rsp, 28h; ret
        Convert.FromHexString("4883ec28498b10488b8278010000488b92800100004c89c1ffd04883c428c3").CopyTo(s.Image, 512 + 0xA0);

        MethodContract Extract(string key) => s.Read((image, meta) =>
        {
            var reg = Registrations.Find(image, meta);
            return Slice.Extract(image, meta, reg, new(image, meta, reg), key)[0];
        });
        var runContract = Extract("Sample.dll!0x06000004");
        var resolvedCall = Assert.Single(runContract.Calls);
        Assert.Equal("Sample.dll!BaseActor::AdvanceSample()->System.Void slot 4", Assert.Single(resolvedCall.Candidates));
        Assert.Equal(4, resolvedCall.Slot);

        var unknownContract = Extract("Sample.dll!0x06000005");
        var unresolvedCall = Assert.Single(unknownContract.Calls);
        Assert.Empty(unresolvedCall.Candidates);

        const string source = """
            public class BaseActor { public virtual void AdvanceSample() {} }
            public class DerivedActor : BaseActor { public override void AdvanceSample() {} }
            public class ShadowActor : BaseActor { public new virtual void AdvanceSample() {} }
            public class Runner
            {
                public static void Omitted(BaseActor actor) {}
                public static void OmittedWithTry(BaseActor actor) { try { } finally { } }
                public static void PresentBase(BaseActor actor) { actor.AdvanceSample(); }
                public static void PresentDerived(DerivedActor actor) { actor.AdvanceSample(); }
                public static void PresentShadow(ShadowActor actor) { actor.AdvanceSample(); }
                public static void PresentWithTry(BaseActor actor) { try { actor.AdvanceSample(); } finally { } }
            }
            """;
        using var pe = Compile(source, "Sample");

        // Omitted virtual call and derived new-slot shadowing are flagged.
        Assert.Equal("CALLEE_MISSING", Assert.Single(IlCalls.Compare(runContract, BinarySample.Base, pe, Token(pe, "Omitted"))).Code);
        Assert.Equal("CALLEE_MISSING", Assert.Single(IlCalls.Compare(runContract with { OpaqueHandler = true }, BinarySample.Base, pe, Token(pe, "OmittedWithTry"))).Code);
        Assert.Equal("CALLEE_MISSING", Assert.Single(IlCalls.Compare(runContract, BinarySample.Base, pe, Token(pe, "PresentShadow"), originalMethod: _ => true)).Code);

        // Present virtual call (exact base, derived override, and inside try/finally) passes.
        Assert.Empty(IlCalls.Compare(runContract, BinarySample.Base, pe, Token(pe, "PresentBase")));
        Assert.Empty(IlCalls.Compare(runContract, BinarySample.Base, pe, Token(pe, "PresentDerived")));
        Assert.Empty(IlCalls.Compare(runContract with { OpaqueHandler = true }, BinarySample.Base, pe, Token(pe, "PresentWithTry")));

        // Unknown receiver abstains cleanly.
        Assert.Empty(IlCalls.Compare(unknownContract, BinarySample.Base, pe, Token(pe, "Omitted")));
    }

    [CatalogTheory]
    [InlineData("SWITCH_FIELD_WRITE_MISMATCH")]
    public void DetectSwappedSwitchCaseFieldWrites(string code)
    {
        const string source = """
            using System;
            public class StateRouter
            {
                Action _onEnter;
                Action _onExit;
                Action _onPause;
                bool _dirty;

                void ApplyEnter(Action callback) { _onEnter = callback; }

                public void Expected(int state, Action callback)
                {
                    switch (state)
                    {
                        case 1: _onEnter = callback; break;
                        case 2: _onExit = callback; break;
                        case 3: _onPause = callback; break;
                    }
                }

                public void Swapped(int state, Action callback)
                {
                    switch (state)
                    {
                        case 1: _onExit = callback; break;
                        case 2: _onEnter = callback; break;
                        case 3: _onPause = callback; break;
                    }
                }

                public void MergedCases(int state, Action callback)
                {
                    switch (state)
                    {
                        case 1:
                        case 2:
                            _onExit = callback;
                            break;
                        case 3:
                            _onPause = callback;
                            break;
                    }
                }

                public void HelperDelegated(int state, Action callback)
                {
                    switch (state)
                    {
                        case 1: ApplyEnter(callback); break;
                        case 2: _onExit = callback; break;
                        case 3: _onPause = callback; break;
                    }
                }

                public void DuplicatedCommonWrite(int state, Action callback)
                {
                    switch (state)
                    {
                        case 1: _onEnter = callback; _dirty = true; break;
                        case 2: _onExit = callback; _dirty = true; break;
                        case 3: _onPause = callback; _dirty = true; break;
                    }
                }

                public void HoistedCommonWrite(int state, Action callback)
                {
                    switch (state)
                    {
                        case 1: _onEnter = callback; break;
                        case 2: _onExit = callback; break;
                        case 3: _onPause = callback; break;
                    }
                    _dirty = true;
                }

                public void ChainExpected(int state, Action callback)
                {
                    if (state == 100) _onEnter = callback;
                    else if (state == 200) _onExit = callback;
                }

                public void ChainSwapped(int state, Action callback)
                {
                    if (state == 100) _onExit = callback;
                    else if (state == 200) _onEnter = callback;
                }

                bool _walk;
                bool _run;

                public void PerCaseBoolFlags(int mode)
                {
                    switch (mode)
                    {
                        case 1: _walk = true; _run = false; break;
                        case 2: _walk = false; _run = true; break;
                    }
                }

                public void PreSwitchClearBoolFlags(int mode)
                {
                    _walk = false;
                    _run = false;
                    switch (mode)
                    {
                        case 1: _walk = true; break;
                        case 2: _run = true; break;
                    }
                }

                public enum StepKind { Zero = 0, One = 1 }

                public void TwoCaseEnumExpected(StepKind kind, Action callback)
                {
                    switch (kind)
                    {
                        case StepKind.Zero: _onEnter = callback; break;
                        case StepKind.One: _onExit = callback; break;
                    }
                }

                public void TwoCaseEnumSwapped(StepKind kind, Action callback)
                {
                    switch (kind)
                    {
                        case StepKind.Zero: _onExit = callback; break;
                        case StepKind.One: _onEnter = callback; break;
                    }
                }
            }
            """;
        using var pe = Compile(source);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        var expected = Read("Expected");
        var swapped = Read("Swapped");

        // Method-wide FIELD_MISSING is 0 because both fields are written somewhere in the method.
        Assert.Empty(FieldParity.Compare(expected, 0, pe, Token(pe, "Swapped")));

        // Swapped cases 1 and 2 are caught.
        var findings = SwitchFieldWriteParity.Compare(expected, swapped, 0);
        Assert.Equal(2, findings.Length);
        Assert.All(findings, f => { Assert.Equal(code, f.Code); Assert.Equal("HIGH", f.Severity); });

        // Constant-equality dispatch chain swap is also caught.
        var chainFindings = SwitchFieldWriteParity.Compare(Read("ChainExpected"), Read("ChainSwapped"), 0);
        Assert.Equal(2, chainFindings.Length);
        Assert.All(chainFindings, f => Assert.Equal(code, f.Code));

        // 2-case enum switch starting at 0 catches swaps and passes when matching.
        var enumFindings = SwitchFieldWriteParity.Compare(Read("TwoCaseEnumExpected"), Read("TwoCaseEnumSwapped"), 0);
        Assert.Equal(2, enumFindings.Length);
        Assert.All(enumFindings, f => Assert.Equal(code, f.Code));
        Assert.Empty(SwitchFieldWriteParity.Compare(Read("TwoCaseEnumExpected"), Read("TwoCaseEnumExpected"), 0));

        // Negative non-FP tests: matching switch, merged/fallthrough cases, helper-delegated case, hoisted common write, and pre-switch clearing.
        Assert.Empty(SwitchFieldWriteParity.Compare(expected, expected, 0));
        Assert.Empty(SwitchFieldWriteParity.Compare(expected, Read("MergedCases"), 0));
        Assert.Empty(SwitchFieldWriteParity.Compare(expected, Read("HelperDelegated"), 0));
        Assert.Empty(SwitchFieldWriteParity.Compare(Read("DuplicatedCommonWrite"), Read("HoistedCommonWrite"), 0));
        Assert.Empty(SwitchFieldWriteParity.Compare(Read("PerCaseBoolFlags"), Read("PreSwitchClearBoolFlags"), 0));
    }

    [CatalogTheory]
    [InlineData("VECTOR_AXIS_COMPARE_MISMATCH")]
    public void DetectVectorAxisAndPolarityCompareMismatches(string code)
    {
        const string source = """
            namespace UnityEngine
            {
                public struct Vector2 { public float x, y; }
                public struct Vector3 { public float x, y, z; }
            }
            public class SpatialBounds
            {
                UnityEngine.Vector3 _origin;
                UnityEngine.Vector3 _limit;
                int _hits;

                public bool CompareX(UnityEngine.Vector3 a, UnityEngine.Vector3 b) => a.x < b.x;
                public bool CompareZ(UnityEngine.Vector3 a, UnityEngine.Vector3 b) => a.z < b.z;
                public bool CompareXSwappedOperands(UnityEngine.Vector3 a, UnityEngine.Vector3 b) => b.x > a.x;
                public bool CompareXNegated(UnityEngine.Vector3 a, UnityEngine.Vector3 b) => !(a.x >= b.x);
                public bool CompareLe(UnityEngine.Vector3 a, UnityEngine.Vector3 b) => a.x <= b.x;
                public bool CompareGe(UnityEngine.Vector3 a, UnityEngine.Vector3 b) => a.x >= b.x;

                public void GuardLe()
                {
                    if (_origin.x <= _limit.x) return;
                    _hits++;
                }

                public void GuardGe()
                {
                    if (_origin.x >= _limit.x) return;
                    _hits++;
                }

                public void GuardEquivalent()
                {
                    if (_origin.x > _limit.x)
                    {
                        _hits++;
                    }
                }

                public void GuardZ()
                {
                    if (_origin.z <= _limit.z) return;
                    _hits++;
                }

                public bool ComputedBoolArmA(bool fallback)
                {
                    if (_origin.x <= _limit.x) return fallback;
                    _hits++;
                    return true;
                }

                public bool ComputedBoolArmB(bool fallback)
                {
                    if (_origin.x > _limit.x)
                    {
                        _hits++;
                        return true;
                    }
                    return fallback;
                }
            }
            """;
        using var pe = Compile(source);
        MethodContract Read(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // (a) Axis swap (.x vs .z) is caught on parameters and on fields.
        var axisFinding = Assert.Single(VectorAxisCompareParity.Compare(Read("CompareX"), Read("CompareZ"), 0));
        Assert.Equal(code, axisFinding.Code);
        Assert.Equal("HIGH", axisFinding.Severity);
        var fieldAxisFinding = Assert.Single(VectorAxisCompareParity.Compare(Read("GuardLe"), Read("GuardZ"), 0));
        Assert.Equal(code, fieldAxisFinding.Code);

        // (b) Strict polarity inversion (<= vs >=) is caught on returns and on guards.
        var retPolarity = Assert.Single(VectorAxisCompareParity.Compare(Read("CompareLe"), Read("CompareGe"), 0));
        Assert.Equal(code, retPolarity.Code);
        var guardPolarity = Assert.Single(VectorAxisCompareParity.Compare(Read("GuardLe"), Read("GuardGe"), 0));
        Assert.Equal(code, guardPolarity.Code);

        // (c) Mathematically equivalent comparisons and computed-bool return arms do not false-positive.
        Assert.Empty(VectorAxisCompareParity.Compare(Read("CompareX"), Read("CompareX"), 0));
        Assert.Empty(VectorAxisCompareParity.Compare(Read("CompareX"), Read("CompareXSwappedOperands"), 0));
        Assert.Empty(VectorAxisCompareParity.Compare(Read("CompareX"), Read("CompareXNegated"), 0));
        Assert.Empty(VectorAxisCompareParity.Compare(Read("GuardLe"), Read("GuardEquivalent"), 0));
        Assert.Empty(VectorAxisCompareParity.Compare(Read("ComputedBoolArmA"), Read("ComputedBoolArmB"), 0));
    }

    [Fact]
    public void VerifyNativeSwitchFieldWriteAndVectorAxisCompare()
    {
        // 1. Native x86-64 switch dispatch chain writing sibling fields First (0x10) and Second (0x14).
        var sw = new BinarySample();
        sw.Set(19, 0, sw.Name("Router")); sw.Set(19, 28, 1); sw.Tables[19][68] = 2;
        sw.Set(5, 0, sw.Name("Route")); sw.Set(5, 12, 0); sw.Set(5, 24, 0x86); sw.Tables[5][30] = 2;
        sw.Tables[10].AddRange(BinarySample.Words(sw.Name("state"), 0x08000001, 3, sw.Name("value"), 0x08000002, 3));
        sw.Tables[11].AddRange(BinarySample.Words(sw.Name("First"), 3, 0x04000001, sw.Name("Second"), 3, 0x04000002));
        sw.Word(176, 4); sw.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index()) sw.Pointer(800 + 8 * n, offset);
        sw.Data(900, 0, 0, 8 << 16); // System.Int32
        sw.Pointer(216, 920); sw.Pointer(920, 936); sw.Data(936, 0x10, 0x14);
        // cmp edx, 1; je +6; cmp edx, 2; je +6; ret; mov [rcx+10h], r8d; ret; mov [rcx+14h], r8d; ret
        Convert.FromHexString("83fa01740683fa027406c344894110c344894114c3").CopyTo(sw.Image, 512);
        var nativeSwitch = sw.Root();

        const string swSource = """
            public class Router
            {
                int First;
                int Second;
                public void Route(int state, int value)
                {
                    switch (state)
                    {
                        case 1: First = value; break;
                        case 2: Second = value; break;
                    }
                }
                public void RouteSwapped(int state, int value)
                {
                    switch (state)
                    {
                        case 1: Second = value; break;
                        case 2: First = value; break;
                    }
                }
            }
            """;
        using var swPe = Compile(swSource);
        MethodContract ReadSw(string name) => CilContract.Read(swPe, MetadataTokens.MethodDefinitionHandle(Token(swPe, name) & 0xffffff));
        Assert.Empty(SwitchFieldWriteParity.Compare(nativeSwitch, ReadSw("Route"), BinarySample.Base));
        var swFindings = SwitchFieldWriteParity.Compare(nativeSwitch, ReadSw("RouteSwapped"), BinarySample.Base);
        Assert.Equal(2, swFindings.Length);
        Assert.All(swFindings, f => Assert.Equal("SWITCH_FIELD_WRITE_MISMATCH", f.Code));

        // 2. Native x86-64 Vector3 field component comparison: Origin.x (0x10) <= Limit.x (0x1C).
        var vec = new BinarySample();
        var typeRow = vec.Tables[19].ToArray();
        vec.Tables[19].Clear();
        vec.Set(20, 12, 2);
        // Type 0: Bounds (class) with Origin (0x10) and Limit (0x1C) of type UnityEngine.Vector3 (type descriptor 4)
        vec.Tables[19].AddRange(typeRow);
        vec.Set(19, 0, vec.Name("Bounds")); vec.Set(19, 28, 1); vec.Tables[19][68] = 2;
        // Type 1: UnityEngine.Vector3 (valuetype, Bits=1) with x, y, z
        vec.Tables[19].AddRange(typeRow);
        vec.Set(19, 88, vec.Name("Vector3")); vec.Set(19, 88 + 4, vec.Name("UnityEngine"));
        vec.Set(19, 88 + 8, 4); vec.Set(19, 88 + 28, 1); vec.Set(19, 88 + 32, 2);
        vec.Tables[19][88 + 64] = 0; vec.Tables[19][88 + 68] = 3; vec.Set(19, 88 + 80, 1); vec.Set(19, 88 + 84, 0x02000002);
        vec.Set(5, 0, vec.Name("Check")); vec.Set(5, 8, 5); vec.Set(5, 24, 0x86); // bool Check()
        vec.Tables[11].AddRange(BinarySample.Words(
            vec.Name("Origin"), 4, 0x04000001,
            vec.Name("Limit"), 4, 0x04000002,
            vec.Name("x"), 3, 0x04000003,
            vec.Name("y"), 3, 0x04000004,
            vec.Name("z"), 3, 0x04000005));
        vec.Word(176, 6); vec.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900, 916, 932 }.Index()) vec.Pointer(800 + 8 * n, offset);
        vec.Data(900, 0, 0, 12 << 16); // type 3: System.Single
        vec.Data(916, 1, 0, 0x110000); // type 4: VALUETYPE -> type 1 (UnityEngine.Vector3)
        vec.Data(932, 0, 0, 2 << 16);  // type 5: System.Boolean
        vec.Word(208, 2); vec.Pointer(216, 960);
        vec.Pointer(960, 980); vec.Pointer(968, 996);
        vec.Data(980, 0x10, 0x1C);
        vec.Data(996, 0, 4, 8);
        vec.Word(224, 2); vec.Pointer(232, 1012);
        vec.Pointer(1012, 304); vec.Pointer(1020, 304);
        // movss xmm0, [rcx+10h]; ucomiss xmm0, [rcx+1Ch]; setbe al; ret
        Convert.FromHexString("f30f1041100f2e411c0f96c0c3").CopyTo(vec.Image, 512);
        var nativeVec = vec.Root();

        const string vecSource = """
            namespace UnityEngine { public struct Vector3 { public float x, y, z; } }
            public class Bounds
            {
                UnityEngine.Vector3 Origin;
                UnityEngine.Vector3 Limit;
                public bool CheckLe() => Origin.x <= Limit.x;
                public bool CheckGe() => Origin.x >= Limit.x;
                public bool CheckZ() => Origin.z <= Limit.z;
                public bool CheckSwapped() => Limit.x >= Origin.x;
            }
            """;
        using var vecPe = Compile(vecSource);
        MethodContract ReadVec(string name) => CilContract.Read(vecPe, MetadataTokens.MethodDefinitionHandle(Token(vecPe, name) & 0xffffff));
        Assert.Empty(VectorAxisCompareParity.Compare(nativeVec, ReadVec("CheckLe"), BinarySample.Base));
        Assert.Empty(VectorAxisCompareParity.Compare(nativeVec, ReadVec("CheckSwapped"), BinarySample.Base));
        Assert.Equal("VECTOR_AXIS_COMPARE_MISMATCH", Assert.Single(VectorAxisCompareParity.Compare(nativeVec, ReadVec("CheckGe"), BinarySample.Base)).Code);
        Assert.Equal("VECTOR_AXIS_COMPARE_MISMATCH", Assert.Single(VectorAxisCompareParity.Compare(nativeVec, ReadVec("CheckZ"), BinarySample.Base)).Code);

        // 3. Native x86-64 sub-rooted switch chain (sub edx, 1; je case1; cmp edx, 1; je case2; ret).
        var subSw = new BinarySample();
        subSw.Set(19, 0, subSw.Name("Router")); subSw.Set(19, 28, 1); subSw.Tables[19][68] = 2;
        subSw.Set(5, 0, subSw.Name("Route")); subSw.Set(5, 12, 0); subSw.Set(5, 24, 0x86); subSw.Tables[5][30] = 2;
        subSw.Tables[10].AddRange(BinarySample.Words(subSw.Name("state"), 0x08000001, 3, subSw.Name("value"), 0x08000002, 3));
        subSw.Tables[11].AddRange(BinarySample.Words(subSw.Name("First"), 3, 0x04000001, subSw.Name("Second"), 3, 0x04000002));
        subSw.Word(176, 4); subSw.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index()) subSw.Pointer(800 + 8 * n, offset);
        subSw.Data(900, 0, 0, 8 << 16);
        subSw.Pointer(216, 920); subSw.Pointer(920, 936); subSw.Data(936, 0x10, 0x14);
        // sub edx, 1; je +6; cmp edx, 1; je +6; ret; mov [rcx+10h], r8d; ret; mov [rcx+14h], r8d; ret
        Convert.FromHexString("83ea01740683fa017406c344894110c344894114c3").CopyTo(subSw.Image, 512);
        var nativeSubSwitch = subSw.Root();
        Assert.Empty(SwitchFieldWriteParity.Compare(nativeSubSwitch, ReadSw("Route"), BinarySample.Base));
        Assert.Equal(2, SwitchFieldWriteParity.Compare(nativeSubSwitch, ReadSw("RouteSwapped"), BinarySample.Base).Length);

        // 4. Native Win64 adjacent 16-byte Vector3 hidden-buffer calls via [rax+disp] and chained getter origins.
        var pos = new BinarySample();
        var posTypeRow = pos.Tables[19].ToArray();
        var posMethodRow = pos.Tables[5].ToArray();
        pos.Tables[19].Clear();
        pos.Tables[5].Clear();
        pos.Set(20, 12, 3);
        pos.Word(48, 3); pos.Pointer(56, 1600);
        pos.Word(176, 7); pos.Pointer(184, 1840);
        pos.Pointer(1840, 264); pos.Pointer(1848, 368); pos.Pointer(1856, 384);
        pos.Pointer(1864, 1904); pos.Pointer(1872, 1920); pos.Pointer(1880, 1936); pos.Pointer(1888, 1952);
        pos.Data(1904, 0, 0, 12 << 16); // type 3: System.Single
        pos.Data(1920, 1, 0, 0x110000); // type 4: UnityEngine.Vector3 (type 1)
        pos.Data(1936, 2, 0, 0x120000); // type 5: UnityEngine.Transform (type 2)
        pos.Data(1952, 0, 0, 2 << 16);  // type 6: System.Boolean
        pos.Word(208, 3); pos.Pointer(216, 2000);
        pos.Pointer(2000, 2032); pos.Pointer(2008, 2048); pos.Pointer(2016, 2064);
        pos.Data(2032, 0x10); // Target at 0x10
        pos.Data(2048, 0, 4, 8); // Vector3 x,y,z
        pos.Data(2064, 0);
        pos.Word(224, 3); pos.Pointer(232, 2080);
        pos.Pointer(2080, 304); pos.Pointer(2088, 2112); pos.Pointer(2096, 304);
        pos.Data(2112, 28, 12, 0, 0); // Vector3 Il2CppTypeDefinitionSizes (instance_size = 16 + 12 = 28)

        // Type 0: Sensor (field Target: Transform at 0x10; method 0: bool ComparePos(), method 1: Transform get_transform())
        pos.Tables[19].AddRange(posTypeRow);
        pos.Set(19, 0, pos.Name("Sensor")); pos.Set(19, 8, 1); pos.Set(19, 28, 1); pos.Set(19, 32, 0); pos.Set(19, 36, 0);
        pos.Tables[19][64] = 2; pos.Tables[19][68] = 1; pos.Set(19, 84, 0x02000001);
        // Type 1: UnityEngine.Vector3 (fields x, y, z)
        pos.Tables[19].AddRange(posTypeRow);
        pos.Set(19, 88, pos.Name("Vector3")); pos.Set(19, 88 + 4, pos.Name("UnityEngine")); pos.Set(19, 88 + 8, 4);
        pos.Set(19, 88 + 28, 1); pos.Set(19, 88 + 32, 1); pos.Tables[19][88 + 64] = 0; pos.Tables[19][88 + 68] = 3;
        pos.Set(19, 88 + 80, 1); pos.Set(19, 88 + 84, 0x02000002);
        // Type 2: UnityEngine.Transform (method 2: Vector3 get_position())
        pos.Tables[19].AddRange(posTypeRow);
        pos.Set(19, 176, pos.Name("Transform")); pos.Set(19, 176 + 4, pos.Name("UnityEngine")); pos.Set(19, 176 + 8, 5);
        pos.Set(19, 176 + 28, 1); pos.Set(19, 176 + 36, 2); pos.Tables[19][176 + 64] = 1; pos.Tables[19][176 + 68] = 0;
        pos.Set(19, 176 + 84, 0x02000003);

        pos.Tables[11].AddRange(BinarySample.Words(
            pos.Name("Target"), 5, 0x04000001,
            pos.Name("x"), 3, 0x04000002,
            pos.Name("y"), 3, 0x04000003,
            pos.Name("z"), 3, 0x04000004));

        void AddPosMethod(int idx, string name, int owner, int retType, int token, ulong entry)
        {
            int p = idx * 32;
            pos.Tables[5].AddRange(posMethodRow);
            pos.Set(5, p, pos.Name(name)); pos.Set(5, p + 4, owner); pos.Set(5, p + 8, retType);
            pos.Set(5, p + 12, -1); pos.Set(5, p + 20, token); pos.Set(5, p + 24, 0x86); pos.Set(5, p + 28, 0xffff);
            pos.Word(1600 + idx * 8, entry);
        }
        AddPosMethod(0, "ComparePos", 0, 6, 0x06000001, BinarySample.Base + 0x1000);
        AddPosMethod(1, "get_transform", 0, 5, 0x06000002, BinarySample.Base + 0x1060);
        AddPosMethod(2, "get_position", 2, 4, 0x06000003, BinarySample.Base + 0x1070);

        // Method 0 (0x1000):
        //   push rbx                 ; 53
        //   sub rsp, 40h             ; 48 83 ec 40
        //   mov rbx, rcx             ; 48 89 cb
        //   call 0x1060 (get_transform) ; e8 54 00 00 00 (nextIP=0x100d, rel=0x53 -> wait: 0x1008+5=0x100d, 0x1060-0x100d=0x53)
        //   lea rcx, [rsp+30h]       ; 48 8d 4c 24 30
        //   mov rdx, rax             ; 48 89 c2
        //   call 0x1070 (get_position) ; e8 56 00 00 00 (0x1015+5=0x101a, 0x1070-0x101a=0x56)
        //   mov rdx, [rbx+10h]       ; 48 8b 53 10
        //   lea rcx, [rsp+20h]       ; 48 8d 4c 24 20
        //   call 0x1070 (get_position) ; e8 48 00 00 00 (0x1023+5=0x1028, 0x1070-0x1028=0x48)
        //   movss xmm0, [rsp+30h]    ; f3 0f 10 44 24 30 (this.get_transform.get_position.x, survived adjacent 16B buffer [rsp+20h]!)
        //   ucomiss xmm0, [rax]      ; 0f 2e 00          (this.Target.get_position.x via [rax]!)
        //   setbe al                 ; 0f 96 c0
        //   add rsp, 40h             ; 48 83 c4 40
        //   pop rbx                  ; 5b
        //   ret                      ; c3
        Convert.FromHexString("534883ec404889cbe853000000488d4c24304889c2e856000000488b5310488d4c2420e848000000f30f104424300f2e000f96c04883c4405bc3").CopyTo(pos.Image, 512);
        pos.Image[512 + 0x60] = 0xc3;
        pos.Image[512 + 0x70] = 0xc3;
        var nativePos = pos.Root();

        const string posSource = """
            namespace UnityEngine
            {
                public struct Vector3 { public float x, y, z; }
                public class Transform { public Vector3 position => default; }
            }
            public class Sensor
            {
                UnityEngine.Transform Target;
                public UnityEngine.Transform transform => null;
                public bool CompareMatch() => transform.position.x <= Target.position.x;
                public bool CompareSwapAxis() => transform.position.z <= Target.position.z;
                public bool CompareInvert() => transform.position.x >= Target.position.x;
            }
            """;
        using var posPe = Compile(posSource);
        MethodContract ReadPos(string name) => CilContract.Read(posPe, MetadataTokens.MethodDefinitionHandle(Token(posPe, name) & 0xffffff));
        Assert.Empty(VectorAxisCompareParity.Compare(nativePos, ReadPos("CompareMatch"), BinarySample.Base));
        Assert.Equal("VECTOR_AXIS_COMPARE_MISMATCH", Assert.Single(VectorAxisCompareParity.Compare(nativePos, ReadPos("CompareSwapAxis"), BinarySample.Base)).Code);
        Assert.Equal("VECTOR_AXIS_COMPARE_MISMATCH", Assert.Single(VectorAxisCompareParity.Compare(nativePos, ReadPos("CompareInvert"), BinarySample.Base)).Code);

        // 5. Native x86-64 switch using il2cpp_gc_wbarrier_set_field (lea rdx, [rcx+disp]; call writeBarrier) for reference fields.
        var wb = new BinarySample();
        wb.Set(19, 0, wb.Name("RefRouter")); wb.Set(19, 28, 1); wb.Tables[19][68] = 2;
        wb.Set(5, 0, wb.Name("RouteRef")); wb.Set(5, 12, 0); wb.Set(5, 24, 0x86); wb.Tables[5][30] = 2;
        wb.Tables[10].AddRange(BinarySample.Words(wb.Name("state"), 0x08000001, 3, wb.Name("item"), 0x08000002, 2));
        wb.Tables[11].AddRange(BinarySample.Words(wb.Name("First"), 2, 0x04000001, wb.Name("Second"), 2, 0x04000002));
        wb.Word(176, 4); wb.Pointer(184, 800);
        foreach (var (n, offset) in new[] { 264, 368, 384, 900 }.Index()) wb.Pointer(800 + 8 * n, offset);
        wb.Data(900, 0, 0, 8 << 16);
        wb.Pointer(216, 920); wb.Pointer(920, 936); wb.Data(936, 0x10, 0x18);
        // Export il2cpp_gc_wbarrier_set_field at RVA 0x1040 (offset 512 + 0x40), directory at RVA 0x2400 (data offset 1024)
        BinarySample.Put(wb.Image, 264, 0x2400); BinarySample.Put(wb.Image, 268, 64);
        wb.Data(1024 + 20, 1, 1, 0x2440, 0x2450, 0x2460);
        wb.Data(1088, 0x1040); wb.Data(1104, 0x2480); wb.Data(1120, 0);
        System.Text.Encoding.ASCII.GetBytes("il2cpp_gc_wbarrier_set_field\0").CopyTo(wb.Image, 1024 + 1152);
        // Method (0x1000):
        //   00: cmp edx, 1            ; 83 fa 01
        //   03: je +06                ; 74 06 -> 0x100b
        //   05: cmp edx, 2            ; 83 fa 02
        //   08: je +10                ; 74 10 -> 0x101a
        //   0a: ret                   ; c3
        //   0b: sub rsp, 28h          ; 48 83 ec 28
        //   0f: lea rdx, [rcx+10h]    ; 48 8d 51 10
        //   13: call 0x1040           ; e8 28 00 00 00 (next=0x1018, rel=0x28)
        //   18: add rsp, 28h; ret     ; 48 83 c4 28 c3 -> ends at 0x101d (wait: je +13 = 0x13 -> 0x100a+0x13=0x101d)
        // Let's use exact offsets:
        //   00: 83 fa 01              (next 03)
        //   03: 74 06                 (next 05, target 0b)
        //   05: 83 fa 02              (next 08)
        //   08: 74 13                 (next 0a, target 1d)
        //   0a: c3                    (next 0b)
        //   0b: 48 83 ec 28           (next 0f)
        //   0f: 48 8d 51 10           (next 13)
        //   13: e8 28 00 00 00        (next 18, target 40)
        //   18: 48 83 c4 28           (next 1c)
        //   1c: c3                    (next 1d)
        //   1d: 48 83 ec 28           (next 21)
        //   21: 48 8d 51 18           (next 25)
        //   25: e8 16 00 00 00        (next 2a, target 40)
        //   2a: 48 83 c4 28           (next 2e)
        //   2e: c3                    (next 2f)
        Convert.FromHexString("83fa01740683fa027413c34883ec28488d5110e8280000004883c428c34883ec28488d5118e8160000004883c428c3").CopyTo(wb.Image, 512);
        wb.Image[512 + 0x40] = 0xc3;
        var nativeWb = wb.Root();
        const string wbSource = """
            public class RefRouter
            {
                object First;
                object Second;
                public void RouteRef(int state, object item)
                {
                    switch (state)
                    {
                        case 1: First = item; break;
                        case 2: Second = item; break;
                    }
                }
                public void RouteRefSwapped(int state, object item)
                {
                    switch (state)
                    {
                        case 1: Second = item; break;
                        case 2: First = item; break;
                    }
                }
            }
            """;
        using var wbPe = Compile(wbSource);
        MethodContract ReadWb(string name) => CilContract.Read(wbPe, MetadataTokens.MethodDefinitionHandle(Token(wbPe, name) & 0xffffff));
        Assert.Empty(SwitchFieldWriteParity.Compare(nativeWb, ReadWb("RouteRef"), BinarySample.Base));
        Assert.Equal(2, SwitchFieldWriteParity.Compare(nativeWb, ReadWb("RouteRefSwapped"), BinarySample.Base).Length);
    }

    [CatalogTheory]
    [InlineData("COLLECTION_ADD_LITERAL_MISMATCH")]
    public void DetectCollectionAddLiteralMismatchAcrossTailMergedBranches(string code)
    {
        // Build a synthetic x86-64 native binary with:
        //   Type 0: Collector (field items: List<int> at 0x10; method 0: void Collect(int mode) at 0x1000)
        //   Type 1: System.Collections.Generic.List`1 (generic container 0, param T; method 1: void Add(T item) at 0x1080)
        //   Spec 0: List`1<System.Int32>::Add(System.Int32) -> 0x1080, metadata slot at 0x2000 + 1400
        var s = new BinarySample();
        s.Tables[14].AddRange(BinarySample.Words(1, 1, 0, 0));
        s.Tables[12].AddRange(BinarySample.Words(0, s.Name("T"), 65535, 0));

        // Type 0: Collector (method 0, field 0)
        s.Set(19, 0, s.Name("Collector")); s.Set(19, 28, 1); s.Tables[19][64] = 1; s.Tables[19][68] = 1;
        // Type 1: System.Collections.Generic.List`1 (generic container 0, method 1)
        byte[] typeRow = new byte[88];
        s.Tables[19].AddRange(typeRow);
        s.Set(19, 88, s.Name("List`1"));
        s.Set(19, 88 + 4, s.Name("System.Collections.Generic"));
        s.Set(19, 88 + 8, 7);
        s.Set(19, 88 + 12, -1);
        s.Set(19, 88 + 16, 2);
        s.Set(19, 88 + 20, -1);
        s.Set(19, 88 + 24, 0);
        s.Set(19, 88 + 28, 1);
        s.Set(19, 88 + 36, 1);
        s.Tables[19][88 + 64] = 1;
        s.Set(19, 88 + 84, 0x02000002);
        s.Set(20, 12, 2);

        // Field 0 on Collector: items (type index 5 = List<int>)
        s.Tables[11].AddRange(BinarySample.Words(s.Name("items"), 5, 0x04000001));
        // Parameters: 0 = mode (System.Int32, type 3), 1 = item (T, type 4)
        s.Tables[10].AddRange(BinarySample.Words(
            s.Name("mode"), 0x08000001, 3,
            s.Name("item"), 0x08000002, 4));
        // Method 0: void Collect(int mode) on Collector
        s.Set(5, 0, s.Name("Collect")); s.Set(5, 8, 6); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 1;
        // Method 1: void Add(T item) on List`1
        s.Tables[5].AddRange(BinarySample.Words(s.Name("Add"), 1, 6, 1, -1, 0x06000002, 0x86, 65535 | (1 << 16)));

        // Types table: 0=264, 1=368, 2=384(object), 3=1904(int32), 4=1920(VAR 0), 5=1936(List<int>), 6=1952(void), 7=1984(List`1)
        s.Word(176, 8); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1920, 1936, 1952, 1984 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 8 << 16);        // System.Int32 (ELEMENT_TYPE_I4 = 8)
        s.Data(1920, 0, 0, 0x13 << 16);     // Generic VAR 0 (T)
        s.Pointer(1936, 1968); s.Data(1944, 0x15 << 16); // GENERICINST List`1<System.Int32>
        s.Data(1952, 0, 0, 1 << 16);        // System.Void
        s.Data(1984, 1, 0, 0x12 << 16);     // CLASS type index 1 (List`1)
        s.Pointer(1968, 1984); s.Pointer(1976, 672); // generic class: type=List`1(1984), inst=672(<int>)

        // Field offsets for Type 0 (Collector): items at 0x10
        s.Word(208, 2); s.Pointer(216, 2000);
        s.Pointer(2000, 2016); s.Data(2016, 0x10);
        s.Word(224, 2); s.Pointer(232, 2032);
        s.Pointer(2032, 2048); s.Pointer(2040, 2064);

        // Method entries: method 0 -> 0x1000, method 1 -> 0x1080
        s.Word(48, 2); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1080);

        // Generic instantiations: 0 = <System.Int32>, 1 = <System.Object>
        s.Word(144, 2); s.Pointer(152, 640);
        s.Pointer(640, 672); s.Pointer(648, 688);
        s.Word(672, 1); s.Pointer(680, 704); s.Pointer(704, 1904);
        s.Word(688, 1); s.Pointer(696, 712); s.Pointer(712, 384);

        // MethodSpecs: 0 = List`1<Int32>::Add, 1 = List`1<Object>::Add
        s.Word(192, 2); s.Pointer(200, 800);
        s.Data(800, 1, 0, -1, 1, 1, -1);
        s.Word(160, 2); s.Pointer(168, 768);
        s.Data(768, 0, 0, -1, -1, 1, 1, -1, -1);

        // Generic method pointer table: 2 entries -> 0x1080
        s.Word(16, 0);
        s.Word(960, 1); s.Pointer(968, 32);
        s.Word(960 - 88, 2); s.Pointer(968 - 88, 1200);
        s.Word(1200, BinarySample.Base + 0x1080);
        s.Word(1208, BinarySample.Base + 0x1080);

        // Usage slot at 0x2000 + 1400 -> kind 6 (MethodSpec) index 0 (LSB=1 tag)
        s.Word(1400, 0xc0000001);

        // Native method 0 (0x1000) with 3-predecessor MSVC tail-merged List<int>.Add
        // passing through a shared IL2CPP NullCheck block (`test rcx, rcx; je trap`):
        //   00: sub rsp, 28h           ; 48 83 ec 28
        //   04: cmp edx, 1             ; 83 fa 01
        //   07: je  0x1012             ; 74 09
        //   09: cmp edx, 2             ; 83 fa 02
        //   0c: je  0x1019             ; 74 0b
        //   0e: xor edx, edx           ; 31 d2           (pred 1: 0)
        //   10: jmp 0x101e             ; eb 0c
        //   12: mov edx, 10            ; ba 0a 00 00 00  (pred 2: 10)
        //   17: jmp 0x101e             ; eb 05
        //   19: mov edx, 20            ; ba 14 00 00 00  (pred 3: 20, fallthrough)
        //   1e: mov rcx, [rcx+10h]     ; 48 8b 49 10     (shared_nullcheck block: 3 preds)
        //   22: test rcx, rcx          ; 48 85 c9
        //   25: je  0x1038             ; 74 11           (cold trap at 0x1038)
        //   27: mov r8, [rip+disp32]   ; 4c 8b 05 ...    (call block: 1 pred = shared_nullcheck!)
        //   2e: call 0x1080            ; e8 ...          (List<int>::Add)
        //   33: add rsp, 28h           ; 48 83 c4 28
        //   37: ret                    ; c3
        //   38: add rsp, 28h; ret      ; 48 83 c4 28 c3  (cold null-check branch)
        List<byte> nativeBytes =
        [
            0x48, 0x83, 0xec, 0x28,
            0x83, 0xfa, 0x01,
            0x74, 0x09,
            0x83, 0xfa, 0x02,
            0x74, 0x0b,
            0x31, 0xd2,
            0xeb, 0x0c,
            0xba, 0x0a, 0x00, 0x00, 0x00,
            0xeb, 0x05,
            0xba, 0x14, 0x00, 0x00, 0x00,
            0x48, 0x8b, 0x49, 0x10,
            0x48, 0x85, 0xc9,
            0x74, 0x11,
            0x4c, 0x8b, 0x05
        ];
        nativeBytes.AddRange(BinarySample.Words((0x2000 + 1400) - (0x1000 + nativeBytes.Count + 4)));
        nativeBytes.Add(0xe8);
        nativeBytes.AddRange(BinarySample.Words(0x1080 - (0x1000 + nativeBytes.Count + 4)));
        nativeBytes.AddRange([0x48, 0x83, 0xc4, 0x28, 0xc3, 0x48, 0x83, 0xc4, 0x28, 0xc3]);
        nativeBytes.ToArray().CopyTo(s.Image, 512);
        s.Image[512 + 0x80] = 0xc3;

        var native = s.Root();
        Assert.False(native.CollectionAddPartial);
        Assert.Empty(native.UnresolvedCollectionAddTypes);
        Assert.Equal([0, 10, 20], native.CollectionAddLiterals.Select(a => a.Value).Distinct().Order().ToArray());

        const string source = """
            using System;
            using System.Collections.Generic;
            enum Tag { Alpha = 1, Beta = 2 }
            enum SmallFlag : byte { One = 1, Two = 2 }
            class Collector
            {
                List<int> items;
                HashSet<int> unique;
                List<Tag> tags;
                List<object> refs;
                List<DayOfWeek> days;
                List<SmallFlag> smallFlags;

                public void MatchBranches(int mode)
                {
                    if (mode == 1) items.Add(10);
                    else if (mode == 2) items.Add(20);
                    else items.Add(0);
                }

                public void MatchTernary(int mode)
                {
                    items.Add(mode == 1 ? 10 : mode == 2 ? 20 : 0);
                }

                public void MatchWithUnrelatedObjectAdd(int mode, object obj)
                {
                    refs.Add(obj);
                    if (mode == 1) items.Add(10);
                    else if (mode == 2) items.Add(20);
                    else items.Add(0);
                }

                public void SwappedLiteral(int mode)
                {
                    if (mode == 1) items.Add(10);
                    else if (mode == 2) items.Add(99);
                    else items.Add(0);
                }

                public void MissingLiteral(int mode)
                {
                    if (mode == 1) items.Add(10);
                    else if (mode == 2) items.Add(20);
                }

                public void DroppedAll(int mode) { }

                public void ExtraLiteral(int mode)
                {
                    if (mode == 1) items.Add(10);
                    else if (mode == 2) items.Add(20);
                    else if (mode == 3) items.Add(30);
                    else items.Add(0);
                }

                public void DynamicLoop(int mode)
                {
                    for (int i = 0; i < mode; i++) items.Add(i);
                }

                void AddDefaults()
                {
                    items.Add(10);
                    items.Add(20);
                    items.Add(0);
                }

                public void ExtractedHelper(int mode)
                {
                    AddDefaults();
                }

                public void SetMatch()
                {
                    unique.Add(10);
                    unique.Add(20);
                }

                public void SetMismatch()
                {
                    unique.Add(10);
                    unique.Add(30);
                }

                public void EnumMatch()
                {
                    tags.Add(Tag.Alpha);
                    tags.Add(Tag.Beta);
                }

                public void EnumMismatch()
                {
                    tags.Add(Tag.Alpha);
                }

                public void SystemEnumMatch()
                {
                    days.Add(DayOfWeek.Monday);
                    days.Add(DayOfWeek.Friday);
                }

                public void SystemEnumMismatch()
                {
                    days.Add(DayOfWeek.Monday);
                }

                public void SystemEnumDynamic(DayOfWeek[] input)
                {
                    for (int i = 0; i < input.Length; i++) days.Add(input[i]);
                }

                public void ByteEnumAdd()
                {
                    smallFlags.Add(SmallFlag.One);
                }
            }
            """;
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Example",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
            [
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(HashSet<>).Assembly.Location)
            ],
            new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Release));
        using var peStream = new MemoryStream();
        var emit = compilation.Emit(peStream);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        using var pe = new PEReader(new MemoryStream(peStream.ToArray()));
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // (a) Missing/swapped/dropped/extra literals caught against tail-merged native (through NullCheck block)
        Assert.Equal(code, Assert.Single(CollectionAddParity.Compare(native, ReadCil("SwappedLiteral"), BinarySample.Base)).Code);
        Assert.Equal(code, Assert.Single(CollectionAddParity.Compare(native, ReadCil("MissingLiteral"), BinarySample.Base)).Code);
        Assert.Equal(code, Assert.Single(CollectionAddParity.Compare(native, ReadCil("DroppedAll"), BinarySample.Base)).Code);
        Assert.Equal(code, Assert.Single(CollectionAddParity.Compare(native, ReadCil("ExtraLiteral"), BinarySample.Base)).Code);

        // (b) Matching tail-merge non-FP (separate branches, ternary, unrelated object add, and extracted local helper)
        Assert.Empty(CollectionAddParity.Compare(native, ReadCil("MatchBranches"), BinarySample.Base));
        Assert.Empty(CollectionAddParity.Compare(native, ReadCil("MatchTernary"), BinarySample.Base));
        Assert.Empty(CollectionAddParity.Compare(native, ReadCil("MatchWithUnrelatedObjectAdd"), BinarySample.Base));
        Assert.Empty(CollectionAddParity.Compare(native, ReadCil("ExtractedHelper"), BinarySample.Base));

        // (c) Dynamic loop Add(i) non-FP on candidate side
        var cilLoop = ReadCil("DynamicLoop");
        Assert.Contains("System.Int32", cilLoop.UnresolvedCollectionAddTypes);
        Assert.Empty(CollectionAddParity.Compare(native, cilLoop, BinarySample.Base));

        // (c2) Native dynamic predecessor (`nop; nop` instead of `xor edx, edx`) -> unresolved System.Int32 non-FP
        s.Image[512 + 0x0e] = 0x90;
        s.Image[512 + 0x0f] = 0x90;
        var nativeDynamic = s.Root();
        Assert.Contains("System.Int32", nativeDynamic.UnresolvedCollectionAddTypes);
        Assert.Empty(CollectionAddParity.Compare(nativeDynamic, ReadCil("SwappedLiteral"), BinarySample.Base));
        Assert.Empty(CollectionAddParity.Compare(nativeDynamic, ReadCil("DroppedAll"), BinarySample.Base));

        // (c3) Native 8-bit sub-register `xor dl, dl` (30 d2) does not zero upper bits -> unresolved non-FP
        s.Image[512 + 0x0e] = 0x30;
        s.Image[512 + 0x0f] = 0xd2;
        var nativeSubReg = s.Root();
        Assert.Contains("System.Int32", nativeSubReg.UnresolvedCollectionAddTypes);
        Assert.Empty(CollectionAddParity.Compare(nativeSubReg, ReadCil("SwappedLiteral"), BinarySample.Base));

        // (c4) Unresolved native generic call (`MethodSpec` slot cleared -> call.Result == null) -> partial non-FP
        s.Image[512 + 0x0e] = 0x31;
        s.Image[512 + 0x0f] = 0xd2;
        s.Word(1400, 0);
        var nativeUnresolvedSpec = s.Root();
        Assert.True(nativeUnresolvedSpec.CollectionAddPartial);
        Assert.Empty(CollectionAddParity.Compare(nativeUnresolvedSpec, ReadCil("SwappedLiteral"), BinarySample.Base));

        // HashSet<int>, local 32-bit enum, System.DayOfWeek enum, external dynamic enum, and non-32-bit byte enum
        var setMatch = ReadCil("SetMatch");
        var setMismatch = ReadCil("SetMismatch");
        Assert.Empty(CollectionAddParity.Compare(setMatch, setMatch, 0));
        Assert.Equal(code, Assert.Single(CollectionAddParity.Compare(setMatch, setMismatch, 0)).Code);

        var enumMatch = ReadCil("EnumMatch");
        var enumMismatch = ReadCil("EnumMismatch");
        Assert.Empty(CollectionAddParity.Compare(enumMatch, enumMatch, 0));
        Assert.Equal(code, Assert.Single(CollectionAddParity.Compare(enumMatch, enumMismatch, 0)).Code);

        var sysEnumMatch = ReadCil("SystemEnumMatch");
        var sysEnumMismatch = ReadCil("SystemEnumMismatch");
        var sysEnumDynamic = ReadCil("SystemEnumDynamic");
        Assert.Equal([1, 5], sysEnumMatch.CollectionAddLiterals.Select(a => a.Value).Order().ToArray());
        Assert.Empty(CollectionAddParity.Compare(sysEnumMatch, sysEnumMatch, 0));
        Assert.Equal(code, Assert.Single(CollectionAddParity.Compare(sysEnumMatch, sysEnumMismatch, 0)).Code);
        Assert.Contains("System.DayOfWeek", sysEnumDynamic.UnresolvedCollectionAddTypes);
        Assert.Empty(CollectionAddParity.Compare(sysEnumMatch, sysEnumDynamic, 0));

        var byteEnum = ReadCil("ByteEnumAdd");
        Assert.Contains("SmallFlag", byteEnum.UnresolvedCollectionAddTypes);
        Assert.Empty(byteEnum.CollectionAddLiterals);
    }

    [CatalogTheory]
    [InlineData("TAIL_MERGE_CALL_ARG_MISMATCH")]
    public void DetectTailMergeCallArgMismatch(string code)
    {
        // Build a synthetic x86-64 native binary with:
        //   Type 0: Dispatcher (field worker: Worker at 0x10; method 0: void Dispatch(int mode) at 0x1000; method 2: void DispatchStatic(int mode) at 0x1100)
        //   Type 1: Worker (method 1: void Apply(int code) at 0x1080; method 3: static void Emit(int channel, int value) at 0x1180)
        var s = new BinarySample();

        // Type 0: Dispatcher (methods 0, 1; field 0 = worker)
        s.Set(19, 0, s.Name("Dispatcher")); s.Set(19, 28, 0); s.Set(19, 36, 0); s.Tables[19][64] = 2; s.Tables[19][68] = 1;
        // Type 1: Worker (methods 2, 3)
        byte[] workerRow = new byte[88];
        s.Tables[19].AddRange(workerRow);
        s.Set(19, 88, s.Name("Worker"));
        s.Set(19, 88 + 4, s.Name(""));
        s.Set(19, 88 + 8, 5);
        s.Set(19, 88 + 12, -1);
        s.Set(19, 88 + 16, 2);
        s.Set(19, 88 + 20, -1);
        s.Set(19, 88 + 24, -1);
        s.Set(19, 88 + 28, 1);
        s.Set(19, 88 + 36, 2);
        s.Tables[19][88 + 64] = 2;
        s.Set(19, 88 + 84, 0x02000002);
        s.Set(20, 12, 2);

        // Field 0 on Dispatcher: worker (type index 5 = Worker)
        s.Tables[11].AddRange(BinarySample.Words(s.Name("worker"), 5, 0x04000001));
        // Parameters:
        //   0 = mode (int, type 3)
        //   1 = mode (int, type 3)
        //   2 = value (int, type 3)
        //   3 = channel (int, type 3)
        //   4 = amount (int, type 3)
        s.Tables[10].AddRange(BinarySample.Words(
            s.Name("mode"), 0x08000001, 3,
            s.Name("mode"), 0x08000002, 3,
            s.Name("value"), 0x08000003, 3,
            s.Name("channel"), 0x08000004, 3,
            s.Name("amount"), 0x08000005, 3));

        // Methods on Type 0 (indices 0, 1):
        //   Method 0: instance void Dispatch(int mode) -> 0x1000
        s.Set(5, 0, s.Name("Dispatch")); s.Set(5, 8, 4); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 1;
        //   Method 1: instance void DispatchStatic(int mode) -> 0x1100
        s.Tables[5].AddRange(BinarySample.Words(s.Name("DispatchStatic"), 0, 4, 1, -1, 0x06000002, 0x86, 65535 | (1 << 16)));
        // Methods on Type 1 (indices 2, 3):
        //   Method 2: instance void Apply(int value) -> 0x1080
        s.Tables[5].AddRange(BinarySample.Words(s.Name("Apply"), 1, 4, 2, -1, 0x06000003, 0x86, 65535 | (1 << 16)));
        //   Method 3: static void Emit(int channel, int amount) -> 0x1180 (flags 0x96 = public static)
        s.Tables[5].AddRange(BinarySample.Words(s.Name("Emit"), 1, 4, 3, -1, 0x06000004, 0x96, 65535 | (2 << 16)));

        // Types table: 0=264, 1=368, 2=384(object), 3=1904(int32), 4=1952(void), 5=1984(Worker)
        s.Word(176, 6); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1952, 1984 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 8 << 16);        // System.Int32
        s.Data(1952, 0, 0, 1 << 16);        // System.Void
        s.Data(1984, 1, 0, 0x12 << 16);     // CLASS type index 1 (Worker)

        // Field offsets for Type 0 (Dispatcher): worker at 0x10
        s.Word(208, 2); s.Pointer(216, 2000);
        s.Pointer(2000, 2016); s.Data(2016, 0x10);
        s.Word(224, 2); s.Pointer(232, 2032);
        s.Pointer(2032, 2048); s.Pointer(2040, 2064);

        // Method entries: 0->0x1000, 1->0x1100, 2->0x1080, 3->0x1180
        s.Word(48, 4); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1100);
        s.Word(2116, BinarySample.Base + 0x1080);
        s.Word(2124, BinarySample.Base + 0x1180);

        // Method 0 (0x1000): 3-branch tail-merged `mov edx, imm; jmp shared_nullcheck` -> Worker::Apply(int)
        //   00: sub rsp, 28h           ; 48 83 ec 28
        //   04: cmp edx, 1             ; 83 fa 01
        //   07: je  0x1012             ; 74 09
        //   09: cmp edx, 2             ; 83 fa 02
        //   0c: je  0x1019             ; 74 0b
        //   0e: xor edx, edx           ; 31 d2           (pred 1: 0)
        //   10: jmp 0x101e             ; eb 0c
        //   12: mov edx, 10            ; ba 0a 00 00 00  (pred 2: 10)
        //   17: jmp 0x101e             ; eb 05
        //   19: mov edx, 20            ; ba 14 00 00 00  (pred 3: 20)
        //   1e: mov rcx, [rcx+10h]     ; 48 8b 49 10     (shared NullCheck block: 3 preds)
        //   22: test rcx, rcx          ; 48 85 c9
        //   25: je  0x1031             ; 74 0a           (cold trap at 0x1031)
        //   27: call 0x1080            ; e8 ...          (Worker::Apply)
        //   2c: add rsp, 28h           ; 48 83 c4 28
        //   30: ret                    ; c3
        //   31: add rsp, 28h; ret      ; 48 83 c4 28 c3  (cold null-check branch)
        List<byte> m0 =
        [
            0x48, 0x83, 0xec, 0x28,
            0x83, 0xfa, 0x01,
            0x74, 0x09,
            0x83, 0xfa, 0x02,
            0x74, 0x0b,
            0x31, 0xd2,
            0xeb, 0x0c,
            0xba, 0x0a, 0x00, 0x00, 0x00,
            0xeb, 0x05,
            0xba, 0x14, 0x00, 0x00, 0x00,
            0x48, 0x8b, 0x49, 0x10,
            0x48, 0x85, 0xc9,
            0x74, 0x0a,
            0xe8
        ];
        m0.AddRange(BinarySample.Words(0x1080 - (0x1000 + m0.Count + 4)));
        m0.AddRange([0x48, 0x83, 0xc4, 0x28, 0xc3, 0x48, 0x83, 0xc4, 0x28, 0xc3]);
        m0.ToArray().CopyTo(s.Image, 512);
        s.Image[512 + 0x80] = 0xc3;

        // Method 1 (0x1100): 2-branch tail-merged static call Worker::Emit(int channel, int amount)
        //   00: sub rsp, 28h           ; 48 83 ec 28
        //   04: test edx, edx          ; 85 d2
        //   06: je  0x1114             ; 74 0c
        //   08: mov ecx, 1             ; b9 01 00 00 00  (channel = 1)
        //   0d: mov edx, 100           ; ba 64 00 00 00  (amount = 100)
        //   12: jmp 0x111e             ; eb 0a
        //   14: mov ecx, 2             ; b9 02 00 00 00  (channel = 2)
        //   19: mov edx, 200           ; ba c8 00 00 00  (amount = 200)
        //   1e: call 0x1180            ; e8 ...          (Worker::Emit)
        //   23: add rsp, 28h           ; 48 83 c4 28
        //   27: ret                    ; c3
        List<byte> m1 =
        [
            0x48, 0x83, 0xec, 0x28,
            0x85, 0xd2,
            0x74, 0x0c,
            0xb9, 0x01, 0x00, 0x00, 0x00,
            0xba, 0x64, 0x00, 0x00, 0x00,
            0xeb, 0x0a,
            0xb9, 0x02, 0x00, 0x00, 0x00,
            0xba, 0xc8, 0x00, 0x00, 0x00,
            0xe8
        ];
        m1.AddRange(BinarySample.Words(0x1180 - (0x1100 + m1.Count + 4)));
        m1.AddRange([0x48, 0x83, 0xc4, 0x28, 0xc3]);
        m1.ToArray().CopyTo(s.Image, 512 + 0x100);
        s.Image[512 + 0x180] = 0xc3;

        MethodContract SliceKey(string key) => s.Read((pe, metadata) =>
        {
            var registration = Registrations.Find(pe, metadata);
            return Slice.Extract(pe, metadata, registration, new(pe, metadata, registration), key)[0];
        });

        var nativeInstance = SliceKey("Sample.dll!0x06000001");
        var instanceTail = Assert.Single(nativeInstance.TailMergeCallArgs);
        Assert.Equal("Sample.dll!Worker::Apply(System.Int32)->System.Void", instanceTail.Callee);
        Assert.Equal(0, instanceTail.ArgSlot);
        Assert.Equal([0, 10, 20], instanceTail.DistinctNativeImmediates);

        var nativeStatic = SliceKey("Sample.dll!0x06000002");
        Assert.Equal(2, nativeStatic.TailMergeCallArgs.Length);
        Assert.Equal([1, 2], nativeStatic.TailMergeCallArgs[0].DistinctNativeImmediates);
        Assert.Equal(0, nativeStatic.TailMergeCallArgs[0].ArgSlot);
        Assert.Equal([100, 200], nativeStatic.TailMergeCallArgs[1].DistinctNativeImmediates);
        Assert.Equal(1, nativeStatic.TailMergeCallArgs[1].ArgSlot);

        const string source = """
            class Worker
            {
                public void Apply(int value) { }
                public static void Emit(int channel, int amount) { }
                public void Complete(int result, int code) { }
            }

            class BaseWorker
            {
                public virtual void Apply(int value) { }
            }

            class DerivedWorker : BaseWorker
            {
                public override void Apply(int value) { }
            }

            class SubDerivedWorker : DerivedWorker
            {
                DerivedWorker other;

                public void VirtualMatch(int mode)
                {
                    if (mode != 0) other.Apply(10);
                    else other.Apply(20);
                }

                public void VirtualWithBaseCall(int mode)
                {
                    base.Apply(99);
                    if (mode != 0) other.Apply(10);
                    else other.Apply(20);
                }

                public void VirtualCollapsed(int mode)
                {
                    other.Apply(10);
                }
            }

            class Dispatcher
            {
                Worker worker;

                public void MatchNamedResult(int mode)
                {
                    if (mode != 0) worker.Complete(100, 10);
                    else worker.Complete(100, 20);
                }

                public void CollapsedNamedResult(int mode)
                {
                    worker.Complete(100, 10);
                }

                public void MatchBranches(int mode)
                {
                    if (mode == 1) worker.Apply(10);
                    else if (mode == 2) worker.Apply(20);
                    else worker.Apply(0);
                }

                public void MatchTernary(int mode)
                {
                    worker.Apply(mode == 1 ? 10 : mode == 2 ? 20 : 0);
                }

                public void MatchWithExtraCall(int mode)
                {
                    worker.Apply(99);
                    if (mode == 1) worker.Apply(10);
                    else if (mode == 2) worker.Apply(20);
                    else worker.Apply(0);
                }

                public void CollapsedSingle(int mode)
                {
                    worker.Apply(10);
                }

                public void MissingBranch(int mode)
                {
                    if (mode == 1) worker.Apply(10);
                    else worker.Apply(20);
                }

                public void SwappedBranch(int mode)
                {
                    if (mode == 1) worker.Apply(10);
                    else if (mode == 2) worker.Apply(99);
                    else worker.Apply(0);
                }

                public void DroppedAll(int mode) { }

                public void DynamicLoop(int mode)
                {
                    for (int i = 0; i < mode; i++) worker.Apply(i);
                }

                public void DynamicParam(int mode)
                {
                    worker.Apply(mode);
                }

                void ApplyAll()
                {
                    worker.Apply(0);
                    worker.Apply(10);
                    worker.Apply(20);
                }

                public void ExtractedHelper(int mode)
                {
                    worker.Apply(10);
                    ApplyAll();
                }

                public void StaticMatch(int mode)
                {
                    if (mode != 0) Worker.Emit(1, 100);
                    else Worker.Emit(2, 200);
                }

                public void StaticCollapsedChannel(int mode)
                {
                    if (mode != 0) Worker.Emit(1, 100);
                    else Worker.Emit(1, 200);
                }

                public void StaticCollapsedBoth(int mode)
                {
                    Worker.Emit(1, 100);
                }
            }
            """;

        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Sample",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Release));
        using var peStream = new MemoryStream();
        var emit = compilation.Emit(peStream);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        using var pe = new PEReader(new MemoryStream(peStream.ToArray()));
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // (a) Positive catches: collapsed single, missing branch, swapped constant, and 2-branch static slots
        Assert.Equal(code, Assert.Single(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("CollapsedSingle"), BinarySample.Base)).Code);
        Assert.Equal(code, Assert.Single(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("MissingBranch"), BinarySample.Base)).Code);
        Assert.Equal(code, Assert.Single(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("SwappedBranch"), BinarySample.Base)).Code);
        Assert.Equal(code, Assert.Single(TailMergeCallArgParity.Compare(nativeStatic, ReadCil("StaticCollapsedChannel"), BinarySample.Base)).Code);
        Assert.Equal(2, TailMergeCallArgParity.Compare(nativeStatic, ReadCil("StaticCollapsedBoth"), BinarySample.Base).Length);

        // (b) Matching branches (if/else, ternary, superset with extra call, static match) non-FP
        Assert.Empty(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("MatchBranches"), BinarySample.Base));
        Assert.Empty(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("MatchTernary"), BinarySample.Base));
        Assert.Empty(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("MatchWithExtraCall"), BinarySample.Base));
        Assert.Empty(TailMergeCallArgParity.Compare(nativeStatic, ReadCil("StaticMatch"), BinarySample.Base));

        // (c) Dynamic args, extracted local helper, dropped-all (covered by CALLEE_MISSING), and native dynamic predecessor non-FP
        Assert.Empty(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("DynamicLoop"), BinarySample.Base));
        Assert.Empty(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("DynamicParam"), BinarySample.Base));
        Assert.Empty(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("ExtractedHelper"), BinarySample.Base));
        Assert.Empty(TailMergeCallArgParity.Compare(nativeInstance, ReadCil("DroppedAll"), BinarySample.Base));

        s.Image[512 + 0x0e] = 0x90;
        s.Image[512 + 0x0f] = 0x90;
        var nativeDynamic = SliceKey("Sample.dll!0x06000001");
        Assert.Empty(nativeDynamic.TailMergeCallArgs);
        Assert.Empty(TailMergeCallArgParity.Compare(nativeDynamic, ReadCil("CollapsedSingle"), BinarySample.Base));

        // (d) Excluded callees
        Assert.True(TailMergeCallArgParity.IsExcludedCallee("mscorlib.dll!System.Collections.Generic.List`1<System.Int32>::Add(System.Int32)->System.Void"));
        Assert.True(TailMergeCallArgParity.IsExcludedCallee("Sample.dll!Worker::.ctor(System.Int32)->System.Void"));
        Assert.True(TailMergeCallArgParity.IsExcludedCallee("Sample.dll!Worker::op_Equality(System.Int32,System.Int32)->System.Boolean"));
        Assert.True(TailMergeCallArgParity.IsExcludedCallee("mscorlib.dll!System.Runtime.CompilerServices.RuntimeHelpers::InitializeArray(System.Array,System.RuntimeFieldHandle)->System.Void"));
        Assert.False(TailMergeCallArgParity.IsExcludedCallee("Sample.dll!Worker::Apply(System.Int32)->System.Void"));

        // (e) Formal parameter named "result" must not shift native ArgSlot (IsImplicit distinguishes synthetic slots)
        var s2 = new BinarySample();
        s2.Set(19, 0, s2.Name("Dispatcher")); s2.Set(19, 28, 0); s2.Set(19, 36, 0); s2.Tables[19][64] = 1; s2.Tables[19][68] = 1;
        byte[] w2 = new byte[88];
        s2.Tables[19].AddRange(w2);
        s2.Set(19, 88, s2.Name("Worker"));
        s2.Set(19, 88 + 4, s2.Name(""));
        s2.Set(19, 88 + 8, 5);
        s2.Set(19, 88 + 12, -1);
        s2.Set(19, 88 + 16, 2);
        s2.Set(19, 88 + 20, -1);
        s2.Set(19, 88 + 24, -1);
        s2.Set(19, 88 + 28, 1);
        s2.Set(19, 88 + 36, 1);
        s2.Tables[19][88 + 64] = 1;
        s2.Set(19, 88 + 84, 0x02000002);
        s2.Set(20, 12, 2);
        s2.Tables[11].AddRange(BinarySample.Words(s2.Name("worker"), 5, 0x04000001));
        s2.Tables[10].AddRange(BinarySample.Words(
            s2.Name("mode"), 0x08000001, 3,
            s2.Name("result"), 0x08000002, 3,
            s2.Name("code"), 0x08000003, 3));
        s2.Set(5, 0, s2.Name("DispatchNamedResult")); s2.Set(5, 8, 4); s2.Set(5, 12, 0); s2.Set(5, 24, 0x86); s2.Tables[5][30] = 1;
        s2.Tables[5].AddRange(BinarySample.Words(s2.Name("Complete"), 1, 4, 1, -1, 0x06000002, 0x86, 65535 | (2 << 16)));
        s2.Word(176, 6); s2.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1952, 1984 }.Index()) s2.Pointer(1840 + 8 * n, off);
        s2.Data(1904, 0, 0, 8 << 16);
        s2.Data(1952, 0, 0, 1 << 16);
        s2.Data(1984, 1, 0, 0x12 << 16);
        s2.Word(208, 2); s2.Pointer(216, 2000);
        s2.Pointer(2000, 2016); s2.Data(2016, 0x10);
        s2.Word(224, 2); s2.Pointer(232, 2032);
        s2.Pointer(2032, 2048); s2.Pointer(2040, 2064);
        s2.Word(48, 2); s2.Pointer(56, 2100);
        s2.Word(2100, BinarySample.Base + 0x1000);
        s2.Word(2108, BinarySample.Base + 0x1080);

        // 00: sub rsp, 28h; 04: test edx, edx; 06: je 0x1010
        // 08: mov r8d, 10; 0e: jmp 0x1016
        // 10: mov r8d, 20
        // 16: mov rcx, [rcx+10h]; 1a: mov edx, 100; 1f: call 0x1080; 24: add rsp, 28h; 28: ret
        List<byte> mNamed =
        [
            0x48, 0x83, 0xec, 0x28,
            0x85, 0xd2,
            0x74, 0x08,
            0x41, 0xb8, 0x0a, 0x00, 0x00, 0x00,
            0xeb, 0x06,
            0x41, 0xb8, 0x14, 0x00, 0x00, 0x00,
            0x48, 0x8b, 0x49, 0x10,
            0xba, 0x64, 0x00, 0x00, 0x00,
            0xe8
        ];
        mNamed.AddRange(BinarySample.Words(0x1080 - (0x1000 + mNamed.Count + 4)));
        mNamed.AddRange([0x48, 0x83, 0xc4, 0x28, 0xc3]);
        mNamed.ToArray().CopyTo(s2.Image, 512);
        s2.Image[512 + 0x80] = 0xc3;

        var nativeNamed = s2.Root();
        var namedTail = Assert.Single(nativeNamed.TailMergeCallArgs);
        Assert.Equal("Sample.dll!Worker::Complete(System.Int32,System.Int32)->System.Void", namedTail.Callee);
        Assert.Equal(1, namedTail.ArgSlot);
        Assert.Equal([10, 20], namedTail.DistinctNativeImmediates);
        Assert.Empty(TailMergeCallArgParity.Compare(nativeNamed, ReadCil("MatchNamedResult"), BinarySample.Base));
        Assert.Equal(code, Assert.Single(TailMergeCallArgParity.Compare(nativeNamed, ReadCil("CollapsedNamedResult"), BinarySample.Base)).Code);

        // (f) Overridden virtual call matching via sameVirtualSlot (DerivedWorker::Apply <-> BaseWorker::Apply)
        const string derivedApply = "Sample.dll!DerivedWorker::Apply(System.Int32)->System.Void";
        const string baseApply = "Sample.dll!BaseWorker::Apply(System.Int32)->System.Void";
        bool SameSlot(string left, string right) =>
            (left == derivedApply && right == baseApply) || (left == baseApply && right == derivedApply);
        var nativeVirtual = new MethodContract("Sample.dll!0x06000010", "Sample.dll!SubDerivedWorker::VirtualMatch(System.Int32)->System.Void", BinarySample.Base + 0x1000, new("Sample.dll", "SubDerivedWorker", 0x06000010, 0, null))
        {
            CompleteExtent = true,
            Calls = [new(BinarySample.Base + 0x1020, [derivedApply + " slot 4"])],
            TailMergeCallArgs = [new(BinarySample.Base + 0x1020, derivedApply, 0, [10, 20])]
        };
        Assert.Empty(TailMergeCallArgParity.Compare(nativeVirtual, ReadCil("VirtualMatch"), BinarySample.Base, SameSlot));
        Assert.Empty(TailMergeCallArgParity.Compare(nativeVirtual, ReadCil("VirtualWithBaseCall"), BinarySample.Base, SameSlot));
        Assert.Equal(code, Assert.Single(TailMergeCallArgParity.Compare(nativeVirtual, ReadCil("VirtualCollapsed"), BinarySample.Base, SameSlot)).Code);

        // (g) FamilyComparison.AlignCalls rewrites local-function names in TailMergeCallArgs
        const string nativeLocal = "Sample.dll!Dispatcher::<Run>g__Step|0_0(System.Int32)->System.Void";
        const string candidateLocal = "Sample.dll!Dispatcher::<Run>g__Step|1_0(System.Int32)->System.Void";
        var familyComp = new FamilyComparison(
            [],
            Array.Empty<(string, Finding)>().ToLookup(p => p.Item1, p => p.Item2),
            Array.Empty<(string, string)>().ToLookup(p => p.Item1, p => p.Item2),
            new Dictionary<(string, string), string>(),
            new Dictionary<string, string>(StringComparer.Ordinal) { [nativeLocal] = candidateLocal },
            new Dictionary<string, string>(StringComparer.Ordinal));
        var unaligned = nativeVirtual with
        {
            Calls = [new(BinarySample.Base + 0x1020, [nativeLocal])],
            TailMergeCallArgs = [new(BinarySample.Base + 0x1020, nativeLocal, 0, [10, 20])]
        };
        var aligned = familyComp.AlignCalls(unaligned);
        Assert.Equal(candidateLocal, Assert.Single(aligned.TailMergeCallArgs).Callee);
    }

    [CatalogTheory]
    [InlineData("TAIL_MERGE_RETURN_MISMATCH")]
    public void DetectTailMergeReturnMismatch(string code)
    {
        // Native x86-64 binary with:
        //   Type 0: Classifier (method 0: int Classify(int mode) at 0x1000; method 1: FlowAction Decide(int mode) at 0x1080; method 2: int ThrowExit(int mode) at 0x1100)
        //   Type 1: FlowAction (32-bit enum: Continue=0, Pause=1, Stop=2)
        var s = new BinarySample();
        s.Set(19, 0, s.Name("Classifier")); s.Set(19, 28, 0); s.Set(19, 36, 0); s.Tables[19][64] = 3;

        // Type 1: FlowAction enum (Bits & 2 != 0, Element = type 3 = System.Int32)
        byte[] enumRow = new byte[88];
        s.Tables[19].AddRange(enumRow);
        s.Set(19, 88, s.Name("FlowAction"));
        s.Set(19, 88 + 4, s.Name(""));
        s.Set(19, 88 + 8, 5);
        s.Set(19, 88 + 12, -1);
        s.Set(19, 88 + 16, 2);
        s.Set(19, 88 + 20, 3);
        s.Set(19, 88 + 24, -1);
        s.Set(19, 88 + 28, 2);
        s.Set(19, 88 + 36, 2);
        s.Set(19, 88 + 80, 2); // Bits = 2 (enum)
        s.Set(19, 88 + 84, 0x02000002);
        s.Set(20, 12, 2);

        // Parameters: 0 = mode (int), 1 = mode (int), 2 = mode (int)
        s.Tables[10].AddRange(BinarySample.Words(
            s.Name("mode"), 0x08000001, 3,
            s.Name("mode"), 0x08000002, 3,
            s.Name("mode"), 0x08000003, 3));

        // Method 0: int Classify(int mode) -> 0x1000
        s.Set(5, 0, s.Name("Classify")); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 1;
        // Method 1: FlowAction Decide(int mode) -> 0x1080
        s.Tables[5].AddRange(BinarySample.Words(s.Name("Decide"), 0, 5, 1, -1, 0x06000002, 0x86, 65535 | (1 << 16)));
        // Method 2: int ThrowExit(int mode) -> 0x1100
        s.Tables[5].AddRange(BinarySample.Words(s.Name("ThrowExit"), 0, 3, 2, -1, 0x06000003, 0x86, 65535 | (1 << 16)));

        // Types table: 0=264, 1=368, 2=384(object), 3=1904(int32), 4=1952(void), 5=1984(FlowAction)
        s.Word(176, 6); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1952, 1984 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 8 << 16);        // System.Int32
        s.Data(1952, 0, 0, 1 << 16);        // System.Void
        s.Data(1984, 1, 0, 0x11 << 16);     // VALUETYPE type index 1 (FlowAction)

        s.Word(208, 2); s.Pointer(216, 2000);
        s.Pointer(2000, 2016);
        s.Word(224, 2); s.Pointer(232, 2032);
        s.Pointer(2032, 2048); s.Pointer(2040, 2064);

        s.Word(48, 3); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1080);
        s.Word(2116, BinarySample.Base + 0x1100);

        // Method 0 (0x1000): 3-branch shared ret epilogue returning -1, 0, 1
        //   00: sub rsp, 28h        ; 48 83 ec 28
        //   04: cmp edx, 1          ; 83 fa 01
        //   07: je  0x1013          ; 74 0a
        //   09: cmp edx, 2          ; 83 fa 02
        //   0c: je  0x101a          ; 74 0c
        //   0e: or  eax, -1         ; 83 c8 ff        (pred 1: -1)
        //   11: jmp 0x101c          ; eb 09
        //   13: mov eax, 1          ; b8 01 00 00 00  (pred 2: 1)
        //   18: jmp 0x101c          ; eb 02
        //   1a: xor eax, eax        ; 31 c0           (pred 3: 0)
        //   1c: add rsp, 28h        ; 48 83 c4 28     (shared epilogue)
        //   20: ret                 ; c3
        byte[] m0 =
        [
            0x48, 0x83, 0xec, 0x28,
            0x83, 0xfa, 0x01,
            0x74, 0x0a,
            0x83, 0xfa, 0x02,
            0x74, 0x0c,
            0x83, 0xc8, 0xff,
            0xeb, 0x09,
            0xb8, 0x01, 0x00, 0x00, 0x00,
            0xeb, 0x02,
            0x31, 0xc0,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m0.CopyTo(s.Image, 512);

        // Method 1 (0x1080): 3-branch shared ret epilogue returning FlowAction { Continue=0, Pause=1, Stop=2 }
        //   00: sub rsp, 28h        ; 48 83 ec 28
        //   04: cmp edx, 1          ; 83 fa 01
        //   07: je  0x1095          ; 74 0c
        //   09: cmp edx, 2          ; 83 fa 02
        //   0c: je  0x109c          ; 74 0e
        //   0e: xor eax, eax        ; 31 c0           (Continue = 0)
        //   10: jmp 0x10a1          ; eb 0f
        //   12: nop; nop; nop       ; 90 90 90
        //   15: mov eax, 1          ; b8 01 00 00 00  (Pause = 1)
        //   1a: jmp 0x10a1          ; eb 05
        //   1c: mov eax, 2          ; b8 02 00 00 00  (Stop = 2)
        //   21: add rsp, 28h        ; 48 83 c4 28     (shared epilogue)
        //   25: ret                 ; c3
        byte[] m1 =
        [
            0x48, 0x83, 0xec, 0x28,
            0x83, 0xfa, 0x01,
            0x74, 0x0c,
            0x83, 0xfa, 0x02,
            0x74, 0x0e,
            0x31, 0xc0,
            0xeb, 0x0f,
            0x90, 0x90, 0x90,
            0xb8, 0x01, 0x00, 0x00, 0x00,
            0xeb, 0x05,
            0xb8, 0x02, 0x00, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m1.CopyTo(s.Image, 512 + 0x80);

        // Method 2 (0x1100): 2-branch return (10, 20) + noreturn int3 terminal block
        //   00: cmp edx, 1          ; 83 fa 01
        //   03: je  0x110b          ; 74 06
        //   05: cmp edx, 2          ; 83 fa 02
        //   08: je  0x1111          ; 74 07
        //   0a: int3                ; cc              (non-return terminal exit)
        //   0b: mov eax, 10         ; b8 0a 00 00 00
        //   10: ret                 ; c3
        //   11: mov eax, 20         ; b8 14 00 00 00
        //   16: ret                 ; c3
        byte[] m2 =
        [
            0x83, 0xfa, 0x01,
            0x74, 0x06,
            0x83, 0xfa, 0x02,
            0x74, 0x07,
            0xcc,
            0xb8, 0x0a, 0x00, 0x00, 0x00,
            0xc3,
            0xb8, 0x14, 0x00, 0x00, 0x00,
            0xc3
        ];
        m2.CopyTo(s.Image, 512 + 0x100);

        var nativeInt = s.Root();
        Assert.Equal([-1, 0, 1], nativeInt.TailMergeReturnValues);

        var (nativeEnum, nativeThrow) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0]);
        });
        Assert.Equal([0, 1, 2], nativeEnum.TailMergeReturnValues);
        Assert.Empty(nativeThrow.TailMergeReturnValues);

        const string source = """
            public enum FlowAction { Continue = 0, Pause = 1, Stop = 2 }
            public class Classifier
            {
                public int MatchInt(int mode)
                {
                    if (mode == 1) return 1;
                    if (mode == 2) return 0;
                    return -1;
                }
                public int CollapsedInt(int mode)
                {
                    if (mode == 1) return 1;
                    return 0;
                }
                public int WrongConstInt(int mode)
                {
                    if (mode == 1) return 1;
                    if (mode == 2) return 0;
                    return 2;
                }
                public int DynamicReturn(int mode)
                {
                    if (mode == 1) return 1;
                    return mode + 1;
                }
                int Helper(int mode) => mode;
                public int WithHelper(int mode)
                {
                    if (Helper(mode) == 1) return 1;
                    return 0;
                }
                public int WithThrowDefault(int mode)
                {
                    if (mode == 1) return 1;
                    if (mode == 2) return 0;
                    throw new System.ArgumentOutOfRangeException();
                }
                public FlowAction MatchEnum(int mode)
                {
                    if (mode == 1) return FlowAction.Pause;
                    if (mode == 2) return FlowAction.Stop;
                    return FlowAction.Continue;
                }
                public FlowAction CollapsedEnum(int mode)
                {
                    if (mode == 1) return FlowAction.Continue;
                    return FlowAction.Stop;
                }
            }
            """;

        using var pe = Compile(source);
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // (a) 3-branch shared ret epilogue catches collapsed and wrong constant int/enum returns
        var collapsedFinding = Assert.Single(TailMergeReturnParity.Compare(nativeInt, ReadCil("CollapsedInt"), BinarySample.Base));
        Assert.Equal(code, collapsedFinding.Code);
        Assert.Equal("HIGH", collapsedFinding.Severity);
        Assert.Equal("-1, 0, 1", collapsedFinding.Expected);
        Assert.Equal("0, 1", collapsedFinding.Actual);

        var wrongConstFinding = Assert.Single(TailMergeReturnParity.Compare(nativeInt, ReadCil("WrongConstInt"), BinarySample.Base));
        Assert.Equal(code, wrongConstFinding.Code);

        var collapsedEnumFinding = Assert.Single(TailMergeReturnParity.Compare(nativeEnum, ReadCil("CollapsedEnum"), BinarySample.Base));
        Assert.Equal(code, collapsedEnumFinding.Code);
        Assert.Equal("0, 1, 2", collapsedEnumFinding.Expected);
        Assert.Equal("0, 2", collapsedEnumFinding.Actual);

        // (b) Matching branches (Release and Debug local-merged IL) produce no false positives
        Assert.Empty(TailMergeReturnParity.Compare(nativeInt, ReadCil("MatchInt"), BinarySample.Base));
        Assert.Empty(TailMergeReturnParity.Compare(nativeEnum, ReadCil("MatchEnum"), BinarySample.Base));

        var debugCompilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Sample",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Debug));
        using var debugStream = new MemoryStream();
        Assert.True(debugCompilation.Emit(debugStream).Success);
        debugStream.Position = 0;
        using var debugPe = new PEReader(debugStream);
        MethodContract ReadDebugCil(string name) => CilContract.Read(debugPe, MetadataTokens.MethodDefinitionHandle(Token(debugPe, name) & 0xffffff));
        Assert.Empty(TailMergeReturnParity.Compare(nativeInt, ReadDebugCil("MatchInt"), BinarySample.Base));
        Assert.Equal(code, Assert.Single(TailMergeReturnParity.Compare(nativeInt, ReadDebugCil("CollapsedInt"), BinarySample.Base)).Code);

        // (c) Dynamic return expression, asymmetric local helper, and throw exits abstain without false positives
        Assert.True(ReadCil("DynamicReturn").ReturnConstantsPartial);
        Assert.Empty(TailMergeReturnParity.Compare(nativeInt, ReadCil("DynamicReturn"), BinarySample.Base));
        Assert.Empty(TailMergeReturnParity.Compare(nativeInt, ReadCil("WithHelper"), BinarySample.Base));
        Assert.True(ReadCil("WithThrowDefault").ReturnConstantsPartial);
        Assert.Empty(TailMergeReturnParity.Compare(nativeInt, ReadCil("WithThrowDefault"), BinarySample.Base));
        Assert.Empty(TailMergeReturnParity.Compare(nativeThrow, ReadCil("MatchInt"), BinarySample.Base));
    }

    [CatalogTheory]
    [InlineData("GUARD_RETURN_CONSTANT_SWAP")]
    public void DetectGuardReturnConstantSwap(string code)
    {
        // Build a synthetic x86-64 native binary with Type 0 (Evaluator):
        //   Method 0: int EvalSetneLea() at 0x1000  — IsReady() ? 3 : 2 via xor ecx,ecx; test al,al; setne cl; lea eax,[rcx+2]
        //   Method 1: int EvalNegSbbAdd() at 0x1040 — IsReady() ? 1 : 2 via neg al; sbb eax,eax; add eax,2
        //   Method 2: int EvalDynamic(int x) at 0x1080 — returns x + (IsReady() ? 1 : 0) (non-constant)
        //   Method 3: bool IsReady() at 0x1100
        var s = new BinarySample();
        s.Set(19, 0, s.Name("Evaluator")); s.Set(19, 28, 0); s.Set(19, 36, 0); s.Tables[19][64] = 4;

        // Parameter 0: x (int32, type 3) for Method 2
        s.Tables[10].AddRange(BinarySample.Words(s.Name("x"), 0x08000001, 3));

        // Methods on Type 0:
        //   Method 0: int EvalSetneLea() -> 0x1000
        s.Set(5, 0, s.Name("EvalSetneLea")); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 0;
        //   Method 1: int EvalNegSbbAdd() -> 0x1040
        s.Tables[5].AddRange(BinarySample.Words(s.Name("EvalNegSbbAdd"), 0, 3, 0, -1, 0x06000002, 0x86, 65535));
        //   Method 2: int EvalDynamic(int x) -> 0x1080
        s.Tables[5].AddRange(BinarySample.Words(s.Name("EvalDynamic"), 0, 3, 0, -1, 0x06000003, 0x86, 65535 | (1 << 16)));
        //   Method 3: bool IsReady() -> 0x1100
        s.Tables[5].AddRange(BinarySample.Words(s.Name("IsReady"), 0, 4, 0, -1, 0x06000004, 0x86, 65535));

        // Types table: 0=264, 1=368, 2=384(object), 3=1904(int32), 4=1952(bool)
        s.Word(176, 5); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1952 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 8 << 16);        // System.Int32
        s.Data(1952, 0, 0, 2 << 16);        // System.Boolean

        // Method entries: 0->0x1000, 1->0x1040, 2->0x1080, 3->0x1100
        s.Word(48, 4); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1040);
        s.Word(2116, BinarySample.Base + 0x1080);
        s.Word(2124, BinarySample.Base + 0x1100);

        // Method 0 (0x1000): sub rsp,28h; call 0x1100; xor ecx,ecx; test al,al; setne cl; lea eax,[rcx+2]; add rsp,28h; ret
        byte[] m0 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0xf7, 0x00, 0x00, 0x00,
            0x31, 0xc9,
            0x84, 0xc0,
            0x0f, 0x95, 0xc1,
            0x8d, 0x41, 0x02,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m0.CopyTo(s.Image, 512);

        // Method 1 (0x1040): sub rsp,28h; call 0x1100; neg al; sbb eax,eax; add eax,2; add rsp,28h; ret
        byte[] m1 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0xb7, 0x00, 0x00, 0x00,
            0xf6, 0xd8,
            0x19, 0xc0,
            0x83, 0xc0, 0x02,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m1.CopyTo(s.Image, 512 + 0x40);

        // Method 2 (0x1080): push rbx; sub rsp,20h; mov ebx,edx; call 0x1100; movzx eax,al; add eax,ebx; add rsp,20h; pop rbx; ret
        byte[] m2 =
        [
            0x53,
            0x48, 0x83, 0xec, 0x20,
            0x89, 0xd3,
            0xe8, 0x74, 0x00, 0x00, 0x00,
            0x0f, 0xb6, 0xc0,
            0x01, 0xd8,
            0x48, 0x83, 0xc4, 0x20,
            0x5b,
            0xc3
        ];
        m2.CopyTo(s.Image, 512 + 0x80);

        // Method 3 (0x1100): mov eax, 1; ret
        byte[] m3 = [0xb8, 0x01, 0x00, 0x00, 0x00, 0xc3];
        m3.CopyTo(s.Image, 512 + 0x100);

        var (nativeSetne, nativeNegSbb, nativeDynamic) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000001")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0]);
        });

        var setneChoice = Assert.Single(nativeSetne.GuardReturnChoices);
        Assert.Equal(3, setneChoice.TrueValue);
        Assert.Equal(2, setneChoice.FalseValue);

        var negSbbChoice = Assert.Single(nativeNegSbb.GuardReturnChoices);
        Assert.Equal(1, negSbbChoice.TrueValue);
        Assert.Equal(2, negSbbChoice.FalseValue);

        Assert.Empty(nativeDynamic.GuardReturnChoices);

        const string source = """
            public class Evaluator
            {
                public bool IsReady() => true;
                public int MatchSetne() => IsReady() ? 3 : 2;
                public int SwappedSetne() => IsReady() ? 2 : 3;
                public int MatchNegSbb() => IsReady() ? 1 : 2;
                public int SwappedNegSbb() => IsReady() ? 2 : 1;
                public int DynamicCandidate(int x) => IsReady() ? x + 1 : 2;
            }
            """;

        using var pe = Compile(source, "Sample");
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // (a) native setne + lea inversion catch
        var setneFinding = Assert.Single(GuardReturnParity.Compare(nativeSetne, ReadCil("SwappedSetne"), BinarySample.Base));
        Assert.Equal(code, setneFinding.Code);
        Assert.Equal("HIGH", setneFinding.Severity);

        // (b) native neg + sbb + add inversion catch
        var negSbbFinding = Assert.Single(GuardReturnParity.Compare(nativeNegSbb, ReadCil("SwappedNegSbb"), BinarySample.Base));
        Assert.Equal(code, negSbbFinding.Code);
        Assert.Equal("HIGH", negSbbFinding.Severity);

        // (c) matching branches produce no false positives (Release and Debug)
        Assert.Empty(GuardReturnParity.Compare(nativeSetne, ReadCil("MatchSetne"), BinarySample.Base));
        Assert.Empty(GuardReturnParity.Compare(nativeNegSbb, ReadCil("MatchNegSbb"), BinarySample.Base));

        var debugCompilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Sample",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
            [Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary, optimizationLevel: Microsoft.CodeAnalysis.OptimizationLevel.Debug));
        using var debugStream = new MemoryStream();
        Assert.True(debugCompilation.Emit(debugStream).Success);
        debugStream.Position = 0;
        using var debugPe = new PEReader(debugStream);
        MethodContract ReadDebugCil(string name) => CilContract.Read(debugPe, MetadataTokens.MethodDefinitionHandle(Token(debugPe, name) & 0xffffff));
        Assert.Empty(GuardReturnParity.Compare(nativeSetne, ReadDebugCil("MatchSetne"), BinarySample.Base));
        Assert.Equal(code, Assert.Single(GuardReturnParity.Compare(nativeSetne, ReadDebugCil("SwappedSetne"), BinarySample.Base)).Code);

        // (d) non-constant return abstention
        Assert.Empty(GuardReturnParity.Compare(nativeDynamic, ReadCil("SwappedSetne"), BinarySample.Base));
        Assert.Empty(GuardReturnParity.Compare(nativeSetne, ReadCil("DynamicCandidate"), BinarySample.Base));
    }

    [CatalogTheory]
    [InlineData("DISCARDED_QUERY_RETURN")]
    public void DetectDiscardedQueryReturn(string code)
    {
        // Build a synthetic x86-64 native binary with Type 0 (Runner):
        //   Method 0: void RunBoolConsumed() at 0x1000 — calls IsReady(); test al,al; je; call SideEffect
        //   Method 1: void RunGetConsumed() at 0x1040  — calls GetItems(); cmp dword ptr [rax+18h], 0; jle; call SideEffect
        //   Method 2: void RunBoolDiscarded() at 0x1080 — calls IsReady(); ret (discards return value)
        //   Method 3: void RunOutParam() at 0x10C0      — calls GetValue(out int); test al,al; je; call SideEffect
        //   Method 4: bool IsReady() at 0x1100
        //   Method 5: object GetItems() at 0x1120
        //   Method 6: bool GetValue(out int value) at 0x1140
        //   Method 7: void SideEffect() at 0x1180
        //   Method 8: void RunGetSetgClobber() at 0x1190 — calls GetItems(); cmp ecx,edx; setg al; mov [rcx+14h],al; ret
        //   Method 9: void RunGetSbbClobber() at 0x11B0  — calls GetItems(); sbb eax,eax; mov [rcx+14h],eax; ret
        //   Method 10: void RunGetOrMinusOneClobber() at 0x11D0 — calls GetItems(); or eax,-1; mov [rcx+14h],eax; ret
        var s = new BinarySample();
        s.Set(19, 0, s.Name("Runner")); s.Set(19, 28, 0); s.Set(19, 36, 0); s.Tables[19][64] = 11;

        // Parameter 0: value (System.Int32&, type 5) for Method 6
        s.Tables[10].AddRange(BinarySample.Words(s.Name("value"), 0x08000001, 5));

        // Methods on Type 0:
        s.Set(5, 0, s.Name("RunBoolConsumed")); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunGetConsumed"), 0, 3, 0, -1, 0x06000002, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunBoolDiscarded"), 0, 3, 0, -1, 0x06000003, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunOutParam"), 0, 3, 0, -1, 0x06000004, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("IsReady"), 0, 4, 0, -1, 0x06000005, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("GetItems"), 0, 2, 0, -1, 0x06000006, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("GetValue"), 0, 4, 0, -1, 0x06000007, 0x86, 65535 | (1 << 16)));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("SideEffect"), 0, 3, 0, -1, 0x06000008, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunGetSetgClobber"), 0, 3, 0, -1, 0x06000009, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunGetSbbClobber"), 0, 3, 0, -1, 0x0600000A, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunGetOrMinusOneClobber"), 0, 3, 0, -1, 0x0600000B, 0x86, 65535));

        // Types table: 0=264, 1=368, 2=384(object), 3=1904(void), 4=1952(bool), 5=1984(int32&)
        s.Word(176, 6); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1952, 1984 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 1 << 16);                  // System.Void
        s.Data(1952, 0, 0, 2 << 16);                  // System.Boolean
        s.Data(1984, 0, 0, (8 << 16) | (1 << 30));    // System.Int32&

        // Method entries: 0..10
        s.Word(48, 11); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1040);
        s.Word(2116, BinarySample.Base + 0x1080);
        s.Word(2124, BinarySample.Base + 0x10C0);
        s.Word(2132, BinarySample.Base + 0x1100);
        s.Word(2140, BinarySample.Base + 0x1120);
        s.Word(2148, BinarySample.Base + 0x1140);
        s.Word(2156, BinarySample.Base + 0x1180);
        s.Word(2164, BinarySample.Base + 0x1190);
        s.Word(2172, BinarySample.Base + 0x11B0);
        s.Word(2180, BinarySample.Base + 0x11D0);

        // Method 0 (0x1000): sub rsp,28h; call 0x1100; test al,al; je +5; call 0x1180; add rsp,28h; ret
        byte[] m0 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0xf7, 0x00, 0x00, 0x00,
            0x84, 0xc0,
            0x74, 0x05,
            0xe8, 0x6e, 0x01, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m0.CopyTo(s.Image, 512);

        // Method 1 (0x1040): sub rsp,28h; call 0x1120; cmp dword ptr [rax+18h],0; jle +5; call 0x1180; add rsp,28h; ret
        byte[] m1 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0xd7, 0x00, 0x00, 0x00,
            0x83, 0x78, 0x18, 0x00,
            0x7e, 0x05,
            0xe8, 0x2c, 0x01, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m1.CopyTo(s.Image, 512 + 0x40);

        // Method 2 (0x1080): sub rsp,28h; call 0x1100; add rsp,28h; ret
        byte[] m2 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0x77, 0x00, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m2.CopyTo(s.Image, 512 + 0x80);

        // Method 3 (0x10C0): sub rsp,28h; lea rdx,[rsp+30h]; call 0x1140; test al,al; je +5; call 0x1180; add rsp,28h; ret
        byte[] m3 =
        [
            0x48, 0x83, 0xec, 0x28,
            0x48, 0x8d, 0x54, 0x24, 0x30,
            0xe8, 0x72, 0x00, 0x00, 0x00,
            0x84, 0xc0,
            0x74, 0x05,
            0xe8, 0xa9, 0x00, 0x00, 0x00,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m3.CopyTo(s.Image, 512 + 0xC0);

        // Callees at 0x1100, 0x1120, 0x1140, 0x1180
        byte[] retOne = [0xb8, 0x01, 0x00, 0x00, 0x00, 0xc3];
        retOne.CopyTo(s.Image, 512 + 0x100);
        retOne.CopyTo(s.Image, 512 + 0x120);
        retOne.CopyTo(s.Image, 512 + 0x140);
        s.Image[512 + 0x180] = 0xc3;

        // Method 8 (0x1190): sub rsp,28h; call 0x1120; cmp ecx,edx; setg al; mov [rcx+14h],al; add rsp,28h; ret
        byte[] m8 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0x87, 0xff, 0xff, 0xff,
            0x39, 0xd1,
            0x0f, 0x9f, 0xc0,
            0x88, 0x41, 0x14,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m8.CopyTo(s.Image, 512 + 0x190);

        // Method 9 (0x11B0): sub rsp,28h; call 0x1120; sbb eax,eax; mov [rcx+14h],eax; add rsp,28h; ret
        byte[] m9 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0x67, 0xff, 0xff, 0xff,
            0x19, 0xc0,
            0x89, 0x41, 0x14,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m9.CopyTo(s.Image, 512 + 0x1B0);

        // Method 10 (0x11D0): sub rsp,28h; call 0x1120; or eax,-1; mov [rcx+14h],eax; add rsp,28h; ret
        byte[] m10 =
        [
            0x48, 0x83, 0xec, 0x28,
            0xe8, 0x47, 0xff, 0xff, 0xff,
            0x83, 0xc8, 0xff,
            0x89, 0x41, 0x14,
            0x48, 0x83, 0xc4, 0x28,
            0xc3
        ];
        m10.CopyTo(s.Image, 512 + 0x1D0);

        var (nativeBoolConsumed, nativeGetConsumed, nativeBoolDiscarded, nativeOutParam, nativeSetgClobber, nativeSbbClobber, nativeOrClobber) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000001")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000004")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000009")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x0600000A")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x0600000B")[0]);
        });

        Assert.Single(nativeBoolConsumed.ConsumedQueryCalls);
        Assert.Single(nativeGetConsumed.ConsumedQueryCalls);
        Assert.Empty(nativeBoolDiscarded.ConsumedQueryCalls);
        Assert.Empty(nativeOutParam.ConsumedQueryCalls);
        Assert.Empty(nativeSetgClobber.ConsumedQueryCalls);
        Assert.Empty(nativeSbbClobber.ConsumedQueryCalls);
        Assert.Empty(nativeOrClobber.ConsumedQueryCalls);

        const string source = """
            public class Runner
            {
                public bool IsReady() => true;
                public object GetItems() => this;
                public bool GetValue(out int value) { value = 1; return true; }
                public void SideEffect() { }

                public void PopBool()
                {
                    IsReady();
                }
                public void UseBool()
                {
                    if (IsReady()) SideEffect();
                }
                public void PopGet()
                {
                    GetItems();
                }
                public void PopOutParam()
                {
                    GetValue(out _);
                }
            }
            """;

        using var pe = Compile(source, "Sample");
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        // (a) IsReady() popped in CIL while native executes test al, al; je -> caught
        var boolFinding = Assert.Single(DiscardedQueryParity.Compare(nativeBoolConsumed, ReadCil("PopBool"), BinarySample.Base));
        Assert.Equal(code, boolFinding.Code);
        Assert.Equal("HIGH", boolFinding.Severity);

        // (b) GetItems() popped in CIL while native reads [rax+18h] -> caught
        var getFinding = Assert.Single(DiscardedQueryParity.Compare(nativeGetConsumed, ReadCil("PopGet"), BinarySample.Base));
        Assert.Equal(code, getFinding.Code);
        Assert.Equal("HIGH", getFinding.Severity);

        // (c) query discarded on BOTH sides (and query consumed on BOTH sides) -> non-FP
        Assert.Empty(DiscardedQueryParity.Compare(nativeBoolDiscarded, ReadCil("PopBool"), BinarySample.Base));
        Assert.Empty(DiscardedQueryParity.Compare(nativeBoolConsumed, ReadCil("UseBool"), BinarySample.Base));
        Assert.Empty(DiscardedQueryParity.Compare(nativeSetgClobber, ReadCil("PopGet"), BinarySample.Base));
        Assert.Empty(DiscardedQueryParity.Compare(nativeSbbClobber, ReadCil("PopGet"), BinarySample.Base));
        Assert.Empty(DiscardedQueryParity.Compare(nativeOrClobber, ReadCil("PopGet"), BinarySample.Base));

        // (d) query with out parameter -> abstains
        Assert.Empty(ReadCil("PopOutParam").DiscardedQueryCalls);
        Assert.Empty(DiscardedQueryParity.Compare(nativeOutParam, ReadCil("PopOutParam"), BinarySample.Base));
    }

    [Fact]
    public void IgnoreNullCheckOnlyGuardOnDiscardedQueryReturn()
    {
        var s = new BinarySample();
        // Methods on Type 0:
        // 0: RunNullGuardIgnored at 0x1000
        // 1: RunNullGuardDeref at 0x1040
        // 2: RunUserNullCheck at 0x1080
        // 3: GetItems at 0x1100
        // 4: SideEffect at 0x1120
        // 5: RunUserMultiInstThrow at 0x1140
        // 6: RunRegisteredThrowHelper at 0x1180
        s.Set(19, 0, s.Name("Runner")); s.Set(19, 28, 0); s.Set(19, 36, 0); s.Tables[19][64] = 7;

        s.Set(5, 0, s.Name("RunNullGuardIgnored")); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunNullGuardDeref"), 0, 3, 0, -1, 0x06000002, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunUserNullCheck"), 0, 3, 0, -1, 0x06000003, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("GetItems"), 0, 2, 0, -1, 0x06000004, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("SideEffect"), 0, 3, 0, -1, 0x06000005, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunUserMultiInstThrow"), 0, 3, 0, -1, 0x06000006, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("RunRegisteredThrowHelper"), 0, 3, 0, -1, 0x06000007, 0x86, 65535));

        s.Word(176, 4); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 1 << 16); // System.Void

        s.Word(48, 7); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1040);
        s.Word(2116, BinarySample.Base + 0x1080);
        s.Word(2124, BinarySample.Base + 0x1100);
        s.Word(2132, BinarySample.Base + 0x1120);
        s.Word(2140, BinarySample.Base + 0x1140);
        s.Word(2148, BinarySample.Base + 0x1180);

        // Method 0 (0x1000): sub rsp,28h; call 0x1100; test rax,rax; je +7 (0x1015); xor eax,eax; add rsp,28h; ret; [0x1015]: call 0x1200; int3
        byte[] m0 =
        [
            0x48, 0x83, 0xec, 0x28,             // +0: sub rsp, 28h
            0xe8, 0xf7, 0x00, 0x00, 0x00,       // +4: call 0x1100 (next=0x1009, rel=0xF7)
            0x48, 0x85, 0xc0,                   // +9: test rax, rax
            0x74, 0x07,                         // +12: je +7 -> +21 (0x1015)
            0x31, 0xc0,                         // +14: xor eax, eax
            0x48, 0x83, 0xc4, 0x28,             // +16: add rsp, 28h
            0xc3,                               // +20: ret
            0xe8, 0xe6, 0x01, 0x00, 0x00,       // +21 (0x1015): call 0x1200 (next=0x101A, rel=0x1E6)
            0xcc                                // +26: int3
        ];
        m0.CopyTo(s.Image, 512);

        // Method 1 (0x1040): sub rsp,28h; call 0x1100; test rax,rax; je +16 (0x105E); cmp dword ptr [rax+18h],0; jle +5; call 0x1120; add rsp,28h; ret; [0x105E]: call 0x1200; int3
        byte[] m1 =
        [
            0x48, 0x83, 0xec, 0x28,             // +0: sub rsp, 28h
            0xe8, 0xb7, 0x00, 0x00, 0x00,       // +4: call 0x1100 (next=0x1049, rel=0xB7)
            0x48, 0x85, 0xc0,                   // +9: test rax, rax
            0x74, 0x10,                         // +12: je +16 -> +30 (0x105E)
            0x83, 0x78, 0x18, 0x00,             // +14: cmp dword ptr [rax+18h], 0
            0x7e, 0x05,                         // +18: jle +5 -> +25 (0x1059)
            0xe8, 0xc2, 0x00, 0x00, 0x00,       // +20: call 0x1120 (next=0x1059, rel=0xC2)
            0x48, 0x83, 0xc4, 0x28,             // +25: add rsp, 28h
            0xc3,                               // +29: ret
            0xe8, 0x9d, 0x01, 0x00, 0x00,       // +30 (0x105E): call 0x1200 (next=0x1063, rel=0x19D)
            0xcc                                // +35: int3
        ];
        m1.CopyTo(s.Image, 512 + 0x40);

        // Method 2 (0x1080): sub rsp,28h; call 0x1100; test rax,rax; je +5 (0x1093); call 0x1120; add rsp,28h; ret
        byte[] m2 =
        [
            0x48, 0x83, 0xec, 0x28,             // +0: sub rsp, 28h
            0xe8, 0x77, 0x00, 0x00, 0x00,       // +4: call 0x1100 (next=0x1089, rel=0x77)
            0x48, 0x85, 0xc0,                   // +9: test rax, rax
            0x74, 0x05,                         // +12: je +5 -> +19 (0x1093)
            0xe8, 0x88, 0x00, 0x00, 0x00,       // +14: call 0x1120 (next=0x1093, rel=0x88)
            0x48, 0x83, 0xc4, 0x28,             // +19: add rsp, 28h
            0xc3                                // +23: ret
        ];
        m2.CopyTo(s.Image, 512 + 0x80);

        s.Image[512 + 0x100] = 0xc3; // GetItems
        s.Image[512 + 0x120] = 0xc3; // SideEffect

        // Method 5 (0x1140): sub rsp,28h; call 0x1100; test rax,rax; je +7 (0x1155); xor eax,eax; add rsp,28h; ret; [0x1155]: mov ecx,1; call 0x1200; call 0x1210; int3
        byte[] m5 =
        [
            0x48, 0x83, 0xec, 0x28,             // +0: sub rsp, 28h
            0xe8, 0xb7, 0xff, 0xff, 0xff,       // +4: call 0x1100 (next=0x1149, rel=-0x49)
            0x48, 0x85, 0xc0,                   // +9: test rax, rax
            0x74, 0x07,                         // +12: je +7 -> +21 (0x1155)
            0x31, 0xc0,                         // +14: xor eax, eax
            0x48, 0x83, 0xc4, 0x28,             // +16: add rsp, 28h
            0xc3,                               // +20: ret
            0xb9, 0x01, 0x00, 0x00, 0x00,       // +21 (0x1155): mov ecx, 1
            0xe8, 0xa1, 0x00, 0x00, 0x00,       // +26: call 0x1200 (next=0x115F, rel=0xA1)
            0xe8, 0xac, 0x00, 0x00, 0x00,       // +31: call 0x1210 (next=0x1164, rel=0xAC)
            0xcc                                // +36: int3
        ];
        m5.CopyTo(s.Image, 512 + 0x140);

        // Method 6 (0x1180): sub rsp,28h; call 0x1100; test rax,rax; je +7 (0x1195); xor eax,eax; add rsp,28h; ret; [0x1195]: call 0x1120 (registered SideEffect!); int3
        byte[] m6 =
        [
            0x48, 0x83, 0xec, 0x28,             // +0: sub rsp, 28h
            0xe8, 0x77, 0xff, 0xff, 0xff,       // +4: call 0x1100 (next=0x1189, rel=-0x89)
            0x48, 0x85, 0xc0,                   // +9: test rax, rax
            0x74, 0x07,                         // +12: je +7 -> +21 (0x1195)
            0x31, 0xc0,                         // +14: xor eax, eax
            0x48, 0x83, 0xc4, 0x28,             // +16: add rsp, 28h
            0xc3,                               // +20: ret
            0xe8, 0x86, 0xff, 0xff, 0xff,       // +21 (0x1195): call 0x1120 (next=0x119A, rel=-0x7A)
            0xcc                                // +26: int3
        ];
        m6.CopyTo(s.Image, 512 + 0x180);

        var (ignored, deref, userCheck, userMultiThrow, registeredThrow) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000001")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000006")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000007")[0]);
        });

        Assert.Empty(ignored.ConsumedQueryCalls);
        Assert.Single(deref.ConsumedQueryCalls);
        Assert.Single(userCheck.ConsumedQueryCalls);
        Assert.Single(userMultiThrow.ConsumedQueryCalls);
        Assert.Single(registeredThrow.ConsumedQueryCalls);

        const string source = """
            public class Runner
            {
                public object GetItems() => null;
                public void PopGet() { GetItems(); }
            }
            """;
        using var pe = Compile(source, "Sample");
        var popGet = CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, "PopGet") & 0xffffff));

        Assert.Empty(DiscardedQueryParity.Compare(ignored, popGet, BinarySample.Base));
        Assert.Equal("DISCARDED_QUERY_RETURN", Assert.Single(DiscardedQueryParity.Compare(deref, popGet, BinarySample.Base)).Code);
        Assert.Equal("DISCARDED_QUERY_RETURN", Assert.Single(DiscardedQueryParity.Compare(userCheck, popGet, BinarySample.Base)).Code);
        Assert.Equal("DISCARDED_QUERY_RETURN", Assert.Single(DiscardedQueryParity.Compare(userMultiThrow, popGet, BinarySample.Base)).Code);
        Assert.Equal("DISCARDED_QUERY_RETURN", Assert.Single(DiscardedQueryParity.Compare(registeredThrow, popGet, BinarySample.Base)).Code);
    }

    [Fact]
    public void ExtractInlineDwordFloatLiteralsForVectorStructsAndIgnoreIntegers()
    {
        var s = new BinarySample();
        int nsUnity = s.Name("UnityEngine");
        int vec3Name = s.Name("Vector3");

        // Type 0: Runner (fields 0..1: int Count @ +0x10, UnityEngine.Vector3 Offset @ +0x18; methods 0..3)
        s.Set(19, 0, s.Name("Runner"));
        s.Set(19, 32, 0); // FieldStart = 0
        s.Set(19, 36, 0); // MethodStart = 0
        s.Tables[19][64] = 4; // MethodCount = 4
        s.Tables[19][68] = 2; // FieldCount = 2

        // Type 1: UnityEngine.Vector3 (valuetype, bits=1, fields 2..4: x, y, z @ +0, +4, +8)
        int[] vec3Type = new int[22];
        vec3Type[0] = vec3Name;
        vec3Type[1] = nsUnity;
        vec3Type[2] = 6; // Self type index = 6 (Vector3 valuetype)
        vec3Type[3] = -1; // Declaring
        vec3Type[4] = -1; // Parent
        vec3Type[5] = -1; // Element
        vec3Type[6] = -1; // Container
        vec3Type[8] = 2; // FieldStart = 2
        vec3Type[9] = 4; // MethodStart = 4
        vec3Type[17] = 3; // FieldCount = 3 (offset 68)
        vec3Type[20] = 1; // Bits = 1 (valuetype, offset 80)
        vec3Type[21] = 0x02000002;
        foreach (int w in vec3Type) s.Tables[19].AddRange(BitConverter.GetBytes(w));

        // Image 0 now has 2 types (Type 0 and Type 1)
        s.Set(20, 12, 2);

        // Fields (table 11):
        // 0: Runner.Count (System.Int32, type 4)
        // 1: Runner.Offset (UnityEngine.Vector3, type 6)
        // 2: Vector3.x (System.Single, type 5)
        // 3: Vector3.y (System.Single, type 5)
        // 4: Vector3.z (System.Single, type 5)
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Count"), 4, 0x04000001));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Offset"), 6, 0x04000002));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("x"), 5, 0x04000003));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("y"), 5, 0x04000004));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("z"), 5, 0x04000005));

        // Field offsets & type definition sizes for Type 0 (Runner) and Type 1 (Vector3):
        s.Word(208, 2); s.Pointer(216, 2300);
        s.Pointer(2300, 2320); // Type 0 field offsets
        s.Pointer(2308, 2336); // Type 1 field offsets
        s.Data(2320, 0x10, 0x18); // Runner.Count=+0x10, Runner.Offset=+0x18
        s.Data(2336, 0, 4, 8);    // Vector3.x=+0, y=+4, z=+8
        s.Word(224, 2); s.Pointer(232, 2360);
        s.Pointer(2360, 2376); s.Pointer(2368, 2392);
        s.Data(2376, 40, 0, 0, 0); // Runner instance_size = 40
        s.Data(2392, 28, 0, 0, 0); // Vector3 instance_size = 16 + 12 = 28 (ValueSize = 12)

        // Parameter 0: v (UnityEngine.Vector3, type 6) for ConsumeVector3
        s.Tables[10].AddRange(BinarySample.Words(s.Name("v"), 0x08000001, 6));

        // Methods on Type 0:
        // 0: ApplyOffset() -> void at 0x1000
        // 1: WriteStructField() -> void at 0x1040
        // 2: WriteIntFieldAndStackInt() -> void at 0x1080
        // 3: ConsumeVector3(UnityEngine.Vector3 v) -> void at 0x1100
        s.Set(5, 0, s.Name("ApplyOffset")); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(s.Name("WriteStructField"), 0, 3, 0, -1, 0x06000002, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("WriteIntFieldAndStackInt"), 0, 3, 0, -1, 0x06000003, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("ConsumeVector3"), 0, 3, 0, -1, 0x06000004, 0x86, 65535 | (1 << 16)));

        // Types table: 0=264, 1=368, 2=384, 3=1904(void), 4=1920(int32), 5=1936(float), 6=1952(Vector3 valuetype)
        s.Word(176, 7); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1920, 1936, 1952 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 1 << 16);   // System.Void
        s.Data(1920, 0, 0, 8 << 16);   // System.Int32
        s.Data(1936, 0, 0, 12 << 16);  // System.Single
        s.Data(1952, 1, 0, 0x11 << 16); // ELEMENT_TYPE_VALUETYPE -> Type 1 (UnityEngine.Vector3)

        // Method entries: 0..3
        s.Word(48, 4); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1040);
        s.Word(2116, BinarySample.Base + 0x1080);
        s.Word(2124, BinarySample.Base + 0x1100);

        // Method 0 (0x1000): sub rsp,48h; mov dword [rsp+30h], 1.5f; mov dword [rsp+34h], 2.5f; mov dword [rsp+38h], 0f; lea rdx,[rsp+30h]; call 0x1100; add rsp,48h; ret
        byte[] m0 =
        [
            0x48, 0x83, 0xec, 0x48,
            0xc7, 0x44, 0x24, 0x30, 0x00, 0x00, 0xc0, 0x3f, // 1.5f
            0xc7, 0x44, 0x24, 0x34, 0x00, 0x00, 0x20, 0x40, // 2.5f
            0xc7, 0x44, 0x24, 0x38, 0x00, 0x00, 0x00, 0x00, // 0.0f
            0x48, 0x8d, 0x54, 0x24, 0x30,                   // lea rdx, [rsp+30h]
            0xe8, 0xda, 0x00, 0x00, 0x00,                   // call 0x1100 (offset +33, next=+38=0x1026, rel=0xDA)
            0x48, 0x83, 0xc4, 0x48,
            0xc3
        ];
        m0.CopyTo(s.Image, 512);

        // Method 1 (0x1040): mov dword [rcx+18h], 3.5f; mov dword [rcx+1Ch], -0.75f; ret
        byte[] m1 =
        [
            0xc7, 0x41, 0x18, 0x00, 0x00, 0x60, 0x40,       // 3.5f
            0xc7, 0x41, 0x1c, 0x00, 0x00, 0x40, 0xbf,       // -0.75f
            0xc3
        ];
        m1.CopyTo(s.Image, 512 + 0x40);

        // Method 2 (0x1080): sub rsp,48h; mov dword [rcx+10h], 0x3F800000 (int field!); mov dword [rsp+30h], 0x3FC00000 (unpassed stack int!); add rsp,48h; ret
        byte[] m2 =
        [
            0x48, 0x83, 0xec, 0x48,
            0xc7, 0x41, 0x10, 0x00, 0x00, 0x80, 0x3f,
            0xc7, 0x44, 0x24, 0x30, 0x00, 0x00, 0xc0, 0x3f,
            0x48, 0x83, 0xc4, 0x48,
            0xc3
        ];
        m2.CopyTo(s.Image, 512 + 0x80);

        s.Image[512 + 0x100] = 0xc3; // ConsumeVector3

        var (applyOffset, writeStructField, writeInts) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000001")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0]);
        });

        Assert.Contains(applyOffset.Literals, l => l.Text == "1.5f");
        Assert.Contains(applyOffset.Literals, l => l.Text == "2.5f");
        Assert.Contains(writeStructField.Literals, l => l.Text == "3.5f");
        Assert.Contains(writeStructField.Literals, l => l.Text == "-0.75f");
        Assert.Empty(writeInts.Literals);

        const string source = """
            namespace UnityEngine
            {
                public struct Vector3
                {
                    public float x, y, z;
                    public Vector3(float x, float y, float z) { this.x = x; this.y = y; this.z = z; }
                }
            }
            public class Runner
            {
                public void ConsumeVector3(UnityEngine.Vector3 v) {}
                public void GoodApply() => ConsumeVector3(new UnityEngine.Vector3(1.5f, 2.5f, 0f));
                public void BadApply() => ConsumeVector3(new UnityEngine.Vector3(1.25f, 2.5f, 0f));
            }
            """;
        using var pe = Compile(source, "Sample");
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        Assert.Empty(LiteralParity.Floats(applyOffset, ReadCil("GoodApply"), BinarySample.Base, false));
        var missing = Assert.Single(LiteralParity.Floats(applyOffset, ReadCil("BadApply"), BinarySample.Base, false));
        Assert.Equal("CONST_FLOAT_MISSING", missing.Code);
        Assert.Contains("1.5f", missing.Expected);
    }

    [Fact]
    public void RejectReusedStackSlotsHiddenReturnBuffersSubnormalsAndExplicitUnions()
    {
        var s = new BinarySample();
        int nsUnity = s.Name("UnityEngine");
        int vec3Name = s.Name("Vector3");

        // Type 0: Runner (ExplicitLayout 0x10! overlapping int Count @ +0x10 and Vector3 Offset @ +0x10; methods 0..4)
        s.Set(19, 0, s.Name("Runner"));
        s.Set(19, 28, 0x191); // Flags: ExplicitLayout (0x10) | Public | AutoClass
        s.Set(19, 32, 0);
        s.Set(19, 36, 0);
        s.Tables[19][64] = 5;
        s.Tables[19][68] = 2;

        // Type 1: UnityEngine.Vector3 (valuetype, bits=1, fields 2..4: x, y, z @ +0, +4, +8)
        int[] vec3Type = new int[22];
        vec3Type[0] = vec3Name;
        vec3Type[1] = nsUnity;
        vec3Type[2] = 6;
        vec3Type[3] = -1;
        vec3Type[4] = -1;
        vec3Type[5] = -1;
        vec3Type[6] = -1;
        vec3Type[8] = 2;
        vec3Type[9] = 5;
        vec3Type[17] = 3;
        vec3Type[20] = 1;
        vec3Type[21] = 0x02000002;
        foreach (int w in vec3Type) s.Tables[19].AddRange(BitConverter.GetBytes(w));
        s.Set(20, 12, 2);

        s.Tables[11].AddRange(BinarySample.Words(s.Name("Count"), 4, 0x04000001));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Offset"), 6, 0x04000002));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("x"), 5, 0x04000003));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("y"), 5, 0x04000004));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("z"), 5, 0x04000005));

        s.Word(208, 2); s.Pointer(216, 2300);
        s.Pointer(2300, 2320);
        s.Pointer(2308, 2336);
        s.Data(2320, 0x10, 0x10); // ExplicitLayout union: Count & Offset share +0x10
        s.Data(2336, 0, 4, 8);
        s.Word(224, 2); s.Pointer(232, 2360);
        s.Pointer(2360, 2376); s.Pointer(2368, 2392);
        s.Data(2376, 40, 0, 0, 0);
        s.Data(2392, 28, 0, 0, 0);

        s.Tables[10].AddRange(BinarySample.Words(s.Name("v"), 0x08000001, 6));

        // Methods:
        // 0: ReusedStackSlotAfterCall at 0x1000
        // 1: HiddenReturnBufferReuse at 0x1040
        // 2: ExplicitUnionAndSubnormal at 0x1080
        // 3: ConsumeVector3(Vector3) at 0x1100
        // 4: GetVector3() -> Vector3 at 0x1120
        s.Set(5, 0, s.Name("ReusedStackSlotAfterCall")); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(s.Name("HiddenReturnBufferReuse"), 0, 3, 0, -1, 0x06000002, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("ExplicitUnionAndSubnormal"), 0, 3, 0, -1, 0x06000003, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("ConsumeVector3"), 0, 3, 0, -1, 0x06000004, 0x86, 65535 | (1 << 16)));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("GetVector3"), 0, 6, 0, -1, 0x06000005, 0x86, 65535));

        s.Word(176, 7); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1920, 1936, 1952 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 1 << 16);
        s.Data(1920, 0, 0, 8 << 16);
        s.Data(1936, 0, 0, 12 << 16);
        s.Data(1952, 1, 0, 0x11 << 16);

        s.Word(48, 5); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1040);
        s.Word(2116, BinarySample.Base + 0x1080);
        s.Word(2124, BinarySample.Base + 0x1100);
        s.Word(2132, BinarySample.Base + 0x1120);

        // Method 0 (0x1000): sub rsp,48h; mov dword [rsp+30h], 1.5f; lea rdx,[rsp+30h]; call ConsumeVector3; mov dword [rsp+30h], 0x40000000 (reused int!); add rsp,48h; ret
        byte[] m0 =
        [
            0x48, 0x83, 0xec, 0x48,
            0xc7, 0x44, 0x24, 0x30, 0x00, 0x00, 0xc0, 0x3f, // 1.5f (reaches ConsumeVector3)
            0x48, 0x8d, 0x54, 0x24, 0x30,                   // lea rdx, [rsp+30h]
            0xe8, 0xea, 0x00, 0x00, 0x00,                   // call 0x1100 (offset +17, next=+22=0x1016, rel=0xEA)
            0xc7, 0x44, 0x24, 0x30, 0x00, 0x00, 0x00, 0x40, // 0x40000000 AFTER call (reused slot -> MUST NOT decode as 2f!)
            0x48, 0x83, 0xc4, 0x48,
            0xc3
        ];
        m0.CopyTo(s.Image, 512);

        // Method 1 (0x1040): sub rsp,48h; mov dword [rsp+30h], 0x40000000; lea rcx,[rsp+30h]; call GetVector3 (hidden return buffer!); add rsp,48h; ret
        byte[] m1 =
        [
            0x48, 0x83, 0xec, 0x48,
            0xc7, 0x44, 0x24, 0x30, 0x00, 0x00, 0x00, 0x40, // dead int write before hidden return buffer call
            0x48, 0x8d, 0x4c, 0x24, 0x30,                   // lea rcx, [rsp+30h] (hidden result buffer!)
            0xe8, 0xca, 0x00, 0x00, 0x00,                   // call 0x1120 (offset +17, next=+22=0x1056, rel=0xCA)
            0x48, 0x83, 0xc4, 0x48,
            0xc3
        ];
        m1.CopyTo(s.Image, 512 + 0x40);

        // Method 2 (0x1080): mov dword [rcx+10h], 0x40000000 (ExplicitLayout union); mov dword [rcx+14h], 2 (subnormal & ExplicitLayout); ret
        byte[] m2 =
        [
            0xc7, 0x41, 0x10, 0x00, 0x00, 0x00, 0x40,
            0xc7, 0x41, 0x14, 0x02, 0x00, 0x00, 0x00,
            0xc3
        ];
        m2.CopyTo(s.Image, 512 + 0x80);

        s.Image[512 + 0x100] = 0xc3;
        s.Image[512 + 0x120] = 0xc3;

        var (reused, hiddenRet, unionSubnormal) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000001")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0]);
        });

        Assert.Equal("1.5f", Assert.Single(reused.Literals).Text);
        Assert.Empty(hiddenRet.Literals);
        Assert.Empty(unionSubnormal.Literals);
    }

    [Fact]
    public void LiteralParityFloatsHandlesSignReciprocalAndPartialInlining()
    {
        const string source = """
            public class Calc
            {
                public float GetDelay() => 1f;
                public float SubDelay() => GetDelay() - 1.5f;
                public float DivDelay() => GetDelay() / 4f;
                public float TwiceHelper() => GetDelay() + GetDelay();
            }
            """;
        using var pe = Compile(source, "Sample");
        MethodContract ReadCil(string name) => CilContract.Read(pe, MetadataTokens.MethodDefinitionHandle(Token(pe, name) & 0xffffff));

        static BasicBlock[] DecodeBlock(byte[] bytes)
        {
            var decoder = Iced.Intel.Decoder.Create(64, bytes, 0);
            List<Iced.Intel.Instruction> list = [];
            while (decoder.IP < (ulong)bytes.Length) list.Add(decoder.Decode());
            return [new BasicBlock(0, [.. list], [])];
        }

        // 1. Native compiles GetDelay() - 1.5f as addss xmm0, [-1.5f] (RIP-relative) -> must NOT FP
        byte[] addNegCode = [0xf3, 0x0f, 0x58, 0x05, 0x00, 0x00, 0x00, 0x00, 0xc3]; // addss xmm0, dword ptr [rip]
        var addNegBlocks = DecodeBlock(addNegCode);
        var subCil = ReadCil("SubDelay");
        var addNegNative = Body(1) with
        {
            Blocks = addNegBlocks,
            Calls = subCil.Calls,
            Literals = [new(0, 4, BitConverter.SingleToUInt32Bits(-1.5f), "-1.5f")]
        };
        Assert.Empty(LiteralParity.Floats(addNegNative, subCil, 0, false));

        // 2. Native compiles GetDelay() / 4f as mulss xmm0, [0.25f] (RIP-relative) -> must NOT FP
        byte[] mulRecipCode = [0xf3, 0x0f, 0x59, 0x05, 0x00, 0x00, 0x00, 0x00, 0xc3]; // mulss xmm0, dword ptr [rip]
        var mulRecipBlocks = DecodeBlock(mulRecipCode);
        var divCil = ReadCil("DivDelay");
        var mulRecipNative = Body(1) with
        {
            Blocks = mulRecipBlocks,
            Calls = divCil.Calls,
            Literals = [new(0, 4, BitConverter.SingleToUInt32Bits(0.25f), "0.25f")]
        };
        Assert.Empty(LiteralParity.Floats(mulRecipNative, divCil, 0, false));

        // 3. Candidate calls GetDelay() twice, native inlined one site (only 1 call + inlined 3.5f literal) -> abstains
        var twiceCil = ReadCil("TwiceHelper");
        var partialInlinedNative = Body(1) with
        {
            Calls = [twiceCil.Calls[0]],
            Literals = [new(0, 4, BitConverter.SingleToUInt32Bits(3.5f), "3.5f")]
        };
        Assert.Empty(LiteralParity.Floats(partialInlinedNative, twiceCil, 0, false));
    }

    [CatalogTheory]
    [InlineData("FIELD_WRITE_MISSING")]
    public void DetectMissingFieldWritesIncludingCoalescedAndRmwStoresWithoutFalsePositives(string code)
    {
        var s = new BinarySample();
        int trackerName = s.Name("Tracker");
        int unionName = s.Name("UnionBox");
        int pairName = s.Name("PairStruct");

        // Type 0: Tracker (normal class, 3 methods [0..2], 3 fields [0..2]: First @+10, Second @+11, Counter @+14)
        s.Set(19, 0, trackerName);
        s.Set(19, 28, 0x181); // Public | AutoLayout
        s.Set(19, 32, 0);     // FieldStart = 0
        s.Set(19, 36, 0);     // MethodStart = 0
        s.Tables[19][64] = 3; // MethodCount = 3
        s.Tables[19][68] = 3; // FieldCount = 3

        // Type 1: UnionBox (ExplicitLayout 0x10, 1 method [3], 2 fields [3..4]: FlagA @+10, FlagB @+11)
        int[] unionType = new int[22];
        unionType[0] = unionName;
        unionType[2] = 6;  // Self type index
        unionType[3] = -1;
        unionType[4] = -1;
        unionType[5] = -1;
        unionType[6] = -1;
        unionType[7] = 0x191; // Public | ExplicitLayout (0x10)
        unionType[8] = 3;  // FieldStart
        unionType[9] = 3;  // MethodStart
        unionType[16] = 1; // MethodCount (short at byte 64)
        unionType[17] = 2; // FieldCount (short at byte 68)
        unionType[21] = 0x02000002;
        foreach (int w in unionType) s.Tables[19].AddRange(BitConverter.GetBytes(w));

        // Type 2: PairStruct (valuetype, bits=1, 0 methods, 3 fields [5..7]: A @+0, B @+1, N @+4)
        int[] pairType = new int[22];
        pairType[0] = pairName;
        pairType[2] = 7;  // Self type index
        pairType[3] = -1;
        pairType[4] = -1;
        pairType[5] = -1;
        pairType[6] = -1;
        pairType[7] = 0x189; // Public | SequentialLayout
        pairType[8] = 5;  // FieldStart
        pairType[9] = 4;  // MethodStart
        pairType[17] = 3; // FieldCount
        pairType[20] = 1; // ValueType bit
        pairType[21] = 0x02000003;
        foreach (int w in pairType) s.Tables[19].AddRange(BitConverter.GetBytes(w));
        s.Set(20, 12, 3); // Image type count = 3

        // Fields: 0=First(bool), 1=Second(bool), 2=Counter(int), 3=FlagA(bool), 4=FlagB(bool), 5=A(bool), 6=B(bool), 7=N(int)
        s.Tables[11].AddRange(BinarySample.Words(s.Name("First"), 4, 0x04000001));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Second"), 4, 0x04000002));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Counter"), 5, 0x04000003));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("FlagA"), 4, 0x04000004));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("FlagB"), 4, 0x04000005));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("A"), 4, 0x04000006));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("B"), 4, 0x04000007));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("N"), 5, 0x04000008));

        // Field offsets per type
        s.Word(208, 3); s.Pointer(216, 2300);
        s.Pointer(2300, 2328);
        s.Pointer(2308, 2344);
        s.Pointer(2316, 2356);
        s.Data(2328, 0x10, 0x11, 0x14);
        s.Data(2344, 0x10, 0x11);
        s.Data(2356, 16, 17, 20); // boxed offsets for PairStruct (value type subtracts 16 -> 0, 1, 4)

        // Type definition sizes (PairStruct boxed size = 28 -> value size = 12 -> hidden RCX return buffer)
        s.Word(224, 3); s.Pointer(232, 2380);
        s.Pointer(2380, 2408);
        s.Pointer(2388, 2424);
        s.Pointer(2396, 2440);
        s.Data(2408, 32, 0, 0, 0);
        s.Data(2424, 32, 0, 0, 0);
        s.Data(2440, 28, 0, 0, 0);

        // Methods:
        // 0: Tracker.SetPair() -> void at 0x1000
        // 1: Tracker.BumpCounter() -> void at 0x1020
        // 2: Tracker.BuildPair() -> PairStruct at 0x1040 (hidden return buffer in RCX)
        // 3: UnionBox.WriteUnion() -> void at 0x1060
        s.Set(5, 0, s.Name("SetPair")); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x86); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(s.Name("BumpCounter"), 0, 3, 0, -1, 0x06000002, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("BuildPair"), 0, 7, 0, -1, 0x06000003, 0x86, 65535));
        s.Tables[5].AddRange(BinarySample.Words(s.Name("WriteUnion"), 1, 3, 0, -1, 0x06000004, 0x86, 65535));

        // Runtime type descriptors: 0..2 default, 3=void, 4=bool, 5=int, 6=UnionBox(class), 7=PairStruct(valuetype)
        s.Word(176, 8); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1920, 1936, 1952, 1968 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 1 << 16);    // System.Void
        s.Data(1920, 0, 0, 2 << 16);    // System.Boolean
        s.Data(1936, 0, 0, 8 << 16);    // System.Int32
        s.Data(1952, 1, 0, 0x12 << 16); // UnionBox (class, type 1)
        s.Data(1968, 2, 0, 0x11 << 16); // PairStruct (valuetype, type 2)

        s.Word(48, 4); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1020);
        s.Word(2116, BinarySample.Base + 0x1040);
        s.Word(2124, BinarySample.Base + 0x1060);

        // Method 0 (0x1000): mov word ptr [rcx+10h], 1; ret
        byte[] m0 = [0x66, 0xc7, 0x41, 0x10, 0x01, 0x00, 0xc3];
        m0.CopyTo(s.Image, 512);

        // Method 1 (0x1020): inc dword ptr [rcx+14h]; ret
        byte[] m1 = [0xff, 0x41, 0x14, 0xc3];
        m1.CopyTo(s.Image, 512 + 0x20);

        // Method 2 (0x1040): mov word ptr [rcx], 1; mov rax, rcx; ret (hidden struct-return buffer in RCX)
        byte[] m2 = [0x66, 0xc7, 0x01, 0x01, 0x00, 0x48, 0x89, 0xc8, 0xc3];
        m2.CopyTo(s.Image, 512 + 0x40);

        // Method 3 (0x1060): mov word ptr [rcx+10h], 1; ret (ExplicitLayout union)
        byte[] m3 = [0x66, 0xc7, 0x41, 0x10, 0x01, 0x00, 0xc3];
        m3.CopyTo(s.Image, 512 + 0x60);

        var (setPair, bumpCounter, buildPair, writeUnion) = s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            return (
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000001")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000003")[0],
                Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000004")[0]);
        });

        // (a) Coalesced mov word ptr [rcx+10h], 1 expands to both First=true and Second=false
        Assert.Equal(2, setPair.Fields.Length);
        Assert.All(setPair.Fields, f => { Assert.True(f.Coalesced); Assert.Equal(OpAccess.Write, f.Access); });
        Assert.Contains(setPair.Fields, f => f.Field == "First" && f.Value == "true");
        Assert.Contains(setPair.Fields, f => f.Field == "Second" && f.Value == "false");

        // (b) RMW inc dword ptr [rcx+14h] records OpAccess.ReadWrite
        var rmw = Assert.Single(bumpCounter.Fields);
        Assert.Equal("Counter", rmw.Field);
        Assert.Equal(OpAccess.ReadWrite, rmw.Access);

        // (d) Hidden struct-return buffer & ExplicitLayout union must NOT produce coalesced writes
        Assert.Empty(buildPair.Fields);
        Assert.DoesNotContain(writeUnion.Fields, f => f.Coalesced);
        Assert.DoesNotContain(writeUnion.Fields, f => f.Field == "FlagB");

        const string source = """
            public struct PairStruct { public bool A; public bool B; public int N; }
            public class Tracker
            {
                public bool First;
                public bool Second;
                public int Counter;
                public void SetPairDropped() { First = true; }
                public void SetPairComplete() { First = true; Second = false; }
                public int ReadOnlyCounter() => Counter;
                public string ReadCounterToString() => Counter.ToString();
                public void BumpDirect() { Counter++; }
                public void BumpViaRef() { Increment(ref Counter); }
                public void BumpViaHelper() { HelperBump(); }
                public void BumpViaExternal() { ExternalBump(); }
                void HelperBump() { Counter++; }
                public virtual void ExternalBump() {}
                static void Increment(ref int value) { value++; }
                public PairStruct BuildPair() => new PairStruct { A = true, B = false };
            }
            """;
        using var pe = Compile(source, "Sample");

        // (a) Dropped 2nd bool write caught by FIELD_WRITE_MISSING
        var droppedPair = Assert.Single(FieldParity.Compare(setPair, BinarySample.Base, pe, Token(pe, "SetPairDropped")));
        Assert.Equal(code, droppedPair.Code);
        Assert.Equal("HIGH", droppedPair.Severity);
        Assert.Contains("Second", droppedPair.Expected);

        // (a2) Complete coalesced write has 0 findings
        Assert.Empty(FieldParity.Compare(setPair, BinarySample.Base, pe, Token(pe, "SetPairComplete")));

        // (b) RMW counter write caught even when CIL reads Counter or calls Counter.ToString()
        var readOnly = Assert.Single(FieldParity.Compare(bumpCounter, BinarySample.Base, pe, Token(pe, "ReadOnlyCounter")));
        Assert.Equal(code, readOnly.Code);
        var toStringRead = Assert.Single(FieldParity.Compare(bumpCounter, BinarySample.Base, pe, Token(pe, "ReadCounterToString")));
        Assert.Equal(code, toStringRead.Code);

        // (c) Matching direct write, ref/ldflda write, inlined CilClosure helper, and resolveOriginal helper are all non-FP
        Assert.Empty(FieldParity.Compare(bumpCounter, BinarySample.Base, pe, Token(pe, "BumpDirect")));
        Assert.Empty(FieldParity.Compare(bumpCounter, BinarySample.Base, pe, Token(pe, "BumpViaRef")));
        Assert.Empty(FieldParity.Compare(bumpCounter, BinarySample.Base, pe, Token(pe, "BumpViaHelper")));
        Assert.Empty(FieldParity.Compare(bumpCounter, BinarySample.Base, pe, Token(pe, "BumpViaExternal"),
            resolveOriginal: target => target.Contains("ExternalBump", StringComparison.Ordinal) ? bumpCounter : null));

        // (d) Hidden struct-return buffer is non-FP
        Assert.Empty(FieldParity.Compare(buildPair, BinarySample.Base, pe, Token(pe, "BuildPair")));
    }

    [Fact]
    public void HandleCoalescedConstructorStoresWholeStructThisWritesAndNestedLdfldReads()
    {
        // 1. Coalesced post-base() store in constructor must not crash ConstructorBody.Prove
        var s = new BinarySample();
        int baseName = s.Name("BaseType");
        int derivedName = s.Name("DerivedType");
        int ctorName = s.Name(".ctor");

        // Type 0: BaseType (1 method [0]: .ctor at 0x1000, 0 fields)
        s.Set(19, 0, baseName);
        s.Set(19, 28, 0x181);
        s.Set(19, 32, 0);
        s.Set(19, 36, 0);
        s.Tables[19][64] = 1;
        s.Tables[19][68] = 0;

        // Type 1: DerivedType : BaseType (1 method [1]: .ctor at 0x1020, 2 fields [0..1]: First @+10, Second @+11)
        int[] derivedType = new int[22];
        derivedType[0] = derivedName;
        derivedType[2] = 5; // Self
        derivedType[3] = -1;
        derivedType[4] = 4; // Parent = BaseType
        derivedType[5] = -1;
        derivedType[6] = -1;
        derivedType[7] = 0x181;
        derivedType[8] = 0;  // FieldStart
        derivedType[9] = 1;  // MethodStart
        derivedType[16] = 1; // MethodCount
        derivedType[17] = 2; // FieldCount
        derivedType[21] = 0x02000002;
        foreach (int w in derivedType) s.Tables[19].AddRange(BitConverter.GetBytes(w));
        s.Set(20, 12, 2);

        s.Tables[11].AddRange(BinarySample.Words(s.Name("First"), 6, 0x04000001));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Second"), 6, 0x04000002));

        s.Word(208, 2); s.Pointer(216, 2300);
        s.Pointer(2300, 2320);
        s.Pointer(2308, 2324);
        s.Data(2324, 0x10, 0x11);
        s.Word(224, 2); s.Pointer(232, 2360);
        s.Pointer(2360, 2376); s.Pointer(2368, 2392);
        s.Data(2376, 16, 0, 0, 0);
        s.Data(2392, 32, 0, 0, 0);

        s.Set(5, 0, ctorName); s.Set(5, 8, 3); s.Set(5, 12, 0); s.Set(5, 24, 0x1886); s.Tables[5][30] = 0;
        s.Tables[5].AddRange(BinarySample.Words(ctorName, 1, 3, 0, -1, 0x06000002, 0x1886, 65535));

        s.Word(176, 7); s.Pointer(184, 1840);
        foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1920, 1936, 1952 }.Index()) s.Pointer(1840 + 8 * n, off);
        s.Data(1904, 0, 0, 1 << 16);    // 3: System.Void
        s.Data(1920, 0, 0, 0x12 << 16); // 4: BaseType (type 0)
        s.Data(1936, 1, 0, 0x12 << 16); // 5: DerivedType (type 1)
        s.Data(1952, 0, 0, 2 << 16);    // 6: System.Boolean

        s.Word(48, 2); s.Pointer(56, 2100);
        s.Word(2100, BinarySample.Base + 0x1000);
        s.Word(2108, BinarySample.Base + 0x1020);

        // Method 0 (0x1000): ret
        s.Image[512] = 0xc3;
        // Method 1 (0x1020): push rbx; sub rsp,20h; mov rbx,rcx; call 0x1000; mov word ptr [rbx+10h],1; add rsp,20h; pop rbx; ret
        // call at +8 (0x1028), next IP = 0x102D, rel = 0x1000 - 0x102D = -0x2D = 0xFFFFFFD3
        byte[] derivedCtorCode = [0x53, 0x48, 0x83, 0xec, 0x20, 0x48, 0x89, 0xcb, 0xe8, 0xd3, 0xff, 0xff, 0xff, 0x66, 0xc7, 0x43, 0x10, 0x01, 0x00, 0x48, 0x83, 0xc4, 0x20, 0x5b, 0xc3];
        derivedCtorCode.CopyTo(s.Image, 512 + 0x20);

        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Sample",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class BaseType { public BaseType() {} } public class DerivedType : BaseType { public bool First; public bool Second; public DerivedType() {} }")],
            [Core],
            Options);
        var derivedSymbol = compilation.GetTypeByMetadataName("DerivedType")!;
        var ctorSymbol = derivedSymbol.InstanceConstructors.Single();

        s.Read((binPe, meta) =>
        {
            var reg = Registrations.Find(binPe, meta);
            var rt = new RuntimeTypes(binPe, meta, reg);
            var contract = Slice.Extract(binPe, meta, reg, rt, "Sample.dll!0x06000002")[0];
            Assert.Equal(2, contract.Fields.Length);
            Assert.Equal(contract.Fields[0].Site, contract.Fields[1].Site);
            Assert.Null(ConstructorBody.Prove(contract, ctorSymbol, meta, rt));
            return 0;
        });

        // 2. Whole-struct `this` mutation in value-type instance methods must not FP
        const string structSource = """
            public struct PairStruct
            {
                public bool A;
                public bool B;
                public int N;
                public PairStruct(bool a, bool b, int n) { A = a; B = b; N = n; }
                public void ResetTo(int n) { this = new PairStruct { A = true, N = n }; }
                public void ClearAll() { this = default; }
                public void CopyFrom(PairStruct other) { this = other; }
                public void ResetViaCtor(int n) { this = new PairStruct(true, false, n); }
            }
            """;
        using var structPe = Compile(structSource, "Sample");
        var structNative = Body(1) with
        {
            Identity = new("Sample.dll", "PairStruct", 1, 0, null),
            Fields =
            [
                new(128, "this", "A", "System.Boolean", OpAccess.Write, "true") { DeclaringType = "PairStruct", Coalesced = true },
                new(128, "this", "B", "System.Boolean", OpAccess.Write, "false") { DeclaringType = "PairStruct", Coalesced = true },
            ]
        };
        Assert.Empty(FieldParity.Compare(structNative, 128, structPe, Token(structPe, "ResetTo")));
        Assert.Empty(FieldParity.Compare(structNative, 128, structPe, Token(structPe, "ClearAll")));
        Assert.Empty(FieldParity.Compare(structNative, 128, structPe, Token(structPe, "CopyFrom")));
        Assert.Empty(FieldParity.Compare(structNative, 128, structPe, Token(structPe, "ResetViaCtor")));

        // 3. ldflda -> ldfld -> callvirt/stfld must NOT falsely mark outer struct field as ReadWrite,
        //    while in-place Decimal..ctor MUST mark the Decimal field as ReadWrite.
        const string nestedSource = """
            public class SubNode { public int Value; public void Ping() {} }
            public struct Slot { public SubNode Node; }
            public class Holder
            {
                public Slot CurrentSlot;
                public decimal Amount;
                public void ReadAndPing() { CurrentSlot.Node.Ping(); }
                public void MutateNestedRefField() { CurrentSlot.Node.Value = 5; }
                public void SetAmount() { Amount = new decimal(5); }
            }
            """;
        using var nestedPe = Compile(nestedSource, "Sample");
        var slotWriteNative = Body(1) with
        {
            Identity = new("Sample.dll", "Holder", 1, 0, null),
            Fields = [new(128, "this", "CurrentSlot", "Slot", OpAccess.Write, null) { DeclaringType = "Holder" }]
        };
        var amountWriteNative = Body(2) with
        {
            Identity = new("Sample.dll", "Holder", 2, 0, null),
            Fields = [new(128, "this", "Amount", "System.Decimal", OpAccess.Write, null) { DeclaringType = "Holder" }]
        };
        Assert.Equal("FIELD_WRITE_MISSING", Assert.Single(FieldParity.Compare(slotWriteNative, 128, nestedPe, Token(nestedPe, "ReadAndPing"))).Code);
        Assert.Equal("FIELD_WRITE_MISSING", Assert.Single(FieldParity.Compare(slotWriteNative, 128, nestedPe, Token(nestedPe, "MutateNestedRefField"))).Code);
        Assert.Empty(FieldParity.Compare(amountWriteNative, 128, nestedPe, Token(nestedPe, "SetAmount")));
    }

    [CatalogTheory]
    [InlineData("FIELD_RMW_SIGN_MISMATCH")]
    public void CatchOppositeFieldReadModifyWriteDirections(string code)
    {
        const string source = """
            public class Counter
            {
                public int Value;
                public void AddDelta(int delta) { Value += delta; }
                public void SubDelta(int delta) { Value -= delta; }
                public void IncOne() { Value++; }
                public void DecOne() { Value--; }
                public void AddNegOne() { Value += -1; }
                public void SubNegOne() { Value -= -1; }
                public void Mixed(bool flag) { if (flag) Value++; else Value--; }
            }
            """;
        using var pe = Compile(source, "Sample");
        MethodContract NativeRmw(string direction) => Body(1) with
        {
            Identity = new("Sample.dll", "Counter", 1, 0, null),
            Fields = [new(128, "this", "Value", "System.Int32", OpAccess.ReadWrite, null) { DeclaringType = "Counter", RmwOp = direction }]
        };

        // (a) field += delta vs field -= delta caught.
        var deltaFinding = Assert.Single(FieldParity.Compare(NativeRmw("add"), 128, pe, Token(pe, "SubDelta")));
        Assert.Equal(code, deltaFinding.Code);
        Assert.Equal("HIGH", deltaFinding.Severity);
        Assert.Contains("+=", deltaFinding.Expected);
        Assert.Contains("-=", deltaFinding.Actual);

        // (b) field++ vs field-- caught.
        var incFinding = Assert.Single(FieldParity.Compare(NativeRmw("add"), 128, pe, Token(pe, "DecOne")));
        Assert.Equal(code, incFinding.Code);
        var decFinding = Assert.Single(FieldParity.Compare(NativeRmw("sub"), 128, pe, Token(pe, "IncOne")));
        Assert.Equal(code, decFinding.Code);

        // (c) Matching +=, + (-1) == - 1, - (-1) == + 1, and mixed directions never false-positive.
        Assert.Empty(FieldParity.Compare(NativeRmw("add"), 128, pe, Token(pe, "AddDelta")));
        Assert.Empty(FieldParity.Compare(NativeRmw("sub"), 128, pe, Token(pe, "SubDelta")));
        Assert.Empty(FieldParity.Compare(NativeRmw("sub"), 128, pe, Token(pe, "AddNegOne")));
        Assert.Empty(FieldParity.Compare(NativeRmw("add"), 128, pe, Token(pe, "SubNegOne")));
        Assert.Empty(FieldParity.Compare(NativeRmw("add"), 128, pe, Token(pe, "Mixed")));
    }

    [Fact]
    public void NormalizeRmwImmediatesNegationAndReceiverIdentity()
    {
        static Instruction Decode(params byte[] bytes) => Decoder.Create(64, bytes, 0x1000).Decode();

        // 1. 32-bit negative immediate on scalar field: add eax, -5 -> "sub"; add eax, -1 -> "-1"; add eax, int.MinValue -> null.
        var sf = new FrameValue("scalar field", "System.Int32", 0x1000, "this.Value");
        var fNeg5 = new CallFrame();
        fNeg5.Assign(Register.RAX, sf);
        fNeg5.Step(Decode(0x83, 0xC0, 0xFB), _ => null, null); // add eax, -5
        Assert.Equal(new FrameValue("field rmw", "sub", Origin: "this.Value"), fNeg5.Value(Register.RAX));

        var fNeg1 = new CallFrame();
        fNeg1.Assign(Register.RAX, sf);
        fNeg1.Step(Decode(0x83, 0xC0, 0xFF), _ => null, null); // add eax, -1
        Assert.Equal(new FrameValue("index offset", "-1", Origin: "this.Value"), fNeg1.Value(Register.RAX));

        var fMin = new CallFrame();
        fMin.Assign(Register.RAX, sf);
        fMin.Step(Decode(0x05, 0x00, 0x00, 0x00, 0x80), _ => null, null); // add eax, 0x80000000 (int.MinValue)
        Assert.Null(fMin.Value(Register.RAX));

        // 2. Negated operand abstention across 32-bit mov, 0 - reg, and non-self xorps.
        var fNegMov = new CallFrame();
        fNegMov.Step(Decode(0xF7, 0xDA), _ => null, null); // neg edx
        fNegMov.Step(Decode(0x89, 0xD6), _ => null, null); // mov esi, edx
        Assert.Equal("negated", fNegMov.Value(Register.RSI)?.Kind);
        fNegMov.Assign(Register.RAX, sf);
        fNegMov.Step(Decode(0x01, 0xF0), _ => null, null); // add eax, esi
        Assert.Null(fNegMov.Value(Register.RAX));

        var fZeroSub = new CallFrame();
        fZeroSub.Step(Decode(0x31, 0xC0), _ => null, null); // xor eax, eax
        fZeroSub.Step(Decode(0x29, 0xD0), _ => null, null); // sub eax, edx
        Assert.Equal("negated", fZeroSub.Value(Register.RAX)?.Kind);
        fZeroSub.Assign(Register.RCX, sf);
        fZeroSub.Step(Decode(0x01, 0xC1), _ => null, null); // add ecx, eax
        Assert.Null(fZeroSub.Value(Register.RCX));

        var fXorps = new CallFrame();
        fXorps.Step(Decode(0x0F, 0x57, 0xCA), _ => null, null); // xorps xmm1, xmm2
        Assert.Equal("negated", fXorps.Value(Register.XMM1)?.Kind);
        fXorps.Assign(Register.XMM0, new FrameValue("scalar field", "System.Single", 0x1000, "this.Timer"));
        fXorps.Step(Decode(0xF3, 0x0F, 0x58, 0xC1), _ => null, null); // addss xmm0, xmm1
        Assert.Null(fXorps.Value(Register.XMM0));

        // 3. Sub-int32 width normalization, CIL sub(...) abstention, and per-receiver RMW grouping.
        const string source = """
            using System;
            public class Account
            {
                public byte Alpha;
                public ushort Code;
                public int Balance;
                public Account GetTarget() => new Account();
                public void AddByte200() { Alpha += 200; }
                public void AddByte128() { Alpha += 128; }
                public void AddUShort40000() { Code += 40000; }
                public void SubDiff(int a, int b) { Balance -= (b - a); }
                public void TransferSwapped(Account other, int amount) { Balance += amount; other.Balance -= amount; }
                public void ClampOwnAndAddTarget(int amount)
                {
                    var dst = GetTarget();
                    dst.Balance += amount;
                    Balance = Math.Max(0, Balance - amount);
                }
            }
            """;
        using var pe = Compile(source, "Sample");

        // byte += 200 normalizes to "sub" (same as native add byte ptr [rcx+off], 200 -> (sbyte)200 = -56).
        var nativeByte200 = Body(1) with
        {
            Identity = new("Sample.dll", "Account", 1, 0, null),
            Fields = [new(128, "this", "Alpha", "System.Byte", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = Slice.NormalizeSignedDelta(200, 1, true) }]
        };
        Assert.Empty(FieldParity.Compare(nativeByte200, 128, pe, Token(pe, "AddByte200")));

        // byte += 128 abstains on both sides (sbyte.MinValue).
        var nativeByte128 = Body(2) with
        {
            Identity = new("Sample.dll", "Account", 2, 0, null),
            Fields = [new(128, "this", "Alpha", "System.Byte", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = "add" }]
        };
        Assert.Empty(FieldParity.Compare(nativeByte128, 128, pe, Token(pe, "AddByte128")));

        // ushort += 40000 normalizes to "sub" (same as native add word ptr [rcx+off], 40000 -> (short)40000 = -25536).
        var nativeUShort40000 = Body(3) with
        {
            Identity = new("Sample.dll", "Account", 3, 0, null),
            Fields = [new(128, "this", "Code", "System.UInt16", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = Slice.NormalizeSignedDelta(40000, 2, true) }]
        };
        Assert.Empty(FieldParity.Compare(nativeUShort40000, 128, pe, Token(pe, "AddUShort40000")));

        // Balance -= (b - a) abstains so equivalent Balance += (a - b) on native does not false-positive.
        var nativeAddDiff = Body(4) with
        {
            Identity = new("Sample.dll", "Account", 4, 0, null),
            Fields = [new(128, "this", "Balance", "System.Int32", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = "add" }]
        };
        Assert.Empty(FieldParity.Compare(nativeAddDiff, 128, pe, Token(pe, "SubDiff")));

        // Per-receiver grouping: distinct instances of Account do not conflate, and swapped this/arg0 are both caught.
        var nativeTransfer = Body(5) with
        {
            Identity = new("Sample.dll", "Account", 5, 0, null),
            Fields =
            [
                new(128, "this", "Balance", "System.Int32", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = "sub" },
                new(136, "arg0", "Balance", "System.Int32", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = "add" }
            ]
        };
        var transferFindings = FieldParity.Compare(nativeTransfer, 128, pe, Token(pe, "TransferSwapped"));
        Assert.Equal(2, transferFindings.Length);
        Assert.All(transferFindings, f => Assert.Equal("FIELD_RMW_SIGN_MISMATCH", f.Code));

        var nativeClamp = Body(6) with
        {
            Identity = new("Sample.dll", "Account", 6, 0, null),
            Fields =
            [
                new(128, "result:10", "Balance", "System.Int32", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = "add" },
                new(136, "this", "Balance", "System.Int32", OpAccess.ReadWrite, null) { DeclaringType = "Account", RmwOp = "sub" }
            ]
        };
        Assert.Empty(FieldParity.Compare(nativeClamp, 128, pe, Token(pe, "ClampOwnAndAddTarget")));
    }
}
