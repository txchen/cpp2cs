using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class DeclarationTests
{
    [CatalogTheory]
    [InlineData("META_ENUM_VALUE", "META_FIELD_TYPE", "META_SERIALIZABLE", "META_SERIALIZE_FIELD", "META_FORMERLY_SERIALIZED")]
    public void ReportLostSerializedFieldAndChangedEnumValue(params string[] codes)
    {
        string attributes = "namespace UnityEngine { public class SerializeField : System.Attribute {} public class SerializeReference : System.Attribute {} } namespace UnityEngine.Serialization { public class FormerlySerializedAsAttribute(string name) : System.Attribute {} }";
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        IAssemblySymbol Build(string declarations) => CSharpCompilation.Create("Types", [CSharpSyntaxTree.ParseText(attributes + declarations)], [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Assembly;
        var before = Build("[System.Serializable] public class Record { [UnityEngine.SerializeField, UnityEngine.Serialization.FormerlySerializedAs(\"old\")] private int count; [UnityEngine.SerializeReference] private object child; } public enum Kind { End = -1 }");
        var after = Build("public class Record { private float count; private object child; } public enum Kind { End = 0 }");
        var fields = TypeParity.Compare("Types.dll!0x02000004", before.GetTypeByMetadataName("Record")!, after.GetTypeByMetadataName("Record")!);
        Assert.Equal([codes[2], codes[1], codes[3], codes[4], codes[3]], fields.Select(f => f.Code));
        Assert.Equal("LOW", fields.Single(f => f.Code == codes[4]).Severity);
        var values = TypeParity.Compare("Types.dll!0x02000005", before.GetTypeByMetadataName("Kind")!, after.GetTypeByMetadataName("Kind")!);
        Assert.Equal(codes[0], Assert.Single(values).Code);
    }

    [CatalogTheory]
    [InlineData("META_ODIN_SERIALIZE")]
    public void ReportLostOdinSerializeAttributeOnFieldsAndProperties(string code)
    {
        string attributes = "namespace Sirenix.Serialization { [System.AttributeUsage(System.AttributeTargets.Field | System.AttributeTargets.Property)] public class OdinSerializeAttribute : System.Attribute {} }";
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        IAssemblySymbol Build(string declarations) => CSharpCompilation.Create("Types", [CSharpSyntaxTree.ParseText(attributes + declarations)], [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Assembly;
        var native = Build("public class Config { [Sirenix.Serialization.OdinSerialize] private object payload; [Sirenix.Serialization.OdinSerialize] public object Table { get; set; } [field: Sirenix.Serialization.OdinSerialize] public object Entry { get; set; } private int plain; public int Count { get; set; } }");
        var missing = Build("public class Config { private object payload; public object Table { get; set; } public object Entry { get; set; } private int plain; public int Count { get; set; } }");
        var present = Build("public class Config { [Sirenix.Serialization.OdinSerialize] private object payload; [Sirenix.Serialization.OdinSerialize] public object Table { get; set; } [field: Sirenix.Serialization.OdinSerialize] public object Entry { get; set; } private int plain; public int Count { get; set; } }");
        var plainNative = Build("public class Plain { private object payload; public object Table { get; set; } }");
        var plainCandidate = Build("public class Plain { private object payload; public object Table { get; set; } }");

        var findings = TypeParity.Compare("Types.dll!0x02000003", native.GetTypeByMetadataName("Config")!, missing.GetTypeByMetadataName("Config")!);
        Assert.Equal(3, findings.Length);
        Assert.All(findings, f => { Assert.Equal(code, f.Code); Assert.Equal("HIGH", f.Severity); });
        Assert.Contains(findings, f => f.Expected == "payload: Types, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null!Sirenix.Serialization.OdinSerializeAttribute");
        Assert.Contains(findings, f => f.Expected == "<Entry>k__BackingField: Types, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null!Sirenix.Serialization.OdinSerializeAttribute");
        Assert.Contains(findings, f => f.Expected == "Table(): Types, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null!Sirenix.Serialization.OdinSerializeAttribute");

        Assert.Empty(TypeParity.Compare("Types.dll!0x02000003", native.GetTypeByMetadataName("Config")!, present.GetTypeByMetadataName("Config")!));
        Assert.Empty(TypeParity.Compare("Types.dll!0x02000004", plainNative.GetTypeByMetadataName("Plain")!, plainCandidate.GetTypeByMetadataName("Plain")!));
    }

    [Fact]
    public void DistinguishOverloadedAndNestedGenericOdinSerializeIndexersAndAttributeAssembly()
    {
        string attributeSource = "namespace Sirenix.Serialization { [System.AttributeUsage(System.AttributeTargets.Field | System.AttributeTargets.Property)] public class OdinSerializeAttribute : System.Attribute {} }";
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var odinCompilation = CSharpCompilation.Create("Sirenix.Serialization", [CSharpSyntaxTree.ParseText(attributeSource)], [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var odinStream = new MemoryStream();
        Assert.True(odinCompilation.Emit(odinStream).Success);
        var odinRef = MetadataReference.CreateFromImage(odinStream.ToArray());

        IAssemblySymbol Build(string source, bool useExternalOdin) =>
            CSharpCompilation.Create("Types", [CSharpSyntaxTree.ParseText((useExternalOdin ? "" : attributeSource) + source)],
                useExternalOdin ? [core, odinRef] : [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Assembly;

        var overloadedNative = Build("public class Shelf { [Sirenix.Serialization.OdinSerialize] public object this[int i] { get => null; set {} } [Sirenix.Serialization.OdinSerialize] public object this[string s] { get => null; set {} } }", true);
        var overloadedMissing = Build("public class Shelf { public object this[int i] { get => null; set {} } public object this[string s] { get => null; set {} } }", true);
        var overloadedFindings = TypeParity.Compare("Types.dll!0x02000002", overloadedNative.GetTypeByMetadataName("Shelf")!, overloadedMissing.GetTypeByMetadataName("Shelf")!);
        Assert.Equal(2, overloadedFindings.Length);
        Assert.Equal(2, overloadedFindings.Select(f => f.Fingerprint).Distinct(StringComparer.Ordinal).Count());
        Assert.Contains(overloadedFindings, f => f.Expected.Contains("System.Int32)", StringComparison.Ordinal));
        Assert.Contains(overloadedFindings, f => f.Expected.Contains("System.String)", StringComparison.Ordinal));

        string nestedSource = "public class Outer<T> { public class Inner<U> { public object this[T key] { get => null; set {} } [Sirenix.Serialization.OdinSerialize] public object this[U key] { get => null; set {} } } }";
        var nestedNative = Build(nestedSource, true);
        var nestedUnchanged = Build(nestedSource, true);
        var nestedSwapped = Build("public class Outer<T> { public class Inner<U> { [Sirenix.Serialization.OdinSerialize] public object this[T key] { get => null; set {} } public object this[U key] { get => null; set {} } } }", true);
        Assert.Empty(TypeParity.Compare("Types.dll!0x02000003", nestedNative.GetTypeByMetadataName("Outer`1+Inner`1")!, nestedUnchanged.GetTypeByMetadataName("Outer`1+Inner`1")!));
        var nestedFinding = Assert.Single(TypeParity.Compare("Types.dll!0x02000003", nestedNative.GetTypeByMetadataName("Outer`1+Inner`1")!, nestedSwapped.GetTypeByMetadataName("Outer`1+Inner`1")!));
        Assert.Equal("META_ODIN_SERIALIZE", nestedFinding.Code);
        Assert.StartsWith("Item(!1):", nestedFinding.Expected, StringComparison.Ordinal);

        string fieldSource = "public class Record { [Sirenix.Serialization.OdinSerialize] private object payload; }";
        var externalNative = Build(fieldSource, true);
        var localShimCandidate = Build(fieldSource, false);
        var shimFinding = Assert.Single(TypeParity.Compare("Types.dll!0x02000004", externalNative.GetTypeByMetadataName("Record")!, localShimCandidate.GetTypeByMetadataName("Record")!));
        Assert.Equal("META_ODIN_SERIALIZE", shimFinding.Code);
        Assert.Contains("Sirenix.Serialization,", shimFinding.Expected, StringComparison.Ordinal);
        Assert.Contains("Types,", shimFinding.Actual, StringComparison.Ordinal);
    }

    [Fact]
    public void ScaffoldNativePropertyAndLiteralFieldWithoutADummy()
    {
        var s = new BinarySample();
        s.Set(19,84,0x02000002); s.Set(19,64,0x10002); s.Set(19,68,1);
        s.Tables[5].AddRange(s.Tables[5].ToArray());
        s.Set(5,0,s.Name("get_Value")); s.Set(5,24,0x896);
        s.Set(5,32,s.Name("set_Value")); s.Set(5,40,4); s.Set(5,44,0); s.Set(5,52,0x06000002); s.Set(5,56,0x896); s.Set(5,60,0x1ffff);
        s.Tables[4].AddRange(BinarySample.Words(s.Name("Value"),0,1,0,0x17000001));
        s.Tables[10].AddRange(BinarySample.Words(s.Name("value"),0x08000001,0));
        s.Tables[11].AddRange(BinarySample.Words(s.Name("Limit"),3,0x04000001));
        s.Tables[7].AddRange(BinarySample.Words(0,0,0)); s.Tables[8].AddRange(BinarySample.Words(4));
        s.Word(48,2); s.Pointer(56,640); s.Word(640,BinarySample.Base + 4096); s.Word(648,BinarySample.Base + 4112);
        new byte[] { 0xb8,1,0,0,0,0xc3 }.CopyTo(s.Image,512); s.Image[528] = 0xc3;
        s.Word(176,5); s.Pointer(184,720); s.Data(272,8 << 16);
        foreach (var (n,offset) in new[] { 264,368,384,800,816 }.Index()) s.Pointer(720 + 8*n,offset);
        s.Data(808,0x88056); s.Data(824,1 << 16); s.Pointer(280,680); s.Data(680,0);
        s.Files((binary,metadata) =>
        {
            string workspace = Path.Combine(Path.GetDirectoryName(binary)!,"work");
            Assert.Equal(0,Program.Main(["scaffold","--binary",binary,"--metadata",metadata,"--out",workspace,"--reference",Path.Combine(AppContext.BaseDirectory,"reference")]));
            string text = File.ReadAllText(Path.Combine(workspace,"src","Sample.dll","DoubleConstReturnSample.cs"));
            Assert.Contains("const int @Limit = 4",text);
            Assert.Contains("int @Value",text);
            return 0;
        });
    }

    [Fact]
    public void VerifySuppliedIndexerOverloadsAndReportOnlyTheExtraProperty()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Shelf"));
        sample.Set(19, 28, 1);
        sample.Set(19, 64, 2 | 2 << 16);
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        for (int i = 0; i < 2; i++)
        {
            int row = i * 32;
            sample.Set(5, row, sample.Name("get_Item"));
            sample.Set(5, row + 12, i);
            sample.Set(5, row + 20, 0x06000001 + i);
            sample.Set(5, row + 24, 0x886);
            sample.Set(5, row + 28, 0x1ffff);
            sample.Tables[10].AddRange(BinarySample.Words(sample.Name("index"), 0x08000001 + i, i == 0 ? 0 : 2));
            sample.Tables[4].AddRange(BinarySample.Words(sample.Name("Item"), i, -1, 0, 0x17000001 + i));
        }
        sample.Word(48, 2);
        sample.Pointer(56, 640);
        sample.Word(640, BinarySample.Base + 4096);
        sample.Word(648, BinarySample.Base + 4096);
        sample.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string refs = Path.Combine(AppContext.BaseDirectory, "reference");
            string supplied = Directory.CreateDirectory(Path.Combine(root, "supplied")).FullName;
            var source = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText(
                "public class Shelf { public double this[object index] => 1; public double this[double index] => 2; public double Extra => 3; }")],
                [MetadataReference.CreateFromFile(Path.Combine(refs, "System.Runtime.dll"))], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            Assert.True(source.Emit(Path.Combine(supplied, "Sample.dll")).Success);
            string work = Path.Combine(root, "work");
            Assert.Equal(2, Program.Main(["verify", "--binary", binary, "--metadata", metadata, "--out", work, "--reference", refs, "--assemblies", supplied]));
            var report = Reports.Load<Report>(Path.Combine(work, "needs-review.json"));
            var issues = report.Items.SelectMany(item => item.Unresolved).Where(s => s.Contains("candidate property", StringComparison.Ordinal));
            Assert.Equal("Unexpected candidate property: Shelf.Extra.", Assert.Single(issues));
            return 0;
        });
    }

    [Fact]
    public void RejectMissingLegacyAttributeRanges()
    {
        var sample = new BinarySample();
        sample.Set(20, 36, 1);
        sample.Read((pe, catalog) =>
        {
            var registration = Registrations.Find(pe, catalog);
            var error = Assert.Throws<InvalidDataException>(() => NativeAssembly.Emit(catalog.Images[0], catalog, new(pe, catalog, registration)));
            Assert.Contains("attribute", error.Message, StringComparison.OrdinalIgnoreCase);
            return 0;
        });
    }

    static System.Reflection.PortableExecutable.PEReader Compile(string text)
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var assembly = CSharpCompilation.Create("Mixed", [CSharpSyntaxTree.ParseText(text)], [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));
        using var buffer = new MemoryStream();
        var emit = assembly.Emit(buffer);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        return new(new MemoryStream(buffer.ToArray()));
    }

    [Fact]
    public void CompareSwappedLocalRowsWithTheirParametersAndAttributes()
    {
        const string start = "public static class Record { public static int Value; public static int Read() { return Left(Value) + Right(Value); ";
        const string left = "[System.Obsolete(\"left\")] static int Left(int x) => x; ";
        const string right = "[System.Obsolete(\"right\")] static int Right(int y, int step = 2) => y + step; ";
        using var before = Compile(start + left + right + "} }");
        string swapped = start + right + left + "} }";
        using var after = Compile(swapped);
        var original = Assert.Single(CilFamilies.Read(before));
        var candidate = Assert.Single(CilFamilies.Read(after));
        var pairs = GeneratedPairing.Match(original.Generated, candidate.Generated).ToDictionary(p => original.Bodies.Single(b => b.Key == p.Original.Key).Identity.Token, p => candidate.Bodies.Single(b => b.Key == p.Candidate.Key).Identity.Token);
        Assert.Equal(2, pairs.Count);
        Assert.All(pairs, p => Assert.NotEqual(p.Key, p.Value));
        Assert.False(DeclarationMetadata.Matches(before, after));
        Assert.True(DeclarationMetadata.Matches(before, after, localTokens: pairs));
        foreach (string changed in new[] { swapped.Replace("\"right\"", "\"left\""), swapped.Replace("step = 2", "step = 3"), swapped.Replace("int step", "byte step") })
        {
            using var mutation = Compile(changed);
            Assert.False(DeclarationMetadata.Matches(before, mutation, localTokens: pairs));
        }
    }

    [Fact]
    public void UseTheInterfaceTupleNamesAcrossNestedRestElements()
    {
        string tuple = string.Join(", ", Enumerable.Range(1, 16).Select(i => "int part" + i));
        string plain = string.Join(", ", Enumerable.Repeat("int", 16));
        var tree = CSharpSyntaxTree.ParseText($$"""
            public interface IRow<T> { T Read(); }
            public class Row : IRow<({{plain}})> { public ({{tuple}}) Read() => default; }
            """);
        var compilation = CSharpCompilation.Create("Rows", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Contains(compilation.GetDiagnostics(), d => d.Id == "CS8141");
        var source = Declarations.Source(compilation.GetTypeByMetadataName("Row")!);
        var proof = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(source, CSharpSyntaxTree.ParseText("public interface IRow<T> { T Read(); }"));
        var emitted = proof.Emit(Stream.Null);
        Assert.True(emitted.Success, string.Join('\n', emitted.Diagnostics));
    }

    [Fact]
    public void RenderAnInheritedGetterBridgeAsAnExplicitProperty()
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        PortableExecutableReference Emit(string name, string source, params MetadataReference[] references)
        {
            using var bytes = new MemoryStream();
            var result = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(source)], [core, .. references], options).Emit(bytes);
            Assert.True(result.Success, string.Join('\n', result.Diagnostics));
            return MetadataReference.CreateFromImage(bytes.ToArray());
        }
        var contract = Emit("Contract", "public class Base { public int Count => 0; } public interface ICount { int Count { get; } }");
        var implementation = Emit("Implementation", "public class Counter : Base, ICount { }", contract);
        var reader = CSharpCompilation.Create("Reader", references: [core, contract, implementation], options: options);
        var source = Declarations.Source(reader.GetTypeByMetadataName("Counter")!);
        Assert.Contains("ICount.@Count", source.ToString());
        Emit("Proof", source.ToString(), contract);
    }

    [Theory]
    [InlineData("IPage", "IPage", "IPage.get_Number")]
    [InlineData("IPage<T>", "IPage<double>", "IPage<System.Double>.get_Number")]
    public void MatchOnlyTheExplicitGetterBridgeWithTheNativeAccessor(string definition, string contract, string getter)
    {
        var sample = new BinarySample();
        sample.Set(5, 0, sample.Name(getter));
        sample.Set(5, 24, 0x9e1);
        var tree = CSharpSyntaxTree.ParseText($$"""
            public interface {{definition}} { double Number { get; } }
            public class Page : {{contract}} { double {{contract}}.Number => 1; public double Number => 2; }
            """);
        var compilation = CSharpCompilation.Create("PageBridgeFixture", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All));
        using var bytes = new MemoryStream();
        Assert.True(compilation.Emit(bytes).Success);
        var page = compilation.RemoveAllSyntaxTrees().WithAssemblyName("Reader").AddReferences(MetadataReference.CreateFromImage(bytes.ToArray()))
            .GetTypeByMetadataName("Page")!;
        sample.Read((_, catalog) =>
        {
            string[] Issues(bool paired) => [.. DeclarationJoin.PropertyIssues(catalog, 0, page, "declaration",
                (method, offset) => paired && offset == 0 && method?.MetadataName == getter)];
            Assert.Equal("Unexpected declaration property: Page.Number.", Assert.Single(Issues(true)));
            Assert.Equal(2, Issues(false).Length);
            catalog.Methods[0] = catalog.Methods[0] with { Name = "IOther.get_Number" };
            Assert.Equal(2, Issues(true).Length);
            return 0;
        });
    }

    [Fact]
    public void RenderNonfiniteDefaultsWithoutCoreLibraryFields()
    {
        var tree = CSharpSyntaxTree.ParseText("""
            public static class Limits
            {
                public static void Set(float high = float.PositiveInfinity, double low = double.NegativeInfinity, float invalid = float.NaN) { }
            }
            """);
        var compilation = CSharpCompilation.Create("Limits", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var source = Declarations.Source(compilation.GetTypeByMetadataName("Limits")!);
        Assert.DoesNotContain("Infinity", source.ToString());
        Assert.DoesNotContain("NaN", source.ToString());
        var proof = compilation.ReplaceSyntaxTree(tree, source);
        var parameters = proof.GetTypeByMetadataName("Limits")!.GetMembers("Set").OfType<IMethodSymbol>().Single().Parameters;
        Assert.Equal(new object[] { float.PositiveInfinity, double.NegativeInfinity, float.NaN }, parameters.Select(p => p.ExplicitDefaultValue));
    }

    [Fact]
    public void PreserveExtensionReceiverAndNamedIndexer()
    {
        var tree = CSharpSyntaxTree.ParseText("public class Table { [System.Runtime.CompilerServices.IndexerName(\"Entry\")] public int this[int i] => i; } public static class Readers { public static int Read(this Table table) => table[0]; }");
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var compilation = CSharpCompilation.Create("Tables", [tree], [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var original = new MemoryStream();
        Assert.True(compilation.Emit(original).Success);
        var reference = MetadataReference.CreateFromImage(original.ToArray());
        var reader = compilation.RemoveAllSyntaxTrees().WithAssemblyName("Reader").AddReferences(reference);
        var assembly = (IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(reference)!;
        var declarations = assembly.GlobalNamespace.GetTypeMembers().Where(type => type.Name != "<Module>").Select(type => Declarations.Source(type));
        var recovered = compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(declarations);
        using var output = new MemoryStream();
        var emitted = recovered.Emit(output);
        Assert.True(emitted.Success, string.Join('\n', emitted.Diagnostics));
        Assert.True(recovered.GetTypeByMetadataName("Readers")!.GetMembers("Read").OfType<IMethodSymbol>().Single().IsExtensionMethod);
        Assert.Equal("Entry", recovered.GetTypeByMetadataName("Table")!.GetMembers().OfType<IPropertySymbol>().Single().MetadataName);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResolveGeneratedCodeConstructorForTheScaffold(bool available)
    {
        var tree = CSharpSyntaxTree.ParseText("""
            namespace System.CodeDom.Compiler { public class GeneratedCodeAttribute : System.Attribute { } }
            [System.CodeDom.Compiler.GeneratedCode] public class Owner { ~Owner() { } }
            """);
        var source = CSharpCompilation.Create("Sample", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var bytes = new MemoryStream();
        Assert.True(source.Emit(bytes).Success);
        var reference = MetadataReference.CreateFromImage(bytes.ToArray());
        var reader = source.RemoveAllSyntaxTrees().WithAssemblyName("Reader").AddReferences(reference);
        var assembly = (IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(reference)!;
        var target = source.RemoveAllSyntaxTrees();
        if (available)
        {
            var markers = target.WithOptions(target.Options.WithOutputKind(OutputKind.NetModule)).AddSyntaxTrees(CSharpSyntaxTree.ParseText("namespace System.CodeDom.Compiler { public class GeneratedCodeAttribute : System.Attribute { } }"));
            using var module = new MemoryStream();
            Assert.True(markers.Emit(module).Success);
            target = target.AddReferences(MetadataReference.CreateFromImage(module.ToArray(), MetadataReferenceProperties.Module));
        }
        List<string> omissions = [];
        var owner = assembly.GetTypeByMetadataName("Owner")!;
        var template = Declarations.Source(owner);
        var scaffold = Declarations.BindGeneratedCode(target.AddSyntaxTrees(template), template, template, owner, omissions.Add);
        var recovered = target.AddSyntaxTrees(scaffold);
        Assert.Equal(available, recovered.GetTypeByMetadataName("Owner")!.GetAttributes().Any());
        Assert.Equal(available ? 0 : 1, omissions.Count);
        using var output = new MemoryStream();
        var emit = recovered.Emit(output);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        Assert.Equal(MethodKind.Destructor, Assert.Single(recovered.GetTypeByMetadataName("Owner")!.GetMembers().OfType<IMethodSymbol>(), m => m.MetadataName == "Finalize").MethodKind);
    }

    [Fact]
    public void BindMarkerConstructorWithAnEnumInAnotherScaffoldTree()
    {
        var inputs = new[]
        {
            "namespace System.CodeDom.Compiler { public class GeneratedCodeAttribute : System.Attribute { public GeneratedCodeAttribute(Grade value) { } } }",
            "public enum Grade { Ready = 1 }",
            "[System.CodeDom.Compiler.GeneratedCode(Grade.Ready)] public class Owner { }"
        };
        var source = CSharpCompilation.Create("Sample", inputs.Select(s => CSharpSyntaxTree.ParseText(s)),
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var bytes = new MemoryStream();
        Assert.True(source.Emit(bytes).Success);
        var target = source.RemoveAllSyntaxTrees();
        var reference = MetadataReference.CreateFromImage(bytes.ToArray());
        var reader = target.WithAssemblyName("Reader").AddReferences(reference);
        var assembly = (IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(reference)!;
        var owner = assembly.GetTypeByMetadataName("Owner")!;
        var template = Declarations.Source(owner);
        var declarations = target.AddSyntaxTrees(template, Declarations.Source(assembly.GetTypeByMetadataName("Grade")!),
            Declarations.Source(assembly.GetTypeByMetadataName(Declarations.GeneratedCode)!));
        var bound = Declarations.BindGeneratedCode(declarations, template, Declarations.Source(owner), owner, Assert.Fail);
        var recovered = declarations.ReplaceSyntaxTree(template, bound);
        var marker = Assert.Single(recovered.GetTypeByMetadataName("Owner")!.GetAttributes());
        Assert.Equal(TypedConstantKind.Enum, Assert.Single(marker.ConstructorArguments).Kind);
        Assert.True(recovered.Emit(Stream.Null).Success);
    }

    [Fact]
    public void PreserveExternalFinalizerImplementation()
    {
        var tree = CSharpSyntaxTree.ParseText("class Owner { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.InternalCall)] extern ~Owner(); }");
        var source = CSharpCompilation.Create("Sample", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var bytes = new MemoryStream();
        Assert.True(source.Emit(bytes).Success);
        var reference = MetadataReference.CreateFromImage(bytes.ToArray());
        var reader = source.RemoveAllSyntaxTrees().WithAssemblyName("Reader").AddReferences(reference);
        var assembly = (IAssemblySymbol)reader.GetAssemblyOrModuleSymbol(reference)!;
        var owner = assembly.GetTypeByMetadataName("Owner")!;
        using var recovered = Compile(Declarations.Source(owner).ToString());
        var metadata = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(recovered);
        var method = Assert.Single(metadata.MethodDefinitions.Select(metadata.GetMethodDefinition), m => metadata.StringComparer.Equals(m.Name, "Finalize"));
        Assert.Equal(System.Reflection.MethodImplAttributes.InternalCall, method.ImplAttributes);
        Assert.Equal(0, method.RelativeVirtualAddress);
    }

    [Fact]
    public void PreserveFloatingPointAttributeBits()
    {
        var attribute = CSharpSyntaxTree.ParseText("public class ValuesAttribute(float[] singles, double[] doubles) : System.Attribute { }");
        var target = CSharpSyntaxTree.ParseText("[Values(new float[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, -0f }, new double[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, -0d })] public class Target { }");
        var compilation = CSharpCompilation.Create("Attributes", [attribute, target], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var recovered = compilation.ReplaceSyntaxTree(target, Declarations.Source(compilation.GetTypeByMetadataName("Target")!));
        byte[] AttributeBlob(CSharpCompilation input)
        {
            using var output = new MemoryStream();
            var result = input.Emit(output);
            Assert.True(result.Success, string.Join('\n', result.Diagnostics));
            output.Position = 0;
            using var pe = new System.Reflection.PortableExecutable.PEReader(output);
            var reader = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            var type = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(t => reader.StringComparer.Equals(t.Name, "Target"));
            return reader.GetBlobBytes(reader.GetCustomAttribute(Assert.Single(type.GetCustomAttributes())).Value);
        }
        Assert.Equal(AttributeBlob(compilation), AttributeBlob(recovered));
    }

    [Fact]
    public void CompareMixedDeclarationTablesApartFromMethodBodies()
    {
        const string source = "public interface IValue { int Read(); } public class Record : IValue { public int Read() => 1; public const int Width = 8; }";
        using var original = Compile(source);
        using var bodyChange = Compile(source.Replace("=> 1", "=> 12"));
        using var fieldChange = Compile(source.Replace("Width = 8", "Width = 4"));
        Assert.True(DeclarationMetadata.Matches(original, bodyChange));
        Assert.False(DeclarationMetadata.Matches(original, fieldChange));
    }

    [Fact]
    public void EscapeOnlyReservedTypeNames()
    {
        var source = CSharpSyntaxTree.ParseText("""
            public class Component
            {
                public struct field { }
                public interface IReader { }
                public enum State { Ready }
                public delegate void Callback();
                public class @class { }
                public class @file { }
                public class @required { }
                public class @scoped { }
                public class @extension { public @extension() { } ~@extension() { } }
            }
            """);
        var assembly = CSharpCompilation.Create("Types", [source], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var tree = Declarations.Source(assembly.GetTypeByMetadataName("Component")!);
        string text = tree.ToString();
        Assert.Contains("class Component", text);
        Assert.Contains("struct field", text);
        Assert.Contains("interface IReader", text);
        Assert.Contains("enum State", text);
        Assert.Contains("delegate void Callback", text);
        Assert.Contains("class @class", text);
        var emit = assembly.ReplaceSyntaxTree(source, tree).Emit(Stream.Null);
        Assert.DoesNotContain(emit.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [InlineData("Amount", "public struct Amount { public static Amount operator +(Amount x, Amount y) => x; public static implicit operator int(Amount x) => 0; public static explicit operator Amount(int x) => default; }")]
    [InlineData("INumber`1", "public interface INumber<T> where T : INumber<T> { static abstract T operator +(T x, T y); static virtual implicit operator int(T x) => 0; }")]
    public void ScaffoldOperators(string type, string declaration)
    {
        var source = CSharpSyntaxTree.ParseText(declaration);
        var assembly = CSharpCompilation.Create("Operators", [source], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var tree = Declarations.Source(assembly.GetTypeByMetadataName(type)!);
        using var bytes = new MemoryStream();
        if (type == "INumber`1")
        {
            Assert.Contains("static abstract", tree.ToString());
            Assert.Contains("static virtual", tree.ToString());
        }
        var emit = assembly.ReplaceSyntaxTree(source, tree).Emit(bytes);
        Assert.True(emit.Success, tree + "\n" + string.Join("\n", emit.Diagnostics));
    }

    [Theory]
    [InlineData("CON", "%0043ON")]
    [InlineData("a/b", "a%002Fb")]
    [InlineData("a%002Fb", "a%0025002Fb")]
    [InlineData("a.", "a%002E")]
    public void EscapeReservedPathParts(string input, string expected) => Assert.Equal(expected, SourcePaths.Escape(input));

    [Fact]
    public void NameCollidingTypesWithTheirNativeToken()
    {
        HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
        Assert.Equal("Item", SourcePaths.TypeStem(used, "Item", 0x02000003));
        Assert.Equal("item~0x02000009", SourcePaths.TypeStem(used, "item", 0x02000009));
    }

    [Fact]
    public void KeepIndependentTreeWhenAnotherBodyFailsToCompile()
    {
        var original = new[] { CSharpSyntaxTree.ParseText("class A { int Read() => 0; }"), CSharpSyntaxTree.ParseText("class B { int Read() => 0; }") };
        var compilation = CSharpCompilation.Create("Batch", original, [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var candidates = new[] { CSharpSyntaxTree.ParseText("class A { int Read() => 42; }"), CSharpSyntaxTree.ParseText("class B { int Read() => missing; }") };
        var result = AssemblyEdits.Emit(compilation, candidates);
        Assert.Equal(1, Assert.Single(result.Rejected).Key);
        Assert.Same(candidates[0], result.Compilation.SyntaxTrees.First());
        Assert.Same(original[1], result.Compilation.SyntaxTrees.Last());
        Assert.NotEmpty(result.Bytes);
    }

    [Fact]
    public void CompileStaticArrayStorageAndInferredRefStruct()
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        PortableExecutableReference Image(string name, string code, params MetadataReference[] peers)
        {
            var dll = CSharpCompilation.Create(name, [CSharpSyntaxTree.ParseText(code)], [core, .. peers], options);
            using var content = new MemoryStream();
            Assert.True(dll.Emit(content).Success);
            return MetadataReference.CreateFromImage(content.ToArray());
        }
        var storage = Image("Storage", "public static class Storage { public static System.ReadOnlySpan<byte> Bytes => [1,2,3,4,5,6,7,8,9]; }");
        var value = Image("Value", "public struct View { }");
        var cursor = Image("Cursor", "public struct Cursor { public View Value; }", value);
        var reference = Image("Value", "public ref struct View { }");
        var context = CSharpCompilation.Create("Reader", references: [core, reference, storage, cursor], options: options);
        SyntaxTree Source(MetadataReference image, string name) => Declarations.Source(((IAssemblySymbol)context.GetAssemblyOrModuleSymbol(image)!).GetTypeByMetadataName(name)!);
        var compiled = CSharpCompilation.Create("Recovered", [Source(storage, "<PrivateImplementationDetails>"), Source(cursor, "Cursor")], [core, reference], options);
        var result = compiled.Emit(Stream.Null);
        Assert.True(result.Success, string.Join('\n', result.Diagnostics));
        Assert.True(compiled.GetTypeByMetadataName("Cursor")!.IsRefLikeType);
    }

    [Fact]
    public void RecompileDeclarationKindsWithoutTheDummyReference()
    {
        const string source = """
            using System;
            using System.Runtime.InteropServices;
            namespace Examples;
            [AttributeUsage(AttributeTargets.Field)] public class FieldNameAttribute(string name) : Attribute { }
            public enum Status : long { Waiting = -5, Ready = 0x100000000 }
            public delegate long Measure(in Status state, params string[] names);
            public interface ICount { long Count { get; } event Action Changed; }
            [Serializable] public struct Data { [FieldName("old")] public int Value; }
            public abstract class Container<T> where T : class, new() {
                public const uint Limit = uint.MaxValue;
                public class Nested { }
                public abstract int Count { get; protected set; }
                public abstract event Action Changed;
                public abstract T Create<U>(ref U arg, out string text, int size = 3) where U : struct;
            }
            [StructLayout(LayoutKind.Explicit, Size = 8)] public struct OffsetData { [FieldOffset(4)] public int Number; }
            public class Jobs { public System.Collections.Generic.IEnumerable<int> Each() { yield return 1; } public Func<int,int> Offset(int n) => x => n + x; public int Count { get; private set; } }
            public abstract class Parent { protected Parent(int value) { } }
            public sealed class Child : Parent { public Child() : base(5) { } }
            public unsafe struct Packet { public fixed byte Bytes[8]; public byte* Pointer; }
            public sealed class Shelf { public string this[int index] => ""; }
            public static class Imports {
                [DllImport("synthetic", EntryPoint = "read_value", CharSet = CharSet.Unicode, SetLastError = true)]
                public static extern int Read();
            }
            """;
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var original = CSharpCompilation.Create("Synthetic", [CSharpSyntaxTree.ParseText(source)], [core], options.WithAllowUnsafe(true));
        IAssemblySymbol Import(CSharpCompilation compilation)
        {
            using var buffer = new MemoryStream();
            var emit = compilation.Emit(buffer);
            Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
            var reference = MetadataReference.CreateFromImage(buffer.ToArray());
            return (IAssemblySymbol)CSharpCompilation.Create("Reader", references: [core, reference], options: options).GetAssemblyOrModuleSymbol(reference)!;
        }
        var dummy = Import(original);
        var trees = dummy.GlobalNamespace.GetNamespaceMembers().Single(n => n.Name == "Examples").GetTypeMembers().Select(t => Declarations.Source(t)).ToArray();
        var compiled = Import(original.RemoveAllSyntaxTrees().AddSyntaxTrees(trees));
        var packet = compiled.GetTypeByMetadataName("Examples.Packet")!.GetMembers("Bytes").OfType<IFieldSymbol>().Single();
        Assert.Equal(8, packet.FixedSize);
        Assert.Equal("Examples.Packet+<Bytes>e__FixedBuffer", DeclarationJoin.NativeFieldType(packet));
        Assert.Single(packet.ContainingType.GetTypeMembers());
        Assert.Equal(0x100000000L, compiled.GetTypeByMetadataName("Examples.Status")!.GetMembers("Ready").OfType<IFieldSymbol>().Single().ConstantValue);
        var native = compiled.GetTypeByMetadataName("Examples.Imports")!.GetMembers("Read").OfType<IMethodSymbol>().Single().GetDllImportData()!;
        Assert.True(native.SetLastError);
        Assert.Equal("read_value", native.EntryPointName);
        Assert.Equal(System.Runtime.InteropServices.CharSet.Unicode, native.CharacterSet);
        var field = compiled.GetTypeByMetadataName("Examples.Data")!.GetMembers("Value").OfType<IFieldSymbol>().Single();
        Assert.Equal("old", field.GetAttributes().Single().ConstructorArguments.Single().Value);
    }

    [Fact]
    public void ScaffoldCompilerGeneratedGenericsNegativeEnumsPrivateDisplaysAndOptionalOrder()
    {
        const string source = """
            using System;
            public enum Mode { None = -1, Active = 1 }
            public struct Entry { public Mode Value; }
            public delegate Mode Select(Entry item);
            [AttributeUsage(AttributeTargets.Method)]
            public sealed class TagAttribute : Attribute { public TagAttribute(Outer.Mask mask, sbyte offset) { } }
            public sealed class Outer
            {
                public enum Mask { All = -1, First = 1 }
                [Tag((Mask)(-1), (sbyte)(-2))]
                public int Run(int seed, Mode mode = (Mode)(-1), Mask mask = (Mask)(-1))
                {
                    int total = seed;
                    int Add(int delta = 1) { total += delta; return total; }
                    var pair = new { Value = Add(), Label = "ok" };
                    return pair.Value;
                }
            }
            """;
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var original = CSharpCompilation.Create("SyntheticEdge", [CSharpSyntaxTree.ParseText(source)], [core], options);
        using var buffer = new MemoryStream();
        var emit = original.Emit(buffer);
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        var reference = MetadataReference.CreateFromImage(buffer.ToArray());
        var dummy = (IAssemblySymbol)CSharpCompilation.Create("Reader", references: [core, reference], options: options).GetAssemblyOrModuleSymbol(reference)!;
        var trees = dummy.GlobalNamespace.GetTypeMembers().Select(t => Declarations.Source(t)).ToArray();
        Assert.Contains(trees, tree => tree.ToString().Contains("__metadata_", StringComparison.Ordinal));
        var recompiled = CSharpCompilation.Create("RecoveredEdge", trees, [core], options);
        var check = recompiled.Emit(Stream.Null);
        Assert.True(check.Success, string.Join('\n', check.Diagnostics));
    }

    [Fact]
    public void PreserveOptionalDefaultBeforeRequiredParameterAndPrivateNestedHelperAccessibility()
    {
        const string source = """
            using System;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            public static class OptionalBeforeRequired
            {
                public static int Invoke([Optional, DefaultParameterValue(7)] int n, bool flag) => flag ? n : 0;
                public static void Choose([Optional, DefaultParameterValue(null)] decimal[] options, decimal amount) { }
                public static decimal InvokeDecimal([Optional, DecimalConstant(0, 0, 0, 0, 7)] decimal n, bool flag) => flag ? n : 0m;
            }
            public sealed class OuterWithLambda
            {
                private sealed class Item { public int Value; }
                private sealed class Inner
                {
                    public int Compute(int seed)
                    {
                        int total = seed;
                        int Add(int d) => total + d;
                        return Add(1);
                    }
                }
                public int Run()
                {
                    Func<Item, int> read = item => item.Value;
                    return read(new Item { Value = new Inner().Compute(2) });
                }
            }
            """;
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var original = CSharpCompilation.Create("EdgeOrigin", [CSharpSyntaxTree.ParseText(source)], [core], options);
        using var originStream = new MemoryStream();
        var originEmit = original.Emit(originStream);
        Assert.True(originEmit.Success, string.Join('\n', originEmit.Diagnostics));
        var originRef = MetadataReference.CreateFromImage(originStream.ToArray());
        var dummy = (IAssemblySymbol)CSharpCompilation.Create("Reader", references: [core, originRef], options: options).GetAssemblyOrModuleSymbol(originRef)!;
        var trees = dummy.GlobalNamespace.GetTypeMembers().Select(t => Declarations.Source(t)).ToArray();

        // Verify the private nested <>c lambda helper retains internal accessibility so OuterWithLambda can call it.
        var outerTree = trees.Single(t => t.ToString().Contains("class OuterWithLambda", StringComparison.Ordinal)).ToString();
        Assert.Contains("internal int @__metadata_", outerTree);

        // Emit the scaffolded assembly and verify a caller can invoke Invoke(flag: true) using the preserved default!
        var scaffolded = CSharpCompilation.Create("ScaffoldedEdge", trees, [core], options);
        using var scaffoldStream = new MemoryStream();
        var scaffoldEmit = scaffolded.Emit(scaffoldStream);
        Assert.True(scaffoldEmit.Success, string.Join('\n', scaffoldEmit.Diagnostics));

        var caller = CSharpCompilation.Create("Caller",
            [CSharpSyntaxTree.ParseText("public static class Use { public static int Go() => OptionalBeforeRequired.Invoke(flag: true); public static decimal GoDec() => OptionalBeforeRequired.InvokeDecimal(flag: true); }")],
            [core, MetadataReference.CreateFromImage(scaffoldStream.ToArray())], options);
        var callerEmit = caller.Emit(Stream.Null);
        Assert.True(callerEmit.Success, string.Join('\n', callerEmit.Diagnostics));
    }
}
