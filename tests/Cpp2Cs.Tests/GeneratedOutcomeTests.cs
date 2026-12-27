using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class GeneratedOutcomeTests
{
    [Fact]
    public void CountInlinedLocalFunctionOnceAndKeepItsOwnerOpen()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Small.Create(root, "public static int Read() { return Local(); static int Local() => 1; }");
            var s = new BinarySample();
            using var original = new PEReader(File.OpenRead(Path.Combine(root,"dummy","Sample.dll")));
            var reader = original.GetMetadataReader();
            var handles = reader.MethodDefinitions.ToArray();
            Assert.Equal(2,handles.Length);
            s.Set(19,84,0x02000002); s.Set(19,64,2);
            s.Tables[5].AddRange(s.Tables[5].ToArray()); s.Data(272,8 << 16);
            s.Word(48,2); s.Pointer(56,640);
            foreach (var (n, handle) in handles.Index())
            {
                var method = reader.GetMethodDefinition(handle);
                s.Set(5,n*32,s.Name(reader.GetString(method.Name))); s.Set(5,n*32 + 20,MetadataTokens.GetToken(handle));
                s.Set(5,n*32 + 24,(int)method.Attributes);
                s.Word(640 + n*8,BinarySample.Base + 4096 + (uint)n*16);
                new byte[] { 0xb8, 1, 0, 0, 0, 0xc3 }.CopyTo(s.Image,512 + n*16);
            }
            s.Files((binary,metadata) =>
            {
                string workspace = Path.Combine(root,"work");
                Assert.Equal(2,Program.Main(["lift","--method",Small.Key,"--binary",binary,"--metadata",metadata,"--reference",Path.Combine(root,"refs"),"--dummy",Path.Combine(root,"dummy"),"--out",workspace]));
                var report = Reports.Load<Report>(Path.Combine(workspace,"needs-review.json"));
                Assert.Equal(Small.Key, report.Scope);
                Assert.Equal(2,Program.Main(["verify","--method",Small.Key,"--binary",binary,"--metadata",metadata,"--reference",Path.Combine(root,"refs"),"--dummy",Path.Combine(root,"dummy"),"--out",workspace]));
                Assert.Equal(2,report.Checked); Assert.Equal(0,report.Passed);
                Assert.Equal(2, report.Items.Length);
                foreach (var item in report.Items)
                    Assert.Contains("Pair the regenerated body with " + report.Items.Single(r => r.Method != item.Method).Method + ".",item.Unresolved);
                var script = new ModelRepairTests.Script(messages => messages[1].Text.Contains("generated child", StringComparison.Ordinal) ? "{ return 1; }" : throw new InvalidOperationException());
                Assert.Equal(2, Program.Execute(["lift", "--tier", "2", "--chat-client", "script", "--model", "test", "--method", Small.Key, "--binary", binary, "--metadata", metadata, "--reference", Path.Combine(root, "refs"), "--dummy", Path.Combine(root, "dummy"), "--out", workspace], _ => new(script, "family")));
                Assert.Equal(2, script.Calls);
                Assert.Equal(2, Reports.Load<Report>(Path.Combine(workspace, "needs-review.json")).Items.Single(i => i.Method == Small.Key).Attempts);
                return 0;
            });
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public void VerifyMatchesDriftedCoroutineStateMachineAndSkipsOverloads()
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string refs = Path.Combine(root, "refs");
            string dummy = Path.Combine(root, "dummy");
            string candidateDir = Path.Combine(root, "candidate");
            Directory.CreateDirectory(refs);
            Directory.CreateDirectory(dummy);
            Directory.CreateDirectory(candidateDir);

            string[] paths = [typeof(object).Assembly.Location, Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll")];
            foreach (string path in paths) File.Copy(path, Path.Combine(refs, Path.GetFileName(path)), true);
            var metadataRefs = paths.Select(p => MetadataReference.CreateFromFile(p)).ToArray();

            void Emit(string source, string outputPath)
            {
                var compilation = CSharpCompilation.Create(
                    "Sample",
                    [CSharpSyntaxTree.ParseText(source)],
                    metadataRefs,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
                var result = compilation.Emit(outputPath);
                Assert.True(result.Success, string.Join('\n', result.Diagnostics));
            }

            // Original has Runner+<Run>d__0, plus overloaded <Step>d__1 and <Step>d__2.
            const string originalSource = """
                using System.Collections;
                public class Runner
                {
                    public static IEnumerator Run() { yield break; }
                    public static IEnumerator Step(int a) { yield break; }
                    public static IEnumerator Step(string b) { yield break; }
                }
                """;
            // Candidate shifts declaration indices so Run becomes <Run>d__3, Step overloads become <Step>d__4 and <Step>d__5,
            // RunGeneric<U> becomes <RunGeneric>d__6`1, and GenericRunner<T>.Run becomes <Run>d__1.
            const string candidateSource = """
                using System.Collections;
                using System.Collections.Generic;
                public class Runner
                {
                    public static void Extra1() { }
                    public static void Extra2() { }
                    public static void Extra3() { }
                    public static IEnumerator Run() { yield break; }
                    public static IEnumerator Step(int a) { yield break; }
                    public static IEnumerator Step(string b) { yield break; }
                    public static IEnumerator<U> RunGeneric<U>(U item) { yield return item; }
                }
                public class GenericRunner<T>
                {
                    public static void Extra1() { }
                    public static IEnumerator<T> Run(T item) { yield return item; }
                }
                """;

            string dummyDll = Path.Combine(dummy, "Sample.dll");
            string candidateDll = Path.Combine(candidateDir, "Sample.dll");
            Emit(originalSource, dummyDll);
            Emit(candidateSource, candidateDll);

            // Unit check: ResolveStateMachineAliases pairs unambiguous <Run>d__0 -> <Run>d__3, generic <RunGeneric>d__0`1 -> <RunGeneric>d__6`1,
            // and GenericRunner`1+<Run>d__0 -> GenericRunner`1+<Run>d__1 using exact CLR metadata names, while skipping overloaded <Step>d__1/<Step>d__2.
            var candidateRef = MetadataReference.CreateFromFile(candidateDll);
            var readerCompilation = CSharpCompilation.Create("Reader", references: [.. metadataRefs, candidateRef]);
            var candidateAssembly = (IAssemblySymbol)readerCompilation.GetAssemblyOrModuleSymbol(candidateRef)!;
            Dictionary<string, string> aliases = new(StringComparer.Ordinal);
            var resolved = GeneratedAliases.ResolveStateMachineAliases(
                ["Runner", "Runner+<Run>d__0", "Runner+<Step>d__1", "Runner+<Step>d__2", "Runner+<RunGeneric>d__0`1", "GenericRunner`1", "GenericRunner`1+<Run>d__0"],
                candidateAssembly,
                aliases);
            Assert.Equal("Runner+<Run>d__3", aliases["Runner+<Run>d__0"]);
            Assert.Equal("Runner+<RunGeneric>d__6`1", aliases["Runner+<RunGeneric>d__0`1"]);
            Assert.Equal("GenericRunner`1+<Run>d__1", aliases["GenericRunner`1+<Run>d__0"]);
            Assert.NotNull(candidateAssembly.GetTypeByMetadataName(aliases["Runner+<RunGeneric>d__0`1"]));
            Assert.NotNull(candidateAssembly.GetTypeByMetadataName(aliases["GenericRunner`1+<Run>d__0"]));
            Assert.Equal(3, resolved.Count);
            Assert.DoesNotContain("Runner+<Step>d__1", aliases.Keys);
            Assert.DoesNotContain("Runner+<Step>d__2", aliases.Keys);

            // AlignTypes rewrites state-machine calls without prefix-matching generic arity suffixes.
            var unalignedContract = new MethodContract("Sample.dll!0x06000010", "Sample.dll!Runner+<Run>d__12::MoveNext()->System.Boolean", 0, new("Sample.dll", "Runner+<Run>d__12", 0x06000010, 0, null))
            {
                Calls =
                [
                    new(0x10, ["Sample.dll!Runner+<Run>d__12::<>m__Finally1()->System.Void"]),
                    new(0x20, ["Sample.dll!Runner+<Run>d__12`1::MoveNext()->System.Boolean"])
                ]
            };
            var alignedContract = FamilyComparison.AlignTypes(unalignedContract, new Dictionary<string, string>(StringComparer.Ordinal) { ["Runner+<Run>d__12"] = "Runner+<Run>d__15" });
            Assert.Equal("Sample.dll!Runner+<Run>d__15::<>m__Finally1()->System.Void", alignedContract.Calls[0].Candidates[0]);
            Assert.Equal("Sample.dll!Runner+<Run>d__12`1::MoveNext()->System.Boolean", alignedContract.Calls[1].Candidates[0]);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("Runner")]
    [InlineData("GenericRunner`1")]
    public void VerifyRenumberedStateMachineUsesMetadataNamesForSiblingsAndFindings(string runnerName)
    {
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string refs = Directory.CreateDirectory(Path.Combine(root, "refs")).FullName;
            foreach (string path in new[] { typeof(object).Assembly.Location, Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "System.Runtime.dll") })
                File.Copy(path, Path.Combine(refs, Path.GetFileName(path)));

            void EmitStateMachineAssembly(string outputPath, string nestedName, bool returnValue)
            {
                var ab = new PersistedAssemblyBuilder(new AssemblyName("Sample"), typeof(object).Assembly);
                var mod = ab.DefineDynamicModule("Sample.dll");
                var runner = mod.DefineType(runnerName, TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var state = runner.DefineNestedType(nestedName, TypeAttributes.NestedPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
                if (runnerName.EndsWith("`1", StringComparison.Ordinal))
                {
                    runner.DefineGenericParameters("T");
                    state.DefineGenericParameters("T");
                    var run = runner.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
                    run.GetILGenerator().Emit(OpCodes.Ret);
                    var attribute = typeof(System.Runtime.CompilerServices.IteratorStateMachineAttribute).GetConstructor([typeof(Type)])!;
                    run.SetCustomAttribute(new CustomAttributeBuilder(attribute, [state]));
                    var dispose = state.DefineMethod("Dispose", MethodAttributes.Public | MethodAttributes.Static, typeof(void), Type.EmptyTypes);
                    dispose.GetILGenerator().Emit(OpCodes.Ret);
                }
                var moveNext = state.DefineMethod("MoveNext", MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, typeof(bool), Type.EmptyTypes);
                var il = moveNext.GetILGenerator();
                il.Emit(returnValue ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ret);
                state.CreateType();
                runner.CreateType();
                ab.Save(outputPath);
            }

            string smallDummyDir = Path.Combine(root, "small-dummy");
            string driftedCandidateDir = Path.Combine(root, "drifted-candidate");
            Directory.CreateDirectory(smallDummyDir);
            Directory.CreateDirectory(driftedCandidateDir);
            EmitStateMachineAssembly(Path.Combine(smallDummyDir, "Sample.dll"), "<Run>d__12", true);
            EmitStateMachineAssembly(Path.Combine(driftedCandidateDir, "Sample.dll"), "<Run>d__15", false);

            using var smallPe = new PEReader(File.OpenRead(Path.Combine(smallDummyDir, "Sample.dll")));
            var smr = smallPe.GetMetadataReader();
            var sRunner = smr.TypeDefinitions.Single(h => smr.GetString(smr.GetTypeDefinition(h).Name) == runnerName);
            var sState = smr.TypeDefinitions.Single(h => smr.GetString(smr.GetTypeDefinition(h).Name) == "<Run>d__12");
            var sMoveNext = smr.GetTypeDefinition(sState).GetMethods().Single(h => smr.GetString(smr.GetMethodDefinition(h).Name) == "MoveNext");
            string sMoveNextKey = $"Sample.dll!0x{MetadataTokens.GetToken(sMoveNext):X8}";

            var s = new BinarySample();
            s.Set(19, 0, s.Name(runnerName));
            s.Set(19, 28, (int)smr.GetTypeDefinition(sRunner).Attributes);
            s.Set(19, 36, 0);
            s.Tables[19][64] = (byte)smr.GetTypeDefinition(sRunner).GetMethods().Count;
            s.Set(19, 84, MetadataTokens.GetToken(sRunner));

            byte[] stateRow = new byte[88];
            s.Tables[19].AddRange(stateRow);
            s.Set(19, 88, s.Name("<Run>d__12"));
            s.Set(19, 88 + 4, s.Name(""));
            s.Set(19, 88 + 8, 5);
            s.Set(19, 88 + 12, 0); // Declaring = type 0 (Runner)
            s.Set(19, 88 + 16, 2);
            s.Set(19, 88 + 20, -1);
            s.Set(19, 88 + 24, -1);
            if (smr.GetTypeDefinition(sRunner).GetGenericParameters().Count == 1)
            {
                s.Set(19, 24, 0);
                s.Set(19, 88 + 24, 1);
                s.Tables[14].AddRange(BinarySample.Words(0, 1, 0, 0, 1, 1, 0, 1));
                s.Tables[12].AddRange(BinarySample.Words(0, s.Name("T"), 65535, 0, 1, s.Name("T"), 65535, 0));
            }
            s.Set(19, 88 + 28, (int)smr.GetTypeDefinition(sState).Attributes);
            s.Set(19, 88 + 36, smr.GetTypeDefinition(sRunner).GetMethods().Count);
            s.Tables[19][88 + 64] = (byte)smr.GetTypeDefinition(sState).GetMethods().Count;
            s.Set(19, 88 + 84, MetadataTokens.GetToken(sState));
            s.Set(20, 12, 2);

            // Types table: 0=264(Runner), 1=368, 2=384(object), 3=1904(bool), 4=1952(void), 5=1984(<Run>d__12)
            s.Word(176, 6); s.Pointer(184, 1840);
            foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1952, 1984 }.Index()) s.Pointer(1840 + 8 * n, off);
            s.Data(1904, 0, 0, 2 << 16);        // System.Boolean
            s.Data(1952, 0, 0, 1 << 16);        // System.Void
            s.Data(1984, 1, 0, 0x12 << 16);     // CLASS type index 1 (<Run>d__12)

            s.Word(208, 2); s.Pointer(216, 2016);
            s.Pointer(2016, 2032);
            s.Word(224, 2); s.Pointer(232, 2048);
            s.Pointer(2048, 2064); s.Pointer(2056, 2080);

            s.Tables[5].Clear();
            s.Word(48, (ulong)smr.MethodDefinitions.Count);
            s.Pointer(56, 2100);
            foreach (var (index, handle) in smr.MethodDefinitions.Index())
            {
                var method = smr.GetMethodDefinition(handle);
                s.Tables[5].AddRange(BinarySample.Words(s.Name(smr.GetString(method.Name)), method.GetDeclaringType() == sRunner ? 0 : 1,
                    handle == sMoveNext ? 3 : 4, -1, -1, MetadataTokens.GetToken(handle), (int)method.Attributes, 65535));
                s.Word(2100 + index * 8, BinarySample.Base + 0x1000 + (uint)index * 16);
                byte[] body = handle == sMoveNext ? [0xb8, 1, 0, 0, 0, 0xc3] : [0xc3];
                body.CopyTo(s.Image, 512 + index * 16);
            }

            s.Files((bin2, meta2) =>
            {
                string workspace = Path.Combine(root, "work");
                int exit = Program.Main(["verify", "--method", Small.Key, "--binary", bin2, "--metadata", meta2, "--reference", refs, "--dummy", smallDummyDir, "--assemblies", driftedCandidateDir, "--out", workspace]);
                Assert.Equal(2, exit);
                var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
                var item = Assert.Single(report.Items, i => i.Method == sMoveNextKey);
                var finding = Assert.Single(item.Findings, f => f.Code == "BOOL_RETURN_MISMATCH");
                Assert.Equal(smr.MethodDefinitions.Count, report.Checked);
                Assert.DoesNotContain(report.Items.SelectMany(i => i.Unresolved), u => u.StartsWith("Pair the regenerated body"));
                Assert.StartsWith($"{runnerName}+<Run>d__12::MoveNext():", finding.Expected);
                Assert.StartsWith($"{runnerName}+<Run>d__15::MoveNext():", finding.Actual);
                return 0;
            });
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void LambdaAndDisplayClassAliasMatching()
    {
        string root = Path.Combine(Path.GetTempPath(), "cpp2cs-lambda-alias-" + Guid.NewGuid().ToString("N"));
        string refs = Path.Combine(root, "refs");
        Directory.CreateDirectory(refs);
        try
        {
            string[] refPaths = [typeof(object).Assembly.Location, typeof(System.Runtime.AssemblyTargetedPatchBandAttribute).Assembly.Location];
            foreach (string path in refPaths.Distinct())
                File.Copy(path, Path.Combine(refs, Path.GetFileName(path)), overwrite: true);
            var metadataRefs = Directory.GetFiles(refs, "*.dll").Select(p => MetadataReference.CreateFromFile(p)).ToArray();

            // Helper to emit a synthetic assembly with Runner + nested <>c or <>c__DisplayClass* types.
            static void EmitLambdaAssembly(string outputPath, string nestedTypeName, (string Name, bool ReturnValue)[] methods)
            {
                var ab = new PersistedAssemblyBuilder(new AssemblyName("Sample"), typeof(object).Assembly);
                var mod = ab.DefineDynamicModule("Sample.dll");
                var runner = mod.DefineType("Runner", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var nested = runner.DefineNestedType(nestedTypeName, TypeAttributes.NestedPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
                foreach (var (name, returnValue) in methods)
                {
                    var m = nested.DefineMethod(name, MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, typeof(bool), Type.EmptyTypes);
                    var il = m.GetILGenerator();
                    il.Emit(returnValue ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                    il.Emit(OpCodes.Ret);
                }
                nested.CreateType();
                runner.CreateType();
                ab.Save(outputPath);
            }

            // Unit check: ResolveDisplayClassAliases + ResolveLambdaMethodAliases + multi-lambda non-mispairing.
            string origUnitDll = Path.Combine(root, "orig-unit.dll");
            string candUnitDll = Path.Combine(root, "cand-unit.dll");
            EmitLambdaAssembly(origUnitDll, "<>c", [("<Run>b__12_0", true), ("<Multi>b__1_0", true), ("<Multi>b__1_1", false)]);
            EmitLambdaAssembly(candUnitDll, "<>c", [("<Run>b__19_0", false), ("<Multi>b__5_0", false), ("<Multi>b__5_1", true)]);

            var origRef = MetadataReference.CreateFromFile(origUnitDll);
            var candRef = MetadataReference.CreateFromFile(candUnitDll);
            var origComp = CSharpCompilation.Create("OrigReader", references: [.. metadataRefs, origRef]);
            var candComp = CSharpCompilation.Create("CandReader", references: [.. metadataRefs, candRef]);
            var origAsm = (IAssemblySymbol)origComp.GetAssemblyOrModuleSymbol(origRef)!;
            var candAsm = (IAssemblySymbol)candComp.GetAssemblyOrModuleSymbol(candRef)!;

            var origNested = origAsm.GetTypeByMetadataName("Runner+<>c")!;
            var boolSig = new MethodSignature("Sample.dll!Runner+<>c::M", [], "System.Boolean", []);
            var nativeMethods = origNested.GetMembers().OfType<IMethodSymbol>()
                .Select((m, idx) => (idx, "Runner+<>c", m, boolSig))
                .ToArray();

            var lambdaAliases = GeneratedAliases.ResolveLambdaMethodAliases(nativeMethods, candAsm, new Dictionary<string, string>(StringComparer.Ordinal));
            var matchedEntry = Assert.Single(lambdaAliases);
            Assert.Equal("<Run>b__12_0", nativeMethods[matchedEntry.Key].m.Name);
            Assert.Equal("<Run>b__19_0", matchedEntry.Value.MetadataName);

            // Methods with 2+ lambdas (<Multi>b__1_0, <Multi>b__1_1) must NOT mispair.
            Assert.DoesNotContain(lambdaAliases.Values, m => m.MetadataName.StartsWith("<Multi>b__", StringComparison.Ordinal));

            // Multi-lambda display classes (<Run>b__0 and <Run>b__1) must NOT be matched by ResolveDisplayClassAliases.
            string multiDcCandDll = Path.Combine(root, "multi-dc-cand.dll");
            EmitLambdaAssembly(multiDcCandDll, "<>c__DisplayClass20_0", [("<Run>b__0", true), ("<Run>b__1", false)]);
            var multiDcRef = MetadataReference.CreateFromFile(multiDcCandDll);
            var multiDcComp = CSharpCompilation.Create("MultiDcReader", references: [.. metadataRefs, multiDcRef]);
            var multiDcAsm = (IAssemblySymbol)multiDcComp.GetAssemblyOrModuleSymbol(multiDcRef)!;
            Dictionary<string, string> multiDcAliases = new(StringComparer.Ordinal);
            var resolvedMultiDc = GeneratedAliases.ResolveDisplayClassAliases(
                [("Runner", Array.Empty<string>()), ("Runner+<>c__DisplayClass12_0", new[] { "<Run>b__0", "<Run>b__1" })],
                multiDcAsm,
                multiDcAliases);
            Assert.Empty(resolvedMultiDc);
            Assert.Empty(multiDcAliases);

            // AlignMembers + AlignTypes check for display classes, drifted lambdas, generic containers, and generic lambda methods.
            var unaligned = new MethodContract("Sample.dll!0x06000010", "Sample.dll!Runner::Run()->System.Void", 0, new("Sample.dll", "Runner", 0x06000010, 0, null))
            {
                Delegates =
                [
                    new(0x10, "System.Func`1", null, "Sample.dll!Runner+<>c::<Run>b__12_0()->System.Boolean"),
                    new(0x20, "System.Func`1", null, "Sample.dll!Runner+<>c__DisplayClass12_0::<Run>b__0()->System.Boolean"),
                    new(0x30, "System.Func`1", null, "Sample.dll!GenericRunner`1+<>c<System.Int32>::<Run>b__12_0<System.String>(System.String)->System.Boolean")
                ]
            };
            var alignedMembers = FamilyComparison.AlignMembers(unaligned, new Dictionary<(string Owner, string Method), (string Owner, string Method)>
            {
                [("Sample.dll!Runner+<>c", "<Run>b__12_0")] = ("Sample.dll!Runner+<>c", "<Run>b__19_0"),
                [("Sample.dll!GenericRunner`1+<>c", "<Run>b__12_0")] = ("Sample.dll!GenericRunner`1+<>c", "<Run>b__21_0")
            });
            var alignedBoth = FamilyComparison.AlignTypes(alignedMembers, new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Runner+<>c__DisplayClass12_0"] = "Runner+<>c__DisplayClass20_0"
            });
            Assert.Equal("Sample.dll!Runner+<>c::<Run>b__19_0()->System.Boolean", alignedBoth.Delegates[0].Method);
            Assert.Equal("Sample.dll!Runner+<>c__DisplayClass20_0::<Run>b__0()->System.Boolean", alignedBoth.Delegates[1].Method);
            Assert.Equal("Sample.dll!GenericRunner`1+<>c<System.Int32>::<Run>b__21_0<System.String>(System.String)->System.Boolean", alignedBoth.Delegates[2].Method);

            // End-to-end verify check helper: verifies a single bool-returning lambda on nestedTypeName
            // where native returns true (1) and drifted candidate returns false (0) -> catches BOOL_RETURN_MISMATCH.
            void VerifyDriftedCase(string tag, string origNestedName, string origMethodName, string candNestedName, string candMethodName)
            {
                string dummyDir = Path.Combine(root, $"dummy-{tag}");
                string candDir = Path.Combine(root, $"cand-{tag}");
                Directory.CreateDirectory(dummyDir);
                Directory.CreateDirectory(candDir);
                EmitLambdaAssembly(Path.Combine(dummyDir, "Sample.dll"), origNestedName, [(origMethodName, true)]);
                EmitLambdaAssembly(Path.Combine(candDir, "Sample.dll"), candNestedName, [(candMethodName, false)]);

                using var smallPe = new PEReader(File.OpenRead(Path.Combine(dummyDir, "Sample.dll")));
                var smr = smallPe.GetMetadataReader();
                var sRunner = smr.TypeDefinitions.Single(h => smr.GetString(smr.GetTypeDefinition(h).Name) == "Runner");
                var sNested = smr.TypeDefinitions.Single(h => smr.GetString(smr.GetTypeDefinition(h).Name) == origNestedName);
                var sLambda = smr.GetTypeDefinition(sNested).GetMethods().Single(h => smr.GetString(smr.GetMethodDefinition(h).Name) == origMethodName);
                var lambdaDef = smr.GetMethodDefinition(sLambda);
                string lambdaKey = $"Sample.dll!0x{MetadataTokens.GetToken(sLambda):X8}";

                var s = new BinarySample();
                s.Set(19, 0, s.Name("Runner"));
                s.Set(19, 28, (int)smr.GetTypeDefinition(sRunner).Attributes);
                s.Set(19, 36, 0);
                s.Tables[19][64] = 0;
                s.Set(19, 84, MetadataTokens.GetToken(sRunner));

                byte[] nestedRow = new byte[88];
                s.Tables[19].AddRange(nestedRow);
                s.Set(19, 88, s.Name(origNestedName));
                s.Set(19, 88 + 4, s.Name(""));
                s.Set(19, 88 + 8, 5);
                s.Set(19, 88 + 12, 0);
                s.Set(19, 88 + 16, 2);
                s.Set(19, 88 + 20, -1);
                s.Set(19, 88 + 24, -1);
                s.Set(19, 88 + 28, (int)smr.GetTypeDefinition(sNested).Attributes);
                s.Set(19, 88 + 36, 0);
                s.Tables[19][88 + 64] = 1;
                s.Set(19, 88 + 84, MetadataTokens.GetToken(sNested));
                s.Set(20, 12, 2);

                s.Word(176, 6); s.Pointer(184, 1840);
                foreach (var (n, off) in new[] { 264, 368, 384, 1904, 1952, 1984 }.Index()) s.Pointer(1840 + 8 * n, off);
                s.Data(1904, 0, 0, 2 << 16);
                s.Data(1952, 0, 0, 1 << 16);
                s.Data(1984, 1, 0, 0x12 << 16);

                s.Word(208, 2); s.Pointer(216, 2016);
                s.Pointer(2016, 2032);
                s.Word(224, 2); s.Pointer(232, 2048);
                s.Pointer(2048, 2064); s.Pointer(2056, 2080);

                s.Tables[5].Clear();
                s.Tables[5].AddRange(BinarySample.Words(
                    s.Name(origMethodName),
                    1,
                    3,
                    -1,
                    -1,
                    MetadataTokens.GetToken(sLambda),
                    (int)lambdaDef.Attributes,
                    65535));
                int methodSlot = (MetadataTokens.GetToken(sLambda) & 0xffffff) - 1;
                s.Word(48, (ulong)(methodSlot + 1)); s.Pointer(56, 2100);
                for (int k = 0; k <= methodSlot; k++) s.Word(2100 + k * 8, BinarySample.Base + 0x1000);
                new byte[] { 0xb8, 0x01, 0x00, 0x00, 0x00, 0xc3 }.CopyTo(s.Image, 512);

                s.Files((bin2, meta2) =>
                {
                    string workspace = Path.Combine(root, $"work-{tag}");
                    int exit = Program.Main(["verify", "--method", lambdaKey, "--binary", bin2, "--metadata", meta2, "--reference", refs, "--dummy", dummyDir, "--assemblies", candDir, "--out", workspace]);
                    Assert.Equal(2, exit);
                    var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
                    var item = Assert.Single(report.Items, i => i.Method == lambdaKey);
                    Assert.Contains(item.Findings, f => f.Code == "BOOL_RETURN_MISMATCH");
                    return 0;
                });
            }

            // (a) Drifted <>c::<Run>b__12_0 vs <>c::<Run>b__19_0
            VerifyDriftedCase("c-lambda", "<>c", "<Run>b__12_0", "<>c", "<Run>b__19_0");
            // (b) Drifted <>c__DisplayClass12_0::<Run>b__0 vs <>c__DisplayClass20_0::<Run>b__0
            VerifyDriftedCase("displayclass", "<>c__DisplayClass12_0", "<Run>b__0", "<>c__DisplayClass20_0", "<Run>b__0");
        }
        finally { Directory.Delete(root, true); }
    }
}
