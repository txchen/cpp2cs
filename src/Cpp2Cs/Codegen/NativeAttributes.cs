using System.Buffers.Binary;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Text;

namespace Cpp2Cs;

static class NativeAttributes
{
    internal sealed record Kind(byte Code, string? Name = null, Kind? Element = null);
    internal sealed record Value(Kind Type, BlobBuilder Bytes);
    static InvalidDataException Invalid() => new("Invalid or unsupported custom attribute data.");
    static readonly UTF8Encoding Utf8 = new(false, true);

    public static void Emit(MetadataBuilder builder, ImageRow image, Metadata catalog, RuntimeTypes runtime, Func<int, StorageType?, EntityHandle> constructor, Func<uint, EntityHandle> parent)
    {
        if (image.AttributeCount == 0) return;
        if (catalog.Version < 29)
        {
            // These ranges identify types. Native code supplies the constructors and values.
            catalog.ValidateAttributeTypes(image);
            return;
        }
        string AssemblyName(int definition)
        {
            var row = catalog.Assemblies[catalog.Images[catalog.TypeImages[definition]].Assembly];
            var name = new System.Reflection.AssemblyName { Name = row.Name, Version = row.Version, CultureName = row.Culture };
            Span<byte> token = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(token, row.PublicKeyToken);
            name.SetPublicKeyToken(row.PublicKeyToken == 0 ? [] : token.ToArray());
            return name.FullName;
        }
        (string Name, string? Assembly) Name(StorageType t)
        {
            if (t.Code is 0x11 or 0x12 or 0x15)
            {
                string name = runtime.Name(t.Definition);
                if (t.Code == 0x15) name += "[" + string.Join(",", t.Arguments!.Select(a => "[" + Qualified(a) + "]")) + "]";
                return (name, AssemblyName(t.Definition));
            }
            if (t.Code is 0x0f or 0x10)
            {
                var item = Name(t.Arguments![0]);
                return (item.Name + (t.Code == 0x0f ? "*" : "&"), item.Assembly);
            }
            if (t.Code is 0x1d or 0x14)
            {
                var item = Name(t.Arguments![0]);
                return (item.Name + (t.Code == 0x1d ? "[]" : t.Rank == 1 ? "[*]" : "[" + new string(',', t.Rank - 1) + "]"), item.Assembly);
            }
            string[] primitives = ["", "Void", "Boolean", "Char", "SByte", "Byte", "Int16", "UInt16", "Int32", "UInt32", "Int64", "UInt64", "Single", "Double", "String"];
            return ("System." + (t.Code switch { >= 1 and <= 14 => primitives[t.Code], 0x16 => "TypedReference", 0x18 => "IntPtr", 0x19 => "UIntPtr", 28 => "Object", _ => throw Invalid() }), t.Definition < 0 ? null : AssemblyName(t.Definition));
        }
        string Qualified(StorageType t)
        {
            var (name, assembly) = Name(t);
            return assembly == null ? name : name + ", " + assembly;
        }
        StorageType Storage(int i) => runtime.StorageSignature(i) ?? throw Invalid();
        Kind Declared(StorageType t, StorageType[]? arguments = null) => t.Code switch
        {
            >= 2 and <= 14 => new(t.Code), 28 => new(0x51),
            0x12 when runtime.Name(t.Definition) == "System.Type" => new(0x50),
            0x11 when (catalog.Types[t.Definition].Bits & 2) != 0 => new(0x55, Qualified(t), new(Storage(catalog.Types[t.Definition].Element).Code)),
            0x13 when arguments != null && (uint)t.Definition < arguments.Length => Declared(arguments[t.Definition]),
            0x1d => new(0x1d, Element: Declared(t.Arguments![0], arguments)), _ => throw Invalid()
        };
        Kind Expected(int type, StorageType[]? arguments) => arguments == null
            ? Declared(Storage(type)) : Declared(runtime.DeclarationSignature(type), arguments);
        List<(EntityHandle Parent, EntityHandle Constructor, BlobHandle Value)> attributes = [];
        var ranges = catalog.AttributeRanges(image);
        for (int r = 0; r < ranges.Count; r++)
        {
            var reader = new Reader(catalog.AttributeData(ranges.Start + r, out uint token));
            var owner = parent(token);
            if (owner.IsNil) throw Invalid();
            int count = reader.Count();
            if (count > reader.Remaining / 4) throw Invalid();
            var indices = reader.Take(count * 4);
            for (int i = 0; i < count; i++)
            {
                uint raw = BinaryPrimitives.ReadUInt32LittleEndian(indices[(4 * i)..]);
                if (!catalog.TryDecodeAttributeConstructor(raw, out int method, out bool isSpec)) throw Invalid();
                MethodSpec? spec = null;
                if (isSpec)
                {
                    if ((uint)method >= catalog.MethodSpecs.Length) throw Invalid();
                    spec = catalog.MethodSpecs[method];
                    if (spec.MethodInst != -1) throw Invalid();
                    method = spec.Method;
                }
                if ((uint)method >= catalog.Methods.Length || catalog.Methods[method] is not { Name: ".ctor", Container: < 0 } ctor || (ctor.Flags & 16) != 0) throw Invalid();
                var constructed = spec == null ? null : runtime.ConstructedType(ctor.Owner, spec.ClassInst);
                int args = reader.Count(), fields = reader.Count(), properties = reader.Count();
                if (args != ctor.Parameters.Count || (long)fields + properties > ushort.MaxValue) throw Invalid();
                var blob = new BlobBuilder();
                blob.WriteUInt16(1);
                for (int a = 0; a < args + fields + properties; a++)
                {
                    if (a == args) blob.WriteUInt16((ushort)(fields + properties));
                    var value = reader.Argument(i => Declared(Storage(i)), i => Qualified(runtime.DeclarationSignature(i)));
                    Kind expected;
                    var arguments = constructed?.Arguments;
                    if (a < args) expected = Expected(catalog.Parameters[ctor.Parameters.Start + a].Type, arguments);
                    else
                    {
                        int member = reader.Integer(), declaring = ctor.Owner;
                        if (member < 0)
                        {
                            member = ~member;
                            int ancestor = reader.Count();
                            if (catalog.Version == 108)
                            {
                                var baseSignature = runtime.DeclarationSignature(ancestor);
                                if (baseSignature.Code is not (0x12 or 0x15)) throw Invalid();
                                ancestor = baseSignature.Definition;
                                arguments = baseSignature.Arguments;
                            }
                            HashSet<int> path = [];
                            while (declaring != ancestor)
                            {
                                if (!path.Add(declaring) || catalog.Types[declaring].Parent is not (>= 0 and var baseType)) throw Invalid();
                                declaring = runtime.DeclarationSignature(baseType).Definition;
                                if ((uint)declaring >= catalog.Types.Length) throw Invalid();
                            }
                        }
                        var type = catalog.Types[declaring];
                        bool field = a < args + fields;
                        var rows = field ? type.Fields : type.Properties;
                        if ((uint)member >= rows.Count) throw Invalid();
                        int index = rows.Start + member;
                        string name;
                        if (field)
                        {
                            name = catalog.Fields[index].Name;
                            expected = Expected(catalog.Fields[index].Type, arguments);
                        }
                        else
                        {
                            var property = catalog.Properties[index];
                            if (property.Set < 0 || catalog.Methods[type.Methods.Start + property.Set].Parameters is not { Count: 1 } parameters) throw Invalid();
                            name = property.Name;
                            expected = Expected(catalog.Parameters[parameters.Start].Type, arguments);
                        }
                        blob.WriteByte(field ? (byte)0x53 : (byte)0x54);
                        WriteKind(blob, expected);
                        blob.WriteSerializedString(name);
                    }
                    WriteValue(blob, expected, value);
                }
                if (fields + properties == 0) blob.WriteUInt16(0);
                var handle = constructor(method, constructed);
                if (handle.IsNil) throw Invalid();
                attributes.Add((owner, handle, builder.GetOrAddBlob(blob)));
            }
            if (reader.Remaining != 0) throw Invalid();
        }
        foreach (var row in attributes.OrderBy(row => CodedIndex.HasCustomAttribute(row.Parent))) builder.AddCustomAttribute(row.Parent, row.Constructor, row.Value);
    }

    static void WriteKind(BlobBuilder blob, Kind type)
    {
        blob.WriteByte(type.Code);
        if (type.Code == 0x55) blob.WriteSerializedString(type.Name!);
        if (type.Code == 0x1d) WriteKind(blob, type.Element ?? throw Invalid());
    }

    internal static void WriteValue(BlobBuilder blob, Kind expected, Value value)
    {
        if (expected.Code == 0x51) WriteKind(blob, value.Type);
        else if (expected != value.Type && !(expected.Code == 0x1d && value.Type is { Code: 0x1d, Element: null })) throw Invalid();
        value.Bytes.WriteContentTo(blob);
    }

    internal ref struct Reader(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> data = bytes;
        public int Remaining => data.Length;
        public ReadOnlySpan<byte> Take(int size)
        {
            if ((uint)size > data.Length) throw Invalid();
            var part = data[..size];
            data = data[size..];
            return part;
        }
        uint Unsigned()
        {
            byte first = Take(1)[0];
            if (first < 128) return first;
            if (first < 192) return (uint)((first & 63) << 8 | Take(1)[0]);
            if (first < 224)
            {
                var tail = Take(3);
                return (uint)((first & 31) << 24 | tail[0] << 16 | tail[1] << 8 | tail[2]);
            }
            return first switch { 0xf0 => BinaryPrimitives.ReadUInt32LittleEndian(Take(4)), 0xfe => uint.MaxValue - 1, 0xff => uint.MaxValue, _ => throw Invalid() };
        }
        public int Count()
        {
            uint n = Unsigned();
            return n <= int.MaxValue ? (int)n : throw Invalid();
        }
        public int Integer()
        {
            uint n = Unsigned();
            return (n & 1) == 0 ? (int)(n >> 1) : ~(int)(n >> 1);
        }
        Kind Tag(Func<int, Kind> resolveEnum) => Take(1)[0] switch
        {
            0x55 => resolveEnum(Integer()) is { Code: 0x55 } e ? e : throw Invalid(),
            0xff => new(0x50), 0x1c => new(0x51),
            var code and (>= 2 and <= 14 or 0x12 or 0x15 or 0x1d) => new(code), _ => throw Invalid()
        };
        public Value Argument(Func<int, Kind> resolveEnum, Func<int, string> typeName) => Read(Tag(resolveEnum), resolveEnum, typeName, 0);
        Value Read(Kind type, Func<int, Kind> resolveEnum, Func<int, string> typeName, int depth)
        {
            if (depth > 32) throw Invalid();
            var blob = new BlobBuilder();
            switch (type.Code == 0x55 ? type.Element?.Code : type.Code)
            {
                case >= 2 and <= 7 or >= 10 and <= 13:
                    int width = type.Element?.Code ?? type.Code;
                    int size = width switch { 2 or 4 or 5 => 1, 3 or 6 or 7 => 2, 12 => 4, _ => 8 };
                    foreach (byte b in Take(size)) blob.WriteByte(b);
                    break;
                case 8: blob.WriteInt32(Integer()); break;
                case 9: blob.WriteUInt32(Unsigned()); break;
                case 14:
                    int length = Integer();
                    if (length == -1) blob.WriteByte(255);
                    else
                    {
                        var text = Take(length);
                        try { Utf8.GetCharCount(text); } catch (DecoderFallbackException) { throw Invalid(); }
                        blob.WriteCompressedInteger(length);
                        foreach (byte b in text) blob.WriteByte(b);
                    }
                    break;
                case 0x50:
                    int index = Integer();
                    if (index == -1) blob.WriteByte(255); else blob.WriteSerializedString(typeName(index));
                    break;
                case 0x12 or 0x15 or 0x51:
                    type = new(14);
                    blob.WriteByte(255);
                    break;
                case 0x1d:
                    int count = Integer();
                    blob.WriteInt32(count);
                    if (count == -1) break;
                    var element = Tag(resolveEnum);
                    byte different = Take(1)[0];
                    if (count < 0 || different > 1 || different == 1 && element.Code != 0x51) throw Invalid();
                    type = type with { Element = element };
                    if (different == 0 && element.Code == 0x51)
                    {
                        // A null object has no native payload. Bound its expanded ECMA representation.
                        if (count > 0x100000) throw Invalid();
                        for (int i = 0; i < count; i++) blob.WriteUInt16(0xff0e);
                        break;
                    }
                    if (count > Remaining) throw Invalid();
                    for (int i = 0; i < count; i++)
                        WriteValue(blob, element, Read(different == 0 ? element : Tag(resolveEnum), resolveEnum, typeName, depth + 1));
                    break;
                default: throw Invalid();
            }
            return new(type, blob);
        }
    }
}
