using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class DeclarationJoinTests
{
    [Fact]
    public void LeafDeclarationUsesTheSelectedHandleAndChecksImplementationFlags()
    {
        var sample = new BinarySample();
        sample.Set(19, 28, 0x100181);
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        PEReader Build(string annotation)
        {
            var code = "public static class DoubleConstReturnSample { public static void Other() {} " + annotation + " public static double Read() => 1; }";
            var dll = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText(code)], [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var content = new MemoryStream();
            Assert.True(dll.Emit(content).Success);
            return new PEReader(new MemoryStream(content.ToArray()));
        }
        using var original = Build("");
        using var changed = Build("[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, Registrations.Find(pe, m));
            Assert.True(SimpleScope.IndependentMethod(original, 0x06000002, original, 0x06000002, m, runtime, m.Images[0], 0));
            Assert.False(SimpleScope.IndependentMethod(original, 0x06000002, changed, 0x06000002, m, runtime, m.Images[0], 0));
            Assert.False(SimpleScope.IndependentMethod(original, 0x06000002, original, 0x06000001, m, runtime, m.Images[0], 0));
            return 0;
        });
    }

    [Theory]
    [InlineData("[Stamp]", true)]
    [InlineData("", false)]
    [InlineData("[Other]", false)]
    [InlineData("[Stamp, Il2CppDummyDll.Token]", false)]
    [InlineData("[Stamp(Number = 1)]", false)]
    public void RequireTheNativeMarkerOnTheCandidate(string annotation, bool matches)
    {
        var sample = new BinarySample(31);
        sample.Set(19, 28, 0x100181);
        sample.Tables[19].AddRange(sample.Tables[19].ToArray());
        sample.Set(19, 88, sample.Name("StampAttribute"));
        sample.Set(19, 124, 1);
        sample.Set(19, 172, 0x02000002);
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Set(5, 32, sample.Name(".ctor"));
        sample.Set(5, 36, 1);
        sample.Set(5, 52, 0x06000002);
        sample.Set(5, 56, 0x1886);
        sample.Set(20, 12, 2);
        sample.Set(20, 32, 0);
        sample.Set(20, 36, 1);
        sample.Tables[24].AddRange([1, 1, 0, 0, 0, 0, 0, 0]);
        sample.Tables[25].AddRange(BinarySample.Words(0x06000001, 0));
        PEReader Build(string marker)
        {
            var tree = CSharpSyntaxTree.ParseText("public static class DoubleConstReturnSample { " + marker + " public static double Read() => 1; } public class StampAttribute : System.Attribute { public int Number; } public class OtherAttribute : System.Attribute {} namespace Il2CppDummyDll { public class TokenAttribute : System.Attribute {} }");
            var dll = CSharpCompilation.Create("Sample", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            using var bytes = new MemoryStream();
            Assert.True(dll.Emit(bytes).Success);
            return new PEReader(new MemoryStream(bytes.ToArray()));
        }
        using var dummy = Build("[Il2CppDummyDll.Token]");
        using var candidate = Build(annotation);
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 336, 3, 0, 0, [], [], [], [], 29, 0, 0));
            Assert.Equal(matches, SimpleScope.IndependentMethod(dummy, 0x06000001, candidate, 0x06000001, m, runtime, m.Images[0], 0));
            return 0;
        });
    }

    [Fact]
    public void PreserveReadOnlyPropertySlotWhenEmittingAnInterface()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("IReading"));
        sample.Set(19, 16, -1);
        sample.Set(19, 28, 0xa1);
        sample.Set(19, 64, 0x10002);
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        sample.Set(5, 0, sample.Name("get_Value"));
        sample.Set(5, 24, 0xdc6);
        sample.Set(5, 28, 0);
        sample.Set(5, 52, 0x06000002);
        sample.Set(5, 56, 0x5c6);
        sample.Set(5, 60, 1);
        sample.Tables[4].AddRange(BinarySample.Words(sample.Name("Value"), 0, -1, 0, 0x17000001));
        sample.Word(48, 2);
        sample.Pointer(56, 640);
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var source = CSharpCompilation.Create("Sample", references: [core], options: options);
        byte[] Emit(SyntaxTree tree)
        {
            using var bytes = new MemoryStream();
            Assert.True(source.AddSyntaxTrees(tree).Emit(bytes).Success);
            return bytes.ToArray();
        }
        var input = Emit(CSharpSyntaxTree.ParseText("public interface IReading { double Value { get; } double Read(); }"));
        var file = MetadataReference.CreateFromImage(input);
        var context = source.AddReferences(file);
        var original = ((IAssemblySymbol)context.GetAssemblyOrModuleSymbol(file)!).GetTypeByMetadataName("IReading")!;
        using var before = new PEReader(new MemoryStream(input));
        using var after = new PEReader(new MemoryStream(Emit(Declarations.Source(original))));
        using var reordered = new PEReader(new MemoryStream(Emit(CSharpSyntaxTree.ParseText("public interface IReading { double Read(); double Value { get; } }"))));
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, Registrations.Find(pe, m));
            Assert.True(SimpleScope.IndependentMethod(before, 0x06000001, after, 0x06000001, m, runtime, m.Images[0], 0));
            Assert.False(SimpleScope.IndependentMethod(before, 0x06000001, reordered, 0x06000002, m, runtime, m.Images[0], 0));
            return 0;
        });
    }

    [Fact]
    public void ReadTheDummyOffsetWithoutAnExplicitLayoutRow()
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        const string source = "namespace Il2CppDummyDll { public class FieldOffsetAttribute : System.Attribute { public string Offset; } } public class Record { [Il2CppDummyDll.FieldOffset(Offset = \"0x18\")] public int Number; }";
        var dll = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText(source)], [core], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var stream = new MemoryStream();
        Assert.True(dll.Emit(stream).Success);
        using var pe = new PEReader(new MemoryStream(stream.ToArray()));
        var reader = pe.GetMetadataReader();
        var field = reader.FieldDefinitions.Single(h => reader.StringComparer.Equals(reader.GetFieldDefinition(h).Name, "Number"));
        Assert.Equal(-1, reader.GetFieldDefinition(field).GetOffset());
        Assert.Equal(24, DeclarationJoin.AnnotatedOffset(reader, field));
    }

    [Theory]
    [InlineData("Nest.Box<double[,]>", true)]
    [InlineData("Nest.Box<double[]>", false)]
    [InlineData("Nest.Box<double[,,]>", false)]
    [InlineData("Other.Box<double[,]>", false)]
    [InlineData("Nest.Box<float[,]>", false)]
    public void CompareNestedClosedTypesAndArrayShape(string fieldType, bool matches)
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Nest"));
        sample.Tables[19].AddRange(sample.Tables[19].ToArray());
        sample.Set(19, 88, sample.Name("Box`1"));
        sample.Set(19, 100, 1);
        sample.Set(19, 112, 0);
        sample.Set(19, 152, 0);
        sample.Set(19, 172, 0x02000002);
        sample.Set(20, 12, 2);
        sample.Tables[14].AddRange(BinarySample.Words(1, 1, 0, 0));
        sample.Tables[12].AddRange(BinarySample.Words(0, sample.Name("T"), 65535, 0));
        sample.Pointer(640, 264); sample.Pointer(648, 368); sample.Pointer(656, 720);
        sample.Pointer(720, 752); sample.Data(728, 0x150000);
        sample.Pointer(752, 784); sample.Pointer(760, 800); sample.Data(784, 1, 0, 0x120000);
        sample.Word(800, 1); sample.Pointer(808, 824); sample.Pointer(824, 840);
        sample.Pointer(840, 864); sample.Data(848, 0x140000);
        sample.Pointer(864, 264); sample.Data(872, 0x020002); sample.Pointer(888, 912);
        var tree = CSharpSyntaxTree.ParseText("public class Nest { public class Box<T> {} } public class Other { public class Box<T> {} } public class Holder { public " + fieldType + " Item; }");
        var dll = CSharpCompilation.Create("Sample", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var bytes = new MemoryStream();
        Assert.True(dll.Emit(bytes).Success);
        using var managed = new PEReader(new MemoryStream(bytes.ToArray()));
        var reader = managed.GetMetadataReader();
        var field = reader.GetFieldDefinition(reader.FieldDefinitions.Single());
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 640, 3, 0, 0, [], [], [], [], 30, 0, 0));
            var signature = reader.GetBlobReader(field.Signature);
            Assert.Equal(6, signature.ReadByte());
            Assert.Equal(matches, StorageDeclarations.ReadType(ref signature, reader, m, runtime, 2));
            return 0;
        });
    }

    [Theory]
    [InlineData(false, 4, true)]
    [InlineData(false, 8, false)]
    [InlineData(true, 4, true)]
    [InlineData(true, 8, false)]
    public void CompareInlineStorageWithTheNativeSize(bool enumeration, int nativeSize, bool matches)
    {
        string declaration = enumeration ? "public enum Measure : int {}" : "public struct Measure { public int Count; }";
        var core = typeof(object).Assembly;
        var dll = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText(declaration + "public class Holder { public Measure Item; }")], [MetadataReference.CreateFromFile(core.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var bytes = new MemoryStream();
        Assert.True(dll.Emit(bytes).Success);
        using var managed = new PEReader(new MemoryStream(bytes.ToArray()));
        var reader = managed.GetMetadataReader();
        var measure = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(t => reader.StringComparer.Equals(t.Name, "Measure"));
        var member = reader.GetFieldDefinition(measure.GetFields().Single());
        var sample = new BinarySample();
        sample.Tables[19].AddRange(sample.Tables[19].ToArray());
        sample.Set(19, 0, sample.Name("Measure"));
        sample.Set(19, 20, 0);
        sample.Set(19, 28, (int)measure.Attributes);
        sample.Set(19, 68, 1);
        sample.Set(19, 80, enumeration ? 3 : 1);
        sample.Set(19, 88, sample.Name(enumeration ? "Enum" : "ValueType"));
        sample.Set(19, 92, sample.Name("System"));
        sample.Set(19, 152, 0);
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name(reader.GetString(member.Name)), 0, 0x04000001));
        sample.Tables[21].AddRange(sample.Tables[21].ToArray());
        sample.Tables[20].AddRange(sample.Tables[20].ToArray());
        sample.Set(20, 44, 1); sample.Set(20, 48, 1); sample.Set(21, 64, 1);
        var identity = core.GetName();
        sample.Set(20, 40, sample.Name(identity.Name + ".dll"));
        sample.Set(21, 80, sample.Name(identity.Name!));
        sample.Set(21, 104, identity.Version!.Major); sample.Set(21, 108, identity.Version.Minor);
        sample.Set(21, 112, identity.Version.Build); sample.Set(21, 116, identity.Version.Revision);
        identity.GetPublicKeyToken()!.CopyTo(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(sample.Tables[21])[120..]);
        sample.Data(264, 0, 0, 0x080000 | (int)member.Attributes);
        sample.Data(368, 0, 0, 0x110000); sample.Data(384, 1, 0, 0x120000); sample.Data(304, 16 + nativeSize);
        var field = reader.FieldDefinitions.Select(reader.GetFieldDefinition).Single(f => reader.StringComparer.Equals(f.Name, "Item"));
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(pe.Base + 8192 + 128, 0, pe.Base + 8192 + 336, 3, 0, 0, [], [], [], [[16], []], 30, 0, 0, TypeSizes: pe.Base + 8192 + 288));
            Assert.Equal(0, runtime.FieldOffset(0, 0));
            var signature = reader.GetBlobReader(field.Signature);
            Assert.Equal(6, signature.ReadByte());
            Assert.Equal(matches, StorageDeclarations.ReadType(ref signature, reader, m, runtime, 1));
            return 0;
        });
    }

    [Fact]
    public void ReportAnUnpairedShimPropertyWithoutLosingOtherMatches()
    {
        var sample = new BinarySample();
        sample.Tables[4].AddRange(BinarySample.Words(sample.Name("Value"), 0, -1, 0, 0x17000001));
        sample.Tables[19][66] = 1;
        var tree = CSharpSyntaxTree.ParseText("class Shim { public double Value => 0; public int Extra => 0; }");
        var source = CSharpCompilation.Create("Sample", [tree], [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        sample.Read((_, catalog) =>
        {
            var issues = DeclarationJoin.PropertyIssues(catalog, 0, source.GetTypeByMetadataName("Shim")!, "candidate",
                (method, index) => index < 0 ? method == null : method?.ReturnType.SpecialType == SpecialType.System_Double);
            Assert.Equal("Unexpected candidate property: Shim.Extra.", Assert.Single(issues));
            return 0;
        });
    }

    static IAssemblySymbol Import(string source)
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true, metadataImportOptions: MetadataImportOptions.All);
        var compilation = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText(source)], [core], options);
        using var buffer = new MemoryStream();
        Assert.True(compilation.Emit(buffer).Success);
        var file = MetadataReference.CreateFromImage(buffer.ToArray());
        var context = CSharpCompilation.Create("Reader", references: [core, file], options: options);
        return (IAssemblySymbol)context.GetAssemblyOrModuleSymbol(file)!;
    }

    static void PairGeneric(BinarySample sample, string source, int owner)
    {
        var assembly = Import(source);
        var reader = assembly.Modules.Single().GetMetadata()!.GetMetadataReader();
        sample.Read((pe, metadata) =>
        {
            var runtime = new RuntimeTypes(pe, metadata, new(0, 0, pe.Base + 8192 + 1840, 8, 0, 0, [], [], [], [], 30, 0, 0));
            DeclarationJoin.Pair(metadata, Assert.Single(metadata.Images), owner, runtime, assembly, reader, [], []);
            return 0;
        });
    }

    [Fact]
    public void RejectDifferentTypeArityWithoutAMetadataNameSuffix()
    {
        var sample = BinarySample.NestedGeneric();
        sample.Set(19, 0, sample.Name("Outer"));
        var error = Assert.Throws<InvalidDataException>(() => PairGeneric(sample, "public static class Outer { }", 0));
        Assert.Equal("Type arity differs for Outer.", error.Message);
    }

    [Fact]
    public void PlaceFixedBufferNameBeforeEnclosingGenericArguments()
    {
        var assembly = Import("public class Outer<T> { public unsafe struct Packet<U> { public fixed byte Bytes[8]; } }");
        var packet = assembly.GetTypeByMetadataName("Outer`1+Packet`1")!;
        var field = Assert.Single(packet.GetMembers("Bytes").OfType<IFieldSymbol>());
        Assert.Equal("Outer`1+Packet`1+<Bytes>e__FixedBuffer<!0,!1>", DeclarationJoin.NativeFieldType(field, positional: true));
        Assert.Equal("Outer`1+Packet`1+<Bytes>e__FixedBuffer<T,U>", DeclarationJoin.NativeFieldType(field));
    }

    [Theory]
    [InlineData("T", "R", null)]
    [InlineData("U", "R", "0x04000001")]
    [InlineData("object", "R", "0x04000001")]
    [InlineData("T", "T", "0x06000001")]
    public void PairNestedGenericMembersByParameterPosition(string fieldType, string resultType, string? unpairedToken)
    {
        var sample = BinarySample.NestedGeneric();
        sample.Set(12, 4, sample.Name("T"));
        sample.Set(12, 36, sample.Name("\u0001"));
        sample.Tables[19][88 + 68] = 1;
        sample.Tables[11].AddRange(BinarySample.Words(sample.Name("Value"), 7, 0x04000001));
        sample.Pointer(1896, 1984);
        sample.Data(1984, 2, 0, 0x130016);

        string source = $$"""
            public static class Outer<T> {
                public static class Inner<U> {
                    public static {{fieldType}} Value;
                    public static {{resultType}} Read<R>(T[] items, U key) => default;
                }
            }
            """;
        if (unpairedToken == null) PairGeneric(sample, source, 1);
        else
        {
            var error = Assert.Throws<InvalidDataException>(() => PairGeneric(sample, source, 1));
            Assert.Equal($"Unpaired declaration: Sample.dll!{unpairedToken}.", error.Message);
        }
    }

    [Fact]
    public void MatchEventStorageHiddenFromTheSymbolList()
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Publisher"));
        sample.Tables[19].AddRange(sample.Tables[19].ToArray());
        sample.Set(19, 88, sample.Name("Signal"));
        sample.Set(19, 172, 0x02000002);
        sample.Tables[19][64] = 2;
        sample.Tables[19][68] = sample.Tables[19][70] = 1;
        sample.Tables[19][152] = 0;
        sample.Set(20, 12, 2);
        int name = sample.Name("Changed");
        sample.Tables[3].AddRange(BinarySample.Words(name, 3, 0, 1, -1, 0x14000001));
        sample.Tables[11].AddRange(BinarySample.Words(name, 3, 0x04000010));
        sample.Tables[5].AddRange(sample.Tables[5].ToArray());
        for (int i = 0; i < 2; i++)
        {
            int row = i * 32;
            sample.Set(5, row, sample.Name(i == 0 ? "add_Changed" : "remove_Changed"));
            sample.Set(5, row + 8, 4);
            sample.Set(5, row + 12, i);
            sample.Set(5, row + 20, 0x06000007 + i);
            sample.Set(5, row + 24, 0x896);
            sample.Tables[5][row + 30] = 1;
            sample.Tables[10].AddRange(BinarySample.Words(sample.Name("value"), 0x08000001 + i, 3));
        }
        foreach (var (i, offset) in new[] { 264, 368, 384, 704, 720 }.Index()) sample.Pointer(640 + i * 8, offset);
        sample.Data(704, 1, 0, 0x120011);
        sample.Data(720, 0, 0, 0x010000);
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var dll = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText("public delegate void Signal(); public static class Publisher { public static event Signal Changed; }")], [core], options);
        using var content = new MemoryStream();
        Assert.True(dll.Emit(content).Success);
        var reference = MetadataReference.CreateFromImage(content.ToArray());
        var context = CSharpCompilation.Create("Reader", references: [core, reference], options: options);
        using var dummy = new PEReader(new MemoryStream(content.ToArray()));
        sample.Read((pe, m) =>
        {
            var runtime = new RuntimeTypes(pe, m, new(0, 0, pe.Base + 8192 + 640, 5, 0, 0, [], [], [], [], 30, 0, 0));
            var result = DeclarationJoin.Pair(m, m.Images[0], 0, runtime, (IAssemblySymbol)context.GetAssemblyOrModuleSymbol(reference)!, dummy.GetMetadataReader(), [], []);
            Assert.Equal(2, result.Methods.Count);
            Assert.Empty(result.Type.GetMembers("Changed").OfType<IFieldSymbol>());
            return 0;
        });
    }

    [Fact]
    public void EmitIndexerWhenTheDefaultMemberNameIsMissing()
    {
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var source = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText("public class Table { public int this[int index] => index; }")], [core], options);
        using var content = new MemoryStream();
        Assert.True(source.Emit(content).Success);
        var bytes = content.ToArray();
        int attribute = bytes.AsSpan().IndexOf(new byte[] { 1, 0, 4, 73, 116, 101, 109, 0, 0 });
        Assert.True(attribute >= 0);
        bytes[attribute + 3] = (byte)'X';
        var file = MetadataReference.CreateFromImage(bytes);
        var context = CSharpCompilation.Create("Reader", references: [core, file], options: options);
        var type = ((IAssemblySymbol)context.GetAssemblyOrModuleSymbol(file)!).GetTypeByMetadataName("Table")!;
        Assert.False(Assert.Single(type.GetMembers().OfType<IPropertySymbol>()).IsIndexer);
        var generated = source.RemoveAllSyntaxTrees().AddSyntaxTrees(Declarations.Source(type));
        Assert.True(generated.Emit(Stream.Null).Success);
        Assert.True(Assert.Single(generated.GetTypeByMetadataName("Table")!.GetMembers().OfType<IPropertySymbol>()).IsIndexer);
    }

    [Theory]
    [InlineData("0x06000001", true)]
    [InlineData("0x06000002", false)]
    public void PairNestedMemberWithoutUsingTheDummyRow(string token, bool matches)
    {
        var sample = new BinarySample();
        sample.Set(19, 0, sample.Name("Outer"));
        sample.Tables[19].AddRange(sample.Tables[19].ToArray());
        sample.Tables[19][64] = 0;
        sample.Set(19, 88, sample.Name("Inner"));
        sample.Set(19, 100, 1);
        sample.Set(19, 116, 0x182);
        sample.Set(19, 172, 0x02000002);
        sample.Set(5, 4, 1);
        sample.Set(20, 12, 2);
        string source = $$"""
            namespace Il2CppDummyDll { public sealed class TokenAttribute : System.Attribute { public string Token; } }
            public static class Outer {
                public static class Inner {
                    [Il2CppDummyDll.Token(Token = "{{token}}")]
                    public static double Read() => 1;
                }
            }
            """;
        var core = MetadataReference.CreateFromFile(typeof(object).Assembly.Location);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, metadataImportOptions: MetadataImportOptions.All);
        var compilation = CSharpCompilation.Create("Sample", [CSharpSyntaxTree.ParseText(source)], [core], options);
        using var buffer = new MemoryStream();
        Assert.True(compilation.Emit(buffer).Success);
        var file = MetadataReference.CreateFromImage(buffer.ToArray());
        var context = CSharpCompilation.Create("Reader", references: [core, file], options: options);
        var assembly = (IAssemblySymbol)context.GetAssemblyOrModuleSymbol(file)!;
        using var dummy = new PEReader(new MemoryStream(buffer.ToArray()));
        sample.Read((pe, metadata) =>
        {
            var runtime = new RuntimeTypes(pe, metadata, new(0, 0, pe.Base + 8192 + 336, 3, 0, 0, [], [], [], [], 30, 0, 0));
            var used = new HashSet<int>();
            var image = Assert.Single(metadata.Images);
            var outer = DeclarationJoin.Pair(metadata, image, 0, runtime, assembly, dummy.GetMetadataReader(), [], used);
            Assert.DoesNotContain("Il2CppDummyDll", Declarations.Source(outer.Type).ToString());
            if (!matches) Assert.Throws<InvalidDataException>(() => DeclarationJoin.Pair(metadata, image, 1, runtime, assembly, dummy.GetMetadataReader(), [], used));
            else
            {
                var inner = DeclarationJoin.Pair(metadata, image, 1, runtime, assembly, dummy.GetMetadataReader(), [], used);
                Assert.NotEqual(metadata.Types[1].Token, (uint)inner.Type.MetadataToken);
                var paired = Assert.Single(inner.Methods);
                Assert.Equal(0, paired.Index);
                Assert.NotEqual(metadata.Methods[0].Token, (uint)paired.Member.MetadataToken);
            }
            return 0;
        });
    }
}
