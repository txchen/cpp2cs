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
            var resolved = AssemblyRecovery.ResolveStateMachineAliases(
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

            // End-to-end verify check: original has Runner+<Run>d__12::MoveNext returning true (1),
            // while candidate has drifted Runner+<Run>d__15::MoveNext returning false (0).
            void EmitStateMachineAssembly(string outputPath, string nestedName, bool returnValue)
            {
                var ab = new PersistedAssemblyBuilder(new AssemblyName("Sample"), typeof(object).Assembly);
                var mod = ab.DefineDynamicModule("Sample.dll");
                var runner = mod.DefineType("Runner", TypeAttributes.Public | TypeAttributes.Class | TypeAttributes.Abstract | TypeAttributes.Sealed);
                var state = runner.DefineNestedType(nestedName, TypeAttributes.NestedPublic | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.Class);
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
            var sRunner = smr.TypeDefinitions.Single(h => smr.GetString(smr.GetTypeDefinition(h).Name) == "Runner");
            var sState = smr.TypeDefinitions.Single(h => smr.GetString(smr.GetTypeDefinition(h).Name) == "<Run>d__12");
            var sMoveNext = smr.GetTypeDefinition(sState).GetMethods().Single(h => smr.GetString(smr.GetMethodDefinition(h).Name) == "MoveNext");
            var moveNextDef = smr.GetMethodDefinition(sMoveNext);
            string sMoveNextKey = $"Sample.dll!0x{MetadataTokens.GetToken(sMoveNext):X8}";

            var s = new BinarySample();
            // Type 0: Runner (0 methods)
            s.Set(19, 0, s.Name("Runner"));
            s.Set(19, 28, (int)smr.GetTypeDefinition(sRunner).Attributes);
            s.Set(19, 36, 0);
            s.Tables[19][64] = 0;
            s.Set(19, 84, MetadataTokens.GetToken(sRunner));

            // Type 1: <Run>d__12 nested in Type 0 (1 method: MoveNext)
            byte[] stateRow = new byte[88];
            s.Tables[19].AddRange(stateRow);
            s.Set(19, 88, s.Name("<Run>d__12"));
            s.Set(19, 88 + 4, s.Name(""));
            s.Set(19, 88 + 8, 5);
            s.Set(19, 88 + 12, 0); // Declaring = type 0 (Runner)
            s.Set(19, 88 + 16, 2);
            s.Set(19, 88 + 20, -1);
            s.Set(19, 88 + 24, -1);
            s.Set(19, 88 + 28, (int)smr.GetTypeDefinition(sState).Attributes);
            s.Set(19, 88 + 36, 0);
            s.Tables[19][88 + 64] = 1;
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

            // Method 0 on Type 1: bool MoveNext() -> mov eax, 1; ret
            s.Tables[5].Clear();
            s.Tables[5].AddRange(BinarySample.Words(
                s.Name("MoveNext"),
                1,
                3,
                -1,
                -1,
                MetadataTokens.GetToken(sMoveNext),
                (int)moveNextDef.Attributes,
                65535));
            int methodSlot = (MetadataTokens.GetToken(sMoveNext) & 0xffffff) - 1;
            s.Word(48, (ulong)(methodSlot + 1)); s.Pointer(56, 2100);
            for (int k = 0; k <= methodSlot; k++) s.Word(2100 + k * 8, BinarySample.Base + 0x1000);
            new byte[] { 0xb8, 0x01, 0x00, 0x00, 0x00, 0xc3 }.CopyTo(s.Image, 512);

            s.Files((bin2, meta2) =>
            {
                string workspace = Path.Combine(root, "work");
                int exit = Program.Main(["verify", "--method", sMoveNextKey, "--binary", bin2, "--metadata", meta2, "--reference", refs, "--dummy", smallDummyDir, "--assemblies", driftedCandidateDir, "--out", workspace]);
                Assert.Equal(2, exit);
                var report = Reports.Load<Report>(Path.Combine(workspace, "needs-review.json"));
                var item = Assert.Single(report.Items, i => i.Method == sMoveNextKey);
                Assert.Contains(item.Findings, f => f.Code == "BOOL_RETURN_MISMATCH");
                return 0;
            });
        }
        finally { Directory.Delete(root, true); }
    }
}
