using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Cpp2Cs;

sealed partial class NativeAssembly
{
    AssemblyReferenceHandle framework;
    readonly Dictionary<string, TypeReferenceHandle> primitives = [];

    EntityHandle Primitive(string name)
    {
        if (primitives.TryGetValue(name, out var handle)) return handle;
        int core = Array.FindIndex(catalog.Assemblies, a => a.Name is "mscorlib" or "System.Private.CoreLib");
        if (core < 0) core = Array.FindIndex(catalog.Assemblies, a => a.Name == "System.Runtime");
        if (framework.IsNil)
        {
            if (core >= 0) framework = Reference(core);
            else
            {
                // A stripped catalog can omit the core library. Use the CLI target contract.
                var contract = Assembly.Load("System.Runtime").GetName();
                framework = builder.AddAssemblyReference(Text(contract.Name!), contract.Version!, default, builder.GetOrAddBlob(contract.GetPublicKeyToken()!), 0, default);
            }
        }
        return primitives[name] = builder.AddTypeReference(framework, Text("System"), Text(name[7..]));
    }

    EntityHandle TypeHandle(int native)
    {
        var s = runtime.DeclarationSignature(native);
        if (s.Code is 0x11 or 0x12) return Definition(s.Definition);
        if (s.Code is >= 1 and <= 14 or 0x16 or 0x18 or 0x19 or 0x1c) return s.Definition >= 0 ? Definition(s.Definition) : Primitive(runtime.Type(native));
        return TypeSpecification(s);
    }

    TypeSpecificationHandle TypeSpecification(StorageType s)
    {
        var sig = new BlobBuilder();
        WriteType(sig, s);
        var blob = builder.GetOrAddBlob(sig);
        if (specifications.TryGetValue(blob, out var handle)) return handle;
        return specifications[blob] = builder.AddTypeSpecification(blob);
    }

    void WriteType(BlobBuilder sig, StorageType s)
    {
        sig.WriteByte(s.Code);
        switch (s.Code)
        {
            case >= 1 and <= 14 or 0x16 or 0x18 or 0x19 or 0x1c: break;
            case 0x11 or 0x12: sig.WriteCompressedInteger(CodedIndex.TypeDefOrRef(Definition(s.Definition))); break;
            case 0x13 or 0x1e: sig.WriteCompressedInteger(s.Definition); break;
            case 0x0f or 0x10 or 0x1d: WriteType(sig, s.Arguments![0]); break;
            case 0x14:
                WriteType(sig, s.Arguments![0]);
                sig.WriteCompressedInteger(s.Rank);
                sig.WriteCompressedInteger(s.Sizes!.Length);
                foreach (int size in s.Sizes) sig.WriteCompressedInteger(size);
                sig.WriteCompressedInteger(s.LowerBounds!.Length);
                foreach (int bound in s.LowerBounds) sig.WriteCompressedSignedInteger(bound);
                break;
            case 0x15:
                WriteType(sig, new((byte)((catalog.Types[s.Definition].Bits & 1) == 0 ? 0x12 : 0x11), s.Definition));
                sig.WriteCompressedInteger(s.Arguments!.Length);
                foreach (var arg in s.Arguments) WriteType(sig, arg);
                break;
            default: throw Invalid("signature element");
        }
    }

    readonly Dictionary<int, HashSet<uint>> readOnlyParamsByImage = [];
    EntityHandle inAttribute;

    HashSet<uint> ReadOnlyParams(int imageIndex)
    {
        if (readOnlyParamsByImage.TryGetValue(imageIndex, out var cached)) return cached;
        HashSet<uint> found = [];
        var declaringImage = catalog.Images[imageIndex];
        if (declaringImage.AttributeCount > 0 && catalog.Version >= 29)
        {
            var ranges = catalog.AttributeRanges(declaringImage);
            for (int r = 0; r < ranges.Count; r++)
            {
                var data = catalog.AttributeData(ranges.Start + r, out uint token);
                if (token >> 24 != 8) continue;
                var reader = new NativeAttributes.Reader(data);
                int count = reader.Count();
                if (count > reader.Remaining / 4) continue;
                var indices = reader.Take(count * 4);
                for (int i = 0; i < count; i++)
                {
                    uint raw = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(indices[(4 * i)..]);
                    if (!catalog.TryDecodeAttributeConstructor(raw, out int method, out bool isSpec)) continue;
                    if (isSpec)
                    {
                        if ((uint)method >= catalog.MethodSpecs.Length) continue;
                        method = catalog.MethodSpecs[method].Method;
                    }
                    if ((uint)method >= catalog.Methods.Length) continue;
                    var owner = catalog.Types[catalog.Methods[method].Owner];
                    if (owner is { Name: "IsReadOnlyAttribute", Namespace: "System.Runtime.CompilerServices" })
                    {
                        found.Add(token);
                        break;
                    }
                }
            }
        }
        return readOnlyParamsByImage[imageIndex] = found;
    }

    EntityHandle InAttributeHandle()
    {
        if (!inAttribute.IsNil) return inAttribute;
        if (contractTypes.TryGetValue(Interop + "InAttribute", out var contract)) return inAttribute = contract;
        int found = Array.FindIndex(catalog.Types, t => t is { Name: "InAttribute", Namespace: "System.Runtime.InteropServices" });
        if (found >= 0) return inAttribute = Definition(found);
        Primitive("System.Object");
        return inAttribute = builder.AddTypeReference(framework, Text("System.Runtime.InteropServices"), Text("InAttribute"));
    }

    BlobHandle MethodSignature(MethodRow method)
    {
        var sig = new BlobBuilder();
        sig.WriteByte((byte)(((method.Flags & 16) == 0 ? 32 : 0) | (method.Container >= 0 ? 16 : 0)));
        if (method.Container >= 0) sig.WriteCompressedInteger(catalog.Containers[method.Container].Parameters.Count);
        sig.WriteCompressedInteger(method.Parameters.Count);
        WriteType(sig, runtime.DeclarationSignature(method.Result));
        bool isVirtual = (method.Flags & (ushort)MethodAttributes.Virtual) != 0;
        var readOnlyParams = isVirtual ? ReadOnlyParams(catalog.TypeImages[method.Owner]) : null;
        foreach (int i in Indices(method.Parameters))
        {
            var p = catalog.Parameters[i];
            var type = runtime.DeclarationSignature(p.Type);
            if (isVirtual && type.Code == 0x10 && readOnlyParams!.Contains(p.Token))
            {
                sig.WriteByte(0x1f);
                sig.WriteCompressedInteger(CodedIndex.TypeDefOrRef(InAttributeHandle()));
            }
            WriteType(sig, type);
        }
        return builder.GetOrAddBlob(sig);
    }

    bool IsAttribute(int index)
    {
        HashSet<int> seen = [];
        while (seen.Add(index) && seen.Count <= 128)
        {
            var type = catalog.Types[index];
            if (type.Name == "Attribute" && type.Namespace == "System" && catalog.Assemblies[catalog.Images[catalog.TypeImages[index]].Assembly].Name is "mscorlib" or "System.Private.CoreLib") return true;
            if (type.Parent < 0 || runtime.DeclarationSignature(type.Parent) is not { Code: 0x12 or 0x15, Definition: int parent }) break;
            index = parent;
        }
        return false;
    }

    bool NeedsGetter(TypeRow t, PropertyRow p) => p.Get < 0 && p.Set >= 0 && catalog.Methods[t.Methods.Start + p.Set] is { Parameters.Count: 1 } setter && (setter.Flags & 23) == 6;

    public static bool NeedsAttributeGetters(ImageRow image, Metadata catalog, RuntimeTypes runtime)
    {
        var assembly = new NativeAssembly(image, catalog, runtime);
        return Indices(image.Types).Any(i => Indices(catalog.Types[i].Properties).Any(p => assembly.NeedsGetter(catalog.Types[i], catalog.Properties[p])) && assembly.IsAttribute(i));
    }

    void AddAccessors(TypeDefinitionHandle owner, TypeRow t, bool addGetters)
    {
        void Associate(EntityHandle member, MethodSemanticsAttributes kind, int offset)
        {
            if (offset >= 0) semantics.Add((member, kind, (MethodDefinitionHandle)methods[t.Methods.Start + offset]));
        }
        foreach (int i in Indices(t.Properties))
        {
            var p = catalog.Properties[i];
            int accessor = p.Get >= 0 ? p.Get : p.Set;
            if (accessor < 0) throw Invalid("property without an accessor");
            var m = catalog.Methods[t.Methods.Start + accessor];
            int count = m.Parameters.Count - (p.Get < 0 ? 1 : 0);
            if (count < 0) throw Invalid("property setter without a value");
            var sig = new BlobBuilder();
            sig.WriteByte((byte)((m.Flags & 16) == 0 ? 0x28 : 8));
            sig.WriteCompressedInteger(count);
            WriteType(sig, runtime.DeclarationSignature(p.Get >= 0 ? m.Result : catalog.Parameters[m.Parameters.Start + count].Type));
            foreach (int j in Indices(new(m.Parameters.Start, count))) WriteType(sig, runtime.DeclarationSignature(catalog.Parameters[j].Type));
            var property = builder.AddProperty((PropertyAttributes)p.Flags, Text(p.Name), builder.GetOrAddBlob(sig));
            parents.Add(p.Token, property);
            if (i == t.Properties.Start) builder.AddPropertyMap(owner, property);
            if (addGetters && NeedsGetter(t, p))
            {
                // C# requires a public getter for a named attribute property, even if the linker removed it.
                var getter = new BlobBuilder();
                getter.WriteByte(0x20);
                getter.WriteByte(0);
                WriteType(getter, runtime.DeclarationSignature(catalog.Parameters[m.Parameters.Start].Type));
                var handle = builder.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.SpecialName | MethodAttributes.HideBySig, MethodImplAttributes.IL,
                    Text("get_" + p.Name), builder.GetOrAddBlob(getter), 0, MetadataTokens.ParameterHandle(Next(TableIndex.Param)));
                semantics.Add((property, MethodSemanticsAttributes.Getter, handle));
            }
            Associate(property, MethodSemanticsAttributes.Getter, p.Get);
            Associate(property, MethodSemanticsAttributes.Setter, p.Set);
        }
        foreach (int i in Indices(t.Events))
        {
            var e = catalog.Events[i];
            var handle = builder.AddEvent(0, Text(e.Name), TypeHandle(e.Type));
            parents.Add(e.Token, handle);
            if (i == t.Events.Start) builder.AddEventMap(owner, handle);
            Associate(handle, MethodSemanticsAttributes.Adder, e.Add);
            Associate(handle, MethodSemanticsAttributes.Remover, e.Remove);
            Associate(handle, MethodSemanticsAttributes.Raiser, e.Raise);
        }
    }
}
