using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class NativeAssemblyContractsTests
{
    [Fact]
    public void KeepCoreWithoutEnumUnchanged()
    {
        NativeCoreCliTests.Create().Read((pe, catalog) =>
        {
            int index = Array.FindIndex(catalog.Types, t => t.Name == "Enum");
            catalog.Types[index] = catalog.Types[index] with { Name = "OtherBase" };
            var runtime = new RuntimeTypes(pe, catalog, Registrations.Find(pe, catalog));
            var core = catalog.Images[1];
            Assert.Equal(NativeAssembly.Emit(core, catalog, runtime), NativeAssembly.EmitCompilerReference(core, catalog, runtime));
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddOnlyTheMissingConstructorOverload(bool stringConstructor)
    {
        NativeCoreCliTests.Create().Read((pe, catalog) =>
        {
            int owner = Array.FindIndex(catalog.Types, t => t.Name == "RefSafetyRulesAttribute");
            var t = catalog.Types[owner];
            catalog.Types[owner] = t with { Namespace = "System.Reflection", Name = "DefaultMemberAttribute" };
            if (stringConstructor)
            {
                int parameter = catalog.Methods[t.Methods.Start].Parameters.Start;
                catalog.Parameters[parameter] = catalog.Parameters[parameter] with { Type = catalog.Types.Single(t => t.Name == "String").Self };
            }
            var runtime = new RuntimeTypes(pe, catalog, Registrations.Find(pe, catalog));
            byte[][] Constructors(byte[] bytes)
            {
                using var output = new PEReader(new MemoryStream(bytes));
                var reader = output.GetMetadataReader();
                var type = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(d => reader.GetString(d.Name) == "DefaultMemberAttribute");
                return type.GetMethods().Select(h => reader.GetBlobBytes(reader.GetMethodDefinition(h).Signature)).ToArray();
            }
            var raw = Constructors(NativeAssembly.Emit(catalog.Images[1], catalog, runtime));
            var enriched = Constructors(NativeAssembly.EmitCompilerReference(catalog.Images[1], catalog, runtime));
            Assert.Single(raw);
            Assert.Equal(stringConstructor ? 1 : 2, enriched.Length);
            Assert.Equal(raw[0], enriched[0]);
            Assert.Equal(new byte[] { 0x20, 1, 1, 14 }, enriched[^1]);
            return 0;
        });
    }

    [Fact]
    public void SupplyNamedAttributeGetterOnlyToTheCompiler()
    {
        var sample = NativeCoreCliTests.Create();
        sample.Set(19, 12 * 88, sample.Name("NoteAttribute"));
        sample.Set(19, 12 * 88 + 64, 0x10001);
        sample.Set(5, 64, sample.Name("set_Count"));
        sample.Set(5, 88, 0x886);
        sample.Tables[4].AddRange(BinarySample.Words(sample.Name("Count"), -1, 0, 0, 0x17000001));
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, Registrations.Find(pe, catalog));
            var image = catalog.Images[1];
            static bool HasGetter(byte[] bytes)
            {
                using var pe = new PEReader(new MemoryStream(bytes));
                var reader = pe.GetMetadataReader();
                return !reader.PropertyDefinitions.Select(reader.GetPropertyDefinition).Single(p => reader.GetString(p.Name) == "Count").GetAccessors().Getter.IsNil;
            }
            Assert.False(HasGetter(NativeAssembly.Emit(image, catalog, runtime)));
            Assert.True(HasGetter(NativeAssembly.EmitCompilerReference(image, catalog, runtime)));
            return 0;
        });
    }

    [Fact]
    public void CompileLayoutAndMethodFlagsWithoutChangingNativeDeclarations()
    {
        var sample = NativeCoreCliTests.Create();
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, Registrations.Find(pe, catalog));
            var core = catalog.Images[1];
            foreach (string name in new[] { "Attribute", "RefSafetyRulesAttribute" })
            {
                int index = Array.FindIndex(catalog.Types, t => t.Name == name);
                catalog.Types[index] = catalog.Types[index] with { Name = "Other" + name };
            }
            var raw = NativeAssembly.Emit(core, catalog, runtime);
            var reference = NativeAssembly.EmitCompilerReference(core, catalog, runtime);
            Assert.Equal(raw, NativeAssembly.Emit(core, catalog, runtime));
            using var original = new PEReader(new MemoryStream(raw));
            var reader = original.GetMetadataReader();
            Assert.DoesNotContain(reader.TypeDefinitions, h => reader.GetString(reader.GetTypeDefinition(h).Name) == "StructLayoutAttribute");
            const string source = """
                using System.Runtime.CompilerServices;
                using System.Runtime.InteropServices;
                [assembly: System.Reflection.AssemblyVersion("1.2.3.4")]
                [System.AttributeUsage(System.AttributeTargets.Method | System.AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
                public sealed class LabelAttribute : System.Attribute { }
                [StructLayout(LayoutKind.Explicit, Pack = 2, Size = 8, CharSet = CharSet.Unicode)]
                public struct Cell {
                    [FieldOffset(0)] public int Value;
                    public int this[int index] { [MethodImpl((MethodImplOptions)8)] get { return Value; } }
                }
                public static class Cells { public static int Read(this Cell cell) => cell.Value; }
                """;
            var compilation = CSharpCompilation.Create("Cells", [CSharpSyntaxTree.ParseText(source)], [MetadataReference.CreateFromImage(reference)], new(OutputKind.DynamicallyLinkedLibrary));
            using var stream = new MemoryStream();
            var result = compilation.Emit(stream);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            stream.Position = 0;
            using var output = new PEReader(stream);
            var built = output.GetMetadataReader();
            var marker = built.GetCustomAttribute(Assert.Single(built.GetModuleDefinition().GetCustomAttributes()));
            var ctor = built.GetMemberReference((MemberReferenceHandle)marker.Constructor);
            Assert.Equal("RefSafetyRulesAttribute", built.GetString(built.GetTypeReference((TypeReferenceHandle)ctor.Parent).Name));
            return 0;
        });
    }

    [Fact]
    public void CompileDefaultInterfaceImplementationAndInParameterContract()
    {
        var sample = NativeCoreCliTests.Create();
        sample.Read((pe, catalog) =>
        {
            var runtime = new RuntimeTypes(pe, catalog, Registrations.Find(pe, catalog));
            var reference = NativeAssembly.EmitCompilerReference(catalog.Images[1], catalog, runtime);
            const string source = """
                public interface IFeature
                {
                    int Compute() { return 1; }
                }
                public struct Impl : IFeature
                {
                    public int Read(in int value) => value;
                }
                """;
            var compilation = CSharpCompilation.Create("Features", [CSharpSyntaxTree.ParseText(source)], [MetadataReference.CreateFromImage(reference)], new(OutputKind.DynamicallyLinkedLibrary));
            var result = compilation.Emit(Stream.Null);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            using var peRef = new PEReader(new MemoryStream(reference));
            var reader = peRef.GetMetadataReader();
            Assert.Contains(reader.TypeDefinitions, h => reader.GetString(reader.GetTypeDefinition(h).Name) == "RuntimeFeature");
            Assert.Contains(reader.TypeDefinitions, h => reader.GetString(reader.GetTypeDefinition(h).Name) == "InAttribute");
            return 0;
        });
    }
}
