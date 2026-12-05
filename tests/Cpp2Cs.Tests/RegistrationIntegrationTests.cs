using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Cpp2Cs.Tests;

public class RegistrationIntegrationTests
{
    const string source = """
        namespace System {
            public class Object { }
            public abstract class ValueType { }
            public abstract class Array { }
            public struct Int32 { }
            public struct IntPtr { }
            public struct Boolean { }
            public struct Void { }
            public sealed class String { }
            public abstract class Delegate { }
            public abstract class MulticastDelegate : Delegate { }
            public abstract class Attribute { }
            public abstract class Enum : ValueType { }
            public enum AttributeTargets { All = 32767 }
            public sealed class AttributeUsageAttribute : Attribute {
                public AttributeUsageAttribute(AttributeTargets targets) { }
                public bool AllowMultiple { get => false; set { } }
                public bool Inherited { get => false; set { } }
            }
            public class Exception { }
            public class NotImplementedException : Exception { }
            public interface IAsyncResult { }
            public delegate void AsyncCallback(IAsyncResult result);
        }
        namespace System.Runtime.InteropServices {
            public enum LayoutKind { Sequential, Explicit = 2, Auto = 3 }
            public enum CharSet { Ansi = 2, Unicode = 3, Auto = 4 }
            public sealed class StructLayoutAttribute : System.Attribute {
                public StructLayoutAttribute(LayoutKind kind) { }
                public CharSet CharSet;
                public int Pack;
                public int Size;
            }
        }
        public delegate int ReadValue(int[] record);
        public class Capture { public int Index; public int Read(int[] record) => record[Index]; }
        public static class RecordSerializer { public static void Register(string key, ReadValue value) { } static RecordSerializer() { } }
        """;

    [Fact]
    public void VerifyRegistrationOrderAndKeepAnUnresolvedTableOpen()
    {
        var compilation = CSharpCompilation.Create("Readers", [CSharpSyntaxTree.ParseText(source)], options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true));
        using var bytes = new MemoryStream();
        var emit = compilation.Emit(bytes, options: new Microsoft.CodeAnalysis.Emit.EmitOptions(runtimeMetadataVersion: "v4.0.30319"));
        Assert.True(emit.Success, string.Join('\n', emit.Diagnostics));
        var sample = new BinarySample();
        Array.Resize(ref sample.Image, 21504);
        const int text = 17408;
        BinarySample.Put(sample.Image, 400, 4096); BinarySample.Put(sample.Image, 404, 0x5000); BinarySample.Put(sample.Image, 408, 4096); BinarySample.Put(sample.Image, 412, text);
        BinarySample.Put(sample.Image, 440, 12288); BinarySample.Put(sample.Image, 448, 12288); BinarySample.Put(sample.Image, 208, 0x6000);
        var textHeader = sample.Image.AsSpan(392,40).ToArray();
        sample.Image.AsSpan(432,40).CopyTo(sample.Image.AsSpan(392)); textHeader.CopyTo(sample.Image,432);
        BinarySample.Put(sample.Image,156,4096); BinarySample.Put(sample.Image,160,12288); BinarySample.Put(sample.Image,172,0x5000);
        sample.Image[text + 0x900] = 0xc3;
        BinarySample.Put(sample.Image, 264, 0x2300); BinarySample.Put(sample.Image, 268, 64);
        sample.Data(768 + 20, 1, 1, 0x2360, 0x2368, 0x2370); sample.Data(864, 0x5900); sample.Data(872, 0x2380);
        "il2cpp_object_new\0"u8.CopyTo(sample.Image.AsSpan(1024 + 896));
        using var original = new PEReader(new MemoryStream(bytes.ToArray()));
        var reader = original.GetMetadataReader();
        var names = new CallNames(reader);
        var types = reader.TypeDefinitions.Skip(1).ToArray();
        var typeIndices = types.Index().ToDictionary(p => names.GetTypeFromDefinition(reader,p.Item,0), p => p.Index);
        int Type(string name) => typeIndices[name];
        int count = types.Length;
        typeIndices.Add("System.Int32[]", count);
        sample.Pointer(1200 + 8*count++, 5200);
        sample.Pointer(5200,1504 + Type("System.Int32")*16); sample.Data(5208,0x1d0000);
        sample.Word(176, (uint)count); sample.Pointer(184, 1200);
        sample.Word(208, (uint)types.Length); sample.Pointer(216, 2200); sample.Word(224, (uint)types.Length); sample.Pointer(232, 2500);
        sample.Word(48, (uint)reader.MethodDefinitions.Count); sample.Pointer(56, 3200);
        "Readers.dll\0"u8.CopyTo(sample.Image.AsSpan(1104));
        sample.Set(20, 0, sample.Name("Readers.dll")); sample.Set(20, 12, types.Length); sample.Set(21, 16, sample.Name("Readers"));
        sample.Tables[5].Clear(); sample.Tables[19].Clear();
        int methodIndex = 0, fieldIndex = 0, propertyIndex = 0, parameterIndex = 0, target = 0;
        string key = "";
        foreach (var (i,h) in types.Index())
        {
            var t = reader.GetTypeDefinition(h);
            string name = reader.GetString(t.Name), space = reader.GetString(t.Namespace);
            int descriptor = 1504 + i*16;
            sample.Pointer(1200 + 8*i, descriptor); sample.Pointer(2500 + 8*i, 304);
            int kind = name switch { "Int32" => 8, "IntPtr" => 24, "Boolean" => 2, "Void" => 1, "String" => 14, "Object" => 28, _ => 18 };
            sample.Data(descriptor, i, 0, kind << 16);
            int parent = t.BaseType.IsNil ? -1 : MetadataTokens.GetRowNumber(t.BaseType) - 2;
            sample.Tables[19].AddRange(BinarySample.Words(sample.Name(name), sample.Name(space), i, -1, parent, -1, -1, (int)t.Attributes, fieldIndex, methodIndex, 0, propertyIndex, 0, 0, 0, 0, t.GetMethods().Count | t.GetProperties().Count << 16, t.GetFields().Count, 0, 0, 0, MetadataTokens.GetToken(h)));
            foreach (var p in t.GetProperties())
            {
                var property = reader.GetPropertyDefinition(p);
                var access = property.GetAccessors();
                int Index(MethodDefinitionHandle h) => h.IsNil ? -1 : MetadataTokens.GetRowNumber(h) - methodIndex - 1;
                sample.Tables[4].AddRange(BinarySample.Words(sample.Name(reader.GetString(property.Name)), Index(access.Getter), Index(access.Setter), (int)property.Attributes, MetadataTokens.GetToken(p)));
                propertyIndex++;
            }
            if (t.GetFields().Count != 0) sample.Pointer(2200 + i*8, 3000 + 4*fieldIndex);
            foreach (var f in t.GetFields())
            {
                var field = reader.GetFieldDefinition(f);
                int fieldType = Type(field.DecodeSignature(names,default));
                if (field.Attributes.HasFlag(System.Reflection.FieldAttributes.Static))
                {
                    int descriptorIndex = count++;
                    sample.Pointer(1200 + descriptorIndex*8, 6000 + descriptorIndex*16);
                    sample.Data(6000 + descriptorIndex*16,fieldType,0,(0x11 << 16) | (int)field.Attributes);
                    fieldType = descriptorIndex;
                }
                sample.Tables[11].AddRange(BinarySample.Words(sample.Name(reader.GetString(field.Name)), fieldType, MetadataTokens.GetToken(f)));
                sample.Data(3000 + 4*fieldIndex++,16);
            }
            foreach (var m in t.GetMethods())
            {
                var method = reader.GetMethodDefinition(m); string member = reader.GetString(method.Name);
                var signature = method.DecodeSignature(names,default);
                int entry = (name,member) switch { ("RecordSerializer",".cctor") => 0x5100, ("Object",".ctor") => 0x5840, ("Capture",".ctor") => 0x5800, ("Capture","Read") => 0x5810, ("ReadValue",".ctor") => 0x5820, ("RecordSerializer","Register") => 0x5830, _ => 0 };
                if (entry != 0) { sample.Word(3200 + methodIndex*8, BinarySample.Base + (uint)entry); sample.Image[text + entry - 0x5000] = 0xc3; }
                if (entry == 0x5810) target = 3200 + methodIndex*8;
                if (entry == 0x5100) key = $"Readers.dll!0x{MetadataTokens.GetToken(m):X8}";
                sample.Tables[5].AddRange(BinarySample.Words(sample.Name(member),i,Type(signature.ReturnType),parameterIndex,-1,MetadataTokens.GetToken(m),(int)method.Attributes | (int)method.ImplAttributes << 16,65535 | signature.ParameterTypes.Length << 16));
                foreach (var (position, formal) in signature.ParameterTypes.Index())
                {
                    var p = method.GetParameters().FirstOrDefault(p => reader.GetParameter(p).SequenceNumber == position + 1);
                    sample.Tables[10].AddRange(BinarySample.Words(sample.Name(p.IsNil ? "argument" + position : reader.GetString(reader.GetParameter(p).Name)),0x08000001 + parameterIndex,Type(formal)));
                    parameterIndex++;
                }
                methodIndex++;
            }
        }
        sample.Word(176,(uint)count);
        sample.Word(4096, 0x20000001u + 2u*(uint)Type("Capture")); sample.Word(4112, 0x20000001u + 2u*(uint)Type("ReadValue"));
        for (int n = 0; n < 8; n++)
        {
            sample.Tables[0].AddRange(BinarySample.Words(4,4*n)); sample.Tables[1].AddRange(System.Text.Encoding.ASCII.GetBytes("key" + n)); sample.Word(4352 + n*8, 0xa0000001u + (uint)n*2);
        }
        new byte[] { 0x48, 0x63, 0x41, 0x10, 0x8b, 0x44, 0x82, 0x20, 0xc3 }.CopyTo(sample.Image, text + 0x810);
        RegistrationTableTests.ReaderCode(0x5100,0x3000,0x5800,0x5810,0x5820,0x5830,0x5900).CopyTo(sample.Image,text + 256);
        sample.Files((binary,metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string dummy = Directory.CreateDirectory(Path.Combine(root,"dummy")).FullName;
            File.WriteAllBytes(Path.Combine(dummy,"Readers.dll"), bytes.ToArray());
            string workspace = Path.Combine(root,"work");
            int Run(string verb) => Program.Main([verb,"--binary",binary,"--metadata",metadata,"--dummy",dummy,"--out",workspace]);
            Assert.Equal(2,Run("lift"));
            string file = Path.Combine(workspace,"src","Readers.dll","RecordSerializer.cs");
            Assert.True(File.Exists(file));
            // Both constructors must return for the registration calls to be reachable.
            foreach (string type in new[] { "Object", "Capture" })
            {
                string path = Path.Combine(Path.GetDirectoryName(file)!, type + ".cs");
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(path)).GetRoot();
                var ctor = tree.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax>().Single();
                File.WriteAllText(path, tree.ReplaceNode(ctor, ctor.WithBody(SyntaxFactory.Block())).ToFullString());
            }
            string body = File.ReadAllText(file);
            var calls = body.Split('\n').Where(l => l.Contains("@Register(\"key")).ToArray();
            Assert.Equal(8,calls.Length);
            for (int n = 0; n < calls.Length; n++)
            {
                Assert.Contains($"_recovered{2*n}.@Index = {n};",body);
                Assert.Contains($"_recovered{2*n}.@Read",body);
                Assert.Contains($"\"key{n}\", _recovered{2*n+1}",calls[n]);
            }
            Assert.Equal(2,Run("verify"));
            Review Item() => Assert.Single(Reports.Load<Report>(Path.Combine(workspace,"needs-review.json")).Items, i => i.Method == key);
            Assert.Empty(Item().Findings);
            File.WriteAllText(file,body.Replace("_recovered6.@Index = 3;","_recovered6.@Index = 2;"));
            Assert.Equal(2,Run("verify"));
            Assert.Contains(Item().Findings,f => f.Code == "DELEGATE_ORDER_MISMATCH");
            var syntax = CSharpSyntaxTree.ParseText(body).GetRoot();
            var constructor = syntax.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax>().Single();
            var statements = constructor.Body!.Statements;
            int groupSize = statements.Count / 8;
            var swapped = statements.Skip(groupSize).Take(groupSize).Concat(statements.Take(groupSize)).Concat(statements.Skip(2*groupSize));
            File.WriteAllText(file,syntax.ReplaceNode(constructor.Body, constructor.Body.WithStatements(SyntaxFactory.List(swapped))).ToFullString());
            string enumFile = Path.Combine(workspace,"src","Readers.dll","AttributeTargets.cs");
            File.WriteAllText(enumFile,File.ReadAllText(enumFile).Replace("32767","32766"));
            Assert.Equal(2,Run("verify"));
            Assert.Contains(Item().Findings,f => f.Code == "DELEGATE_ORDER_MISMATCH");
            Assert.Contains(Reports.Load<Report>(Path.Combine(workspace,"needs-review.json")).Items.SelectMany(i => i.Findings),f => f.Code == "META_ENUM_VALUE");
            sample.Word(target,0); File.WriteAllBytes(binary,sample.Image); workspace = Path.Combine(root,"unresolved");
            Assert.Equal(2,Run("lift"));
            Assert.NotNull(Item().Draft);
            Assert.NotEmpty(Item().Unresolved);
            string pending = File.ReadAllText(Path.Combine(workspace,"src","Readers.dll","RecordSerializer.cs"));
            Assert.DoesNotContain("key0",pending);
            Assert.Contains("throw new global::System.NotImplementedException",pending);
            Assert.Equal(2,Run("verify"));
            Assert.NotNull(Item().Draft);
            return 0;
        });
    }
}
