using System.Reflection;
using System.Reflection.Metadata;
using Xunit;
using static Cpp2Cs.Tests.BinarySample;

namespace Cpp2Cs.Tests;

public class Metadata108Tests
{
    static BinarySample Pack108(BinarySample s, int typeWidth = 1)
    {
        s.Version = 108;
        var t = s.Tables;
        int Width(int table, int stride) => Metadata.IndexSize(t[table].Count / stride);
        int method = Width(5, 32), field = Width(11, 12), parameter = Width(10, 12), data = Width(8, 1);
        int definition = Width(19, 88), container = Width(14, 16), generic = Width(12, 16);
        int events = Width(3, 24), property = Width(4, 20), nested = Width(15, 4), offsets = Width(18, 8);
        var counts = new int[31];
        void Pack(int table, params int[] widths)
        {
            var source = t[table];
            var rows = t[table] = [];
            counts[table] = source.Count / (4 * widths.Length);
            for (int p = 0; p < source.Count;)
            {
                foreach (int width in widths)
                {
                    for (int i = 0; i < width; i++) rows.Add(source[p + i]);
                    p += 4;
                }
            }
        }
        Pack(0, 0, 4);
        counts[1] = counts[0];
        if (counts[0] > 0)
        {
            counts[0]++;
            t[0].AddRange(Words(t[1].Count));
        }
        counts[2] = t[2].Count(b => b == 0);
        Pack(3, 4, typeWidth, method, method, method, 4);
        Pack(4, 4, method, method, 4, 4);
        t[5] = t[5].Chunk(32).SelectMany(r => r[..12].Concat(Words(0)).Concat(r[12..])).ToList();
        Pack(5, 4, definition, typeWidth, 4, parameter, container, 4, 4, 4);
        Pack(6, parameter, typeWidth, data);
        Pack(7, field, typeWidth, data);
        counts[8] = t[8].Count;
        Pack(9, field, typeWidth, 4);
        Pack(10, 4, 4, typeWidth);
        Pack(11, 4, typeWidth, 4);
        Pack(12, container, 4, 4, 4);
        Pack(13, typeWidth);
        Pack(14, 4, 2, 1, generic);
        counts[15] = t[15].Count / 4;
        Pack(16, typeWidth);
        counts[17] = t[17].Count / 4;
        Pack(18, typeWidth, 4);
        Pack(19, 4, 4, typeWidth, typeWidth, typeWidth, 0, container, 4,
            field, method, events, property, nested, offsets, 4, offsets, 4, 4, 4, 4, 4, 4);
        t[20] = t[20].Chunk(40).SelectMany(r => r.Concat(Words(0, 0, 0, -1, 0))).ToList();
        Pack(20, 4, 4, definition, 4, definition, 4, method, 4, 4, 4, 4, 4, 4, definition, 4);
        counts[21] = t[21].Count / 64;
        t[21] = t[21].Chunk(64).SelectMany(r => r[..8].Concat(Words(1)).Concat(r[8..])).ToList();
        Pack(22, typeWidth, field);
        counts[23] = t[23].Count / 4;
        counts[24] = t[24].Count;
        counts[25] = t[25].Count / 8;
        s.Tables = [.. t[..20], [], .. t[20..], .. Enumerable.Range(0, 9).Select(_ => new List<byte>())];
        s.SectionCounts = [.. counts[..20], 0, .. counts[20..], .. new int[9]];

        PackRegistrations(s);
        return s;
    }

    static void PackRegistrations(BinarySample s)
    {
        var bytes = s.Image.AsSpan(1024);
        bytes.Slice(176, 16).CopyTo(bytes[160..]);
        bytes.Slice(208, 32).CopyTo(bytes[176..]);
        bytes.Slice(208, 32).Clear();
        if (bytes[16] != 0) bytes.Slice(16, 16).CopyTo(bytes[960..]);
        bytes.Slice(16, 16).Clear();
        bytes.Slice(840, 120).Clear();
        int Offset(int p) => checked((int)(BitConverter.ToUInt64(s.Image, 1024 + p) - Base - 8192));
        int modules = Offset(968);
        for (int i = 0; i < bytes[960]; i++)
        {
            int source = Offset(modules + 8 * i);
            int target = 2280 + 88 * i;
            bytes.Slice(source, 24).CopyTo(bytes[target..]);
            s.Pointer(modules + 8 * i, target);
        }
    }

    static void Section(BinarySample s, int table, int count, params byte[] data)
    {
        s.SectionCounts![table] = count;
        s.Tables[table] = [.. data];
    }

    [Fact]
    public void EmptyHeaderHas500BytesAndUnknownExternalWidths()
    {
        var s = Pack108(new BinarySample());
        foreach (var table in s.Tables) table.Clear();
        Array.Clear(s.SectionCounts!);
        Assert.Equal(500, s.Metadata().Length);
        Assert.Equal((0, 0), s.Read((_, m) => (m.TypeIndexSize, m.GenericInstIndexSize)));
        s.Files((_, path) =>
        {
            File.WriteAllBytes(path, s.Metadata()[..499]);
            using var file = new MappedFile(path);
            Assert.Equal("Unsupported metadata header layout.", Assert.Throws<InvalidDataException>(() => new Metadata(file)).Message);
            return 0;
        });
    }

    [Fact]
    public void RejectUnsupportedVersionsWithFullHeader()
    {
        var s = Pack108(new BinarySample());
        s.Files((_, path) =>
        {
            var data = s.Metadata();
            foreach (int version in Enumerable.Range(32, 7).Concat(Enumerable.Range(40, 68)).Append(109).Append(int.MaxValue))
            {
                Put(data, 4, version);
                File.WriteAllBytes(path, data);
                using var file = new MappedFile(path);
                Assert.Equal("Unsupported metadata header layout.", Assert.Throws<InvalidDataException>(() => new Metadata(file)).Message);
            }
            return 0;
        });
    }

    [Theory]
    [InlineData(20, 5, "typeInlineArrays")]
    [InlineData(32, 2, "methodSpecsOnGenericType")]
    [InlineData(33, 2, "genericMethodSpecsOnType")]
    [InlineData(34, 3, "methodSpecs")]
    [InlineData(35, 3, "genericMethodFunctionsDefinitions")]
    [InlineData(36, 4, "genericMethodFunctionsDefinitionsWithAdjustor")]
    [InlineData(37, 1, "invokerIndices")]
    [InlineData(38, 12, "rgctxRanges")]
    [InlineData(39, 5, "rgctxValues")]
    [InlineData(40, 1, "staticConstructorTypeIndices")]
    public void ValidateNewSectionStrides(int table, int stride, string name)
    {
        var s = Pack108(new BinarySample());
        Section(s, table, 1, new byte[stride]);
        Assert.Equal(108, s.Read((_, m) => m.Version));
        int wrong = table switch { 20 => 7, 35 => 8, 36 => 9, 37 => 3, 38 or 39 => 8, _ => 4 };
        Section(s, table, 1, new byte[wrong]);
        Assert.Contains(name, Assert.Throws<InvalidDataException>(() => s.Read((_, m) => m.Version)).Message);
    }

    static BinarySample Generics()
    {
        var s = new BinarySample();
        s.Generic(16, 104, false);
        Pack108(s);
        Section(s, 32, 1, 0, 0);
        Section(s, 33, 1, 0, 1);
        Section(s, 34, 1, 0, 0, 1);
        Section(s, 35, 2, 2, 1, 0, 0, 0, 255);
        Section(s, 36, 1, 1, 2, 1, 0);
        Section(s, 37, 1, 0);
        s.Word(856, 3);
        s.Pointer(864, 1200);
        s.Pointer(872, 1240);
        s.Word(880, 2);
        s.Pointer(888, 1248);
        for (int i = 0; i < 3; i++) s.Word(1200 + i * 8, Base + 4096 + (uint)i * 64);
        for (int i = 0; i < 3; i++) s.Word(1240 + i * 8, Base + 4096);
        return s;
    }

    [Fact]
    public void ResolveAllSpecCategoriesAndBothFunctionTables()
    {
        var s = Generics();
        s.Read((pe, m) =>
        {
            var r = Registrations.Find(pe, m);
            Assert.Equal<MethodSpec>([new(0, 0, -1), new(0, -1, 1), new(0, 0, 1)], r.Specs);
            Assert.Equal<GenericFunction>([new(2, 1, 0, -1), new(0, 0, -1, -1), new(1, 2, 1, 0)], m.ReadGenericFunctions(1, 1));
            Assert.Equal<ulong>([Base + 4096, Base + 4224, Base + 4160], r.SpecEntries);
            Assert.Equal((3, -104), (r.GenericStride, r.PointerOffset));
            return 0;
        });
    }

    [Theory]
    [InlineData(20, 6)]
    [InlineData(33, 3)]
    [InlineData(36, 5)]
    [InlineData(37, 2)]
    public void RejectInconsistentWidthsBeforeRegistration(int table, int stride)
    {
        var s = Generics();
        Section(s, table, 1, new byte[stride]);
        Assert.Throws<InvalidDataException>(() => s.Read((_, m) => m.Version));
    }

    [Theory]
    [InlineData(160, "runtime types")]
    [InlineData(144, "generic instances")]
    [InlineData(856, "genericMethodFunctionsDefinitions")]
    [InlineData(880, "genericMethodFunctionsDefinitions")]
    public void RejectRegistrationWidthMismatch(int offset, string table)
    {
        var s = Generics();
        s.Word(offset, 256);
        Assert.Contains(table, Assert.Throws<InvalidDataException>(() => s.Read(Registrations.Find)).Message);
    }

    [Theory]
    [InlineData(34, 0, 1)]
    [InlineData(32, 1, 2)]
    [InlineData(33, 1, 2)]
    [InlineData(36, 0, 2)]
    [InlineData(36, 1, 3)]
    [InlineData(36, 2, 2)]
    [InlineData(36, 3, 1)]
    public void RejectInvalidSpecOrFunctionIndex(int table, int offset, byte value)
    {
        var s = Generics();
        s.Tables[table][offset] = value;
        Assert.Throws<InvalidDataException>(() => s.Read(Registrations.Find));
    }

    [Theory]
    [InlineData(1200)]
    [InlineData(1240)]
    [InlineData(1248)]
    public void RejectNonExecutableTargets(int offset)
    {
        var s = Generics();
        s.Pointer(offset, 0);
        Assert.Throws<InvalidDataException>(() => s.Read(Registrations.Find));
    }

    [Fact]
    public void ResolveAmbiguousFunctionWidthsFromCodeRegistration()
    {
        var s = Generics();
        Section(s, 35, 0);
        Section(s, 36, 1, 1, 255, 0, 1, 0);
        Section(s, 37, 0);
        s.Word(856, 256);
        s.Word(1200 + 8 * 255, Base + 4096);
        var r = s.Read(Registrations.Find);
        Assert.Equal(5, r.GenericStride);
        Assert.Equal(Base + 4096, r.SpecEntries[1]);
    }

    [Theory]
    [InlineData(256, 2)]
    [InlineData(65536, 4)]
    public void WidenSpecThunkAndExternalIndices(int count, int width)
    {
        var s = Pack108(new BinarySample());
        var index = Words(count - 1)[..width];
        var specs = new byte[(1 + width) * count];
        index.CopyTo(specs, 1);
        Section(s, 32, count, specs);
        var functions = new byte[4 * width * count];
        for (int i = 0; i < 4; i++) index.CopyTo(functions, i * width);
        Section(s, 36, count, functions);
        Section(s, 37, 1, index);
        s.Read((_, m) =>
        {
            Assert.Equal(width, m.GenericInstIndexSize);
            Assert.Equal(new MethodSpec(0, count - 1, -1), m.MethodSpecs[0]);
            Assert.Equal(new GenericFunction(count - 1, count - 1, count - 1, count - 1), m.ReadGenericFunctions(width, width)[0]);
            return 0;
        });
    }

    [Theory]
    [InlineData(255, 1)]
    [InlineData(256, 2)]
    [InlineData(65536, 4)]
    public void ReadCompactMemberStartsAndDefaults(int count, int width)
    {
        var s = new BinarySample();
        int last = count - 1;
        s.Tables[19].AddRange(s.Tables[19].ToArray());
        s.Set(19, 64, last | last << 16);
        s.Set(19, 68, last | last << 16);
        s.Set(19, 88 + 84, 0x02000002);
        for (int p = 32; p <= 48; p += 4) s.Set(19, 88 + p, last);
        s.Set(19, 88 + 60, last);
        s.Set(19, 88 + 64, 0x10001);
        s.Set(19, 88 + 68, 0x10001);
        s.Set(19, 88 + 72, 1);
        s.Set(19, 88 + 76, 0x10001);
        s.Set(20, 12, 2);
        s.Tables[5].Clear();
        int name = s.Name("Member");
        for (int i = 0; i < count; i++)
        {
            int offset = i == last ? 0 : i;
            s.Tables[3].AddRange(Words(name, last, offset, -1, -1, 0x14000001 + i));
            s.Tables[4].AddRange(Words(name, -1, offset, 0, 0x17000001 + i));
            s.Tables[5].AddRange(Words(name, i == last ? 1 : 0, last, i, -1, 0x06000001 + i, 6, 0x1ffff));
            s.Tables[8].Add(0);
            s.Tables[10].AddRange(Words(name, 0x08000001 + i, last));
            s.Tables[11].AddRange(Words(name, last, 0x04000001 + i));
            s.Tables[15].AddRange(Words(1));
            s.Tables[18].AddRange(Words(last, i));
        }
        s.Tables[16].AddRange(Words(last));
        s.Tables[6].AddRange(Words(last, last, last));
        s.Tables[7].AddRange(Words(last, last, -1));
        s.Tables[9].AddRange(Words(last, last, 4));
        s.Tables[22].AddRange(Words(last, last));
        Pack108(s, width);
        s.Read((_, m) =>
        {
            var type = m.Types[1];
            foreach (var range in new[] { type.Methods, type.Events, type.Properties, type.Fields, type.Nested, type.InterfaceOffsets })
                Assert.Equal(new Rows(last, 1), range);
            Assert.Equal(new Rows(0, 1), type.Interfaces);
            Assert.Equal(new Rows(last, 1), m.Methods[last].Parameters);
            Assert.Equal(last - 1, m.Properties[last - 1].Set);
            Assert.Equal(-1, m.Properties[last].Get);
            Assert.Equal(last - 1, m.Events[last - 1].Add);
            Assert.Equal(-1, m.Events[last].Raise);
            Assert.Equal(new DefaultRow(last, last, last), Assert.Single(m.ParameterDefaults));
            Assert.Equal(new DefaultRow(last, last, -1), Assert.Single(m.FieldDefaults));
            return 0;
        });
    }

    [Fact]
    public void WidenGenericParametersContainersAndTypeDefinitions()
    {
        var s = new BinarySample();
        var type = s.Tables[19].ToArray();
        int name = s.Name("T");
        for (int i = 0; i < 256; i++)
        {
            if (i != 0) s.Tables[19].AddRange(type);
            s.Set(19, 88 * i + 24, i);
            s.Set(19, 88 * i + 64, i == 255 ? 1 : 0);
            s.Set(19, 88 * i + 84, 0x02000001 + i);
            s.Tables[14].AddRange(Words(i, 1, 0, i));
            s.Tables[12].AddRange(Words(i, name, 65535, 0));
        }
        s.Set(20, 12, 256);
        s.Set(5, 4, 255);
        Pack108(s);
        Section(s, 40, 1, 255, 0);
        s.Read((_, m) =>
        {
            Assert.Equal(255, Assert.Single(m.Methods).Owner);
            Assert.Equal(new ContainerRow(255, false, new(255, 1)), m.Containers[255]);
            Assert.Equal(255, m.GenericParameters[255].Container);
            return 0;
        });
        s.Tables[14][6] = 2;
        Assert.Contains("generic containers", Assert.Throws<InvalidDataException>(() => s.Read((_, m) => m.Version)).Message);
    }

    [Fact]
    public void NormalizeSlotsBeforeSlicing()
    {
        var s = Generics();
        List<byte> code = [];
        uint[] slots = [0x20000003, 0x40000001, 0x80000001, 0xa0000005, 0xe0000001];
        foreach (var (i, value) in slots.Index())
        {
            int offset = 1280 + 8 * i;
            s.Word(offset, value);
            code.AddRange([0x48, 0x8b, 5]);
            code.AddRange(Words(8192 + offset - (4096 + code.Count + 4)));
        }
        code.Add(0xc3);
        code.CopyTo(s.Image, 512);
        s.Word(224, 1);
        s.Pointer(232, 1360);
        s.Pointer(1360, 1280);
        s.Read((pe, m) =>
        {
            var r = Registrations.Find(pe, m);
            var runtime = new RuntimeTypes(pe, m, r);
            Assert.Equal([0, 1, 3, 4, 5, 6, 7, 0], Enumerable.Range(0, 8).Select(m.CanonicalUsageKind));
            Assert.Null(runtime.Slot(Base + 8192 + 1312));
            var body = Slice.Extract(pe, m, r, runtime, Small.Key)[0];
            Assert.Equal([1, 3, 5, 6], body.Usages.Select(u => u.Usage.Kind));
            Assert.Equal("A\0B", body.Usages[2].Usage.Value);
            Assert.Contains("Read<DoubleConstReturnSample>(System.Double[])", body.Usages[3].Usage.Value);
            return 0;
        });
    }

    [Theory]
    [InlineData(1 << 11, 0, 0)]
    [InlineData(3 << 12, 4, 8)]
    public void UseRegisteredTypeSizesAndCompactLayoutBits(int bits, int packing, int size)
    {
        var s = Pack108(new BinarySample());
        s.Set(19, 12, (int)(TypeAttributes.Public | TypeAttributes.SequentialLayout));
        s.Set(19, 43, bits | 1 | 1 << 16 | 1 << 17);
        Section(s, 20, 1, 1, 2, 0, 0, 0);
        s.Data(304, 24);
        s.Word(224, 1);
        s.Pointer(232, 512);
        s.Pointer(512, 528);
        s.Data(528, 48);
        CheckDummy(s, reader =>
        {
            var layout = reader.GetTypeDefinition(reader.TypeDefinitions.Last()).GetLayout();
            Assert.Equal(packing, layout.PackingSize);
            Assert.Equal(size, layout.Size);
        });
    }

    static BinarySample ReadOnlyParameter()
    {
        var s = NativeCoreCliTests.Create();
        s.Set(19, 6 * 88, s.Name("IsReadOnlyAttribute"));
        s.Set(19, 6 * 88 + 4, s.Name("System.Runtime.CompilerServices"));
        s.Set(5, 12, 1);
        s.Set(5, 24, 0x46);
        s.Set(5, 28, 1 << 16);
        s.Tables[10].AddRange(Words(s.Name("value"), 0x08000002, 16));
        s.Word(176, 17);
        s.Pointer(704 + 16 * 8, 1800);
        s.Data(1800, 3, 0, 0x200d0001);
        s.Set(20, 36, 1);
        s.Tables[24].AddRange([1, .. Words(0x40000002), 0, 0, 0]);
        s.Tables[25].AddRange(Words(0x08000002, 0));
        return Pack108(s);
    }

    [Fact]
    public void RejectMissingMethodSpecDuringAttributeEmission()
    {
        var s = ReadOnlyParameter();
        s.Set(25, 1, unchecked((int)0xa0000000));
        var error = Assert.Throws<InvalidDataException>(() => CheckDummy(s, _ => { }));
        Assert.Equal("Invalid or unsupported custom attribute data.", error.Message);
    }

    [Fact]
    public void DecodeMarkerAndVirtualReadOnlyParameter()
    {
        var s = ReadOnlyParameter();
        Assert.Equal(1, s.Read((_, m) => m.MarkerConstructor(m.Images[0], 0x08000002)));
        CheckDummy(s, reader =>
        {
            var method = reader.GetMethodDefinition(Assert.Single(reader.MethodDefinitions));
            Assert.Contains((byte)0x1f, reader.GetBlobBytes(method.Signature));
            Assert.Single(reader.CustomAttributes);
        });
    }

    static void AddGenericClass(BinarySample s, int owner)
    {
        s.Set(19, owner * 88 + 24, 0);
        s.Tables[14].AddRange(Words(owner, 1, 0, 0));
        s.Tables[12].AddRange(Words(0, s.Name("T"), 65535, 0));
        s.Word(144, 1);
        s.Pointer(152, 1848);
        s.Pointer(1848, 1856);
        s.Word(1856, 1);
        s.Pointer(1864, 1872);
        s.Pointer(1872, 2144);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitAttributeWithInheritedFieldFromRuntimeTypeIndex(bool generic)
    {
        var s = NativeCoreCliTests.Create();
        s.Set(19, 10 * 88 + 68, 1);
        s.Pointer(1024 + 10 * 8, 1840);
        s.Tables[11].AddRange(Words(s.Name("Value"), 9, 0x04000001));
        if (generic)
        {
            s.Set(19, 12 * 88, s.Name("LabelAttribute`1"));
            AddGenericClass(s, 12);
            s.Set(10, 8, 16);
            s.Word(176, 17);
            s.Pointer(704 + 16 * 8, 1800);
            s.Data(1800, 0, 0, 0x130000);
        }
        s.Set(20, 36, 1);
        int ctor = generic ? unchecked((int)0xa0000000) : 0x40000004;
        s.Tables[24].AddRange([1, .. Words(ctor), 1, 1, 0, 8, 24, 8, 42, 1, 12]);
        s.Tables[25].AddRange(Words(0x02000001, 0));
        Pack108(s);
        if (generic) Section(s, 32, 1, 2, 0);
        CheckDummy(s, reader =>
        {
            var attribute = reader.GetCustomAttribute(Assert.Single(reader.CustomAttributes));
            var reference = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (generic)
            {
                var type = reader.GetTypeSpecification((TypeSpecificationHandle)reference.Parent);
                Assert.Equal(8, reader.GetBlobBytes(type.Signature).Last());
                Assert.Equal<byte>([0x20, 1, 1, 0x13, 0], reader.GetBlobBytes(reference.Signature));
            }
            else Assert.Equal(HandleKind.TypeReference, reference.Parent.Kind);
            var blob = reader.GetBlobReader(attribute.Value);
            Assert.Equal(1, blob.ReadUInt16());
            Assert.Equal(12, blob.ReadInt32());
            Assert.Equal(1, blob.ReadUInt16());
            Assert.Equal(0x53, blob.ReadByte());
            Assert.Equal(8, blob.ReadByte());
            Assert.Equal("Value", blob.ReadSerializedString());
            Assert.Equal(21, blob.ReadInt32());
        });
    }

    [Fact]
    public void EmitInheritedFieldThroughGenericAttributeBase()
    {
        var s = NativeCoreCliTests.Create();
        s.Set(19, 12 * 88, s.Name("DerivedAttribute`1"));
        AddGenericClass(s, 12);
        s.Set(19, 12 * 88 + 16, 16);
        s.Set(19, 6 * 88, s.Name("BaseAttribute`1"));
        s.Set(19, 6 * 88 + 16, 12);
        s.Set(19, 6 * 88 + 24, 1);
        s.Tables[14].AddRange(Words(6, 1, 0, 1));
        s.Tables[12].AddRange(Words(1, s.Name("T"), 65535, 0));
        s.Set(19, 6 * 88 + 68, 1);
        s.Pointer(1024 + 6 * 8, 1840);
        s.Tables[11].AddRange(Words(s.Name("Value"), 9, 0x04000001));

        // The parent is BaseAttribute<T>. The named field refers to BaseAttribute<IntPtr>.
        s.Data(1800, 0, 0, 0x130000);
        s.Data(1816, 0, 0, 0x180000);
        s.Pointer(1872, 1816);
        s.Word(1880, 1);
        s.Pointer(1888, 1896);
        s.Pointer(1896, 1800);
        s.Word(176, 18);
        s.Pointer(184, 2560);
        s.Image.AsSpan(1024 + 704, 16 * 8).CopyTo(s.Image.AsSpan(1024 + 2560));
        for (int i = 0; i < 2; i++)
        {
            int descriptor = 1904 + 40 * i;
            s.Pointer(2560 + (16 + i) * 8, descriptor);
            s.Pointer(descriptor, descriptor + 16);
            s.Data(descriptor + 8, 0x150000);
            s.Pointer(descriptor + 16, 2128);
            s.Pointer(descriptor + 24, i == 0 ? 1880 : 1856);
        }
        s.Set(20, 36, 1);
        s.Tables[24].AddRange([1, .. Words(unchecked((int)0xa0000000)), 1, 1, 0, 8, 24, 8, 42, 1, 17]);
        s.Tables[25].AddRange(Words(0x02000001, 0));
        Pack108(s);
        Section(s, 32, 1, 2, 0);
        CheckDummy(s, reader =>
        {
            var attribute = reader.GetCustomAttribute(Assert.Single(reader.CustomAttributes));
            Assert.Equal<byte>([1, 0, 12, 0, 0, 0, 1, 0, 0x53, 8, 5, .. "Value"u8, 21, 0, 0, 0], reader.GetBlobBytes(attribute.Value));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmitExplicitInterfaceOverrideFromVtable(bool constructed)
    {
        var s = NativeCoreCliTests.Create();
        s.Set(19, 28, 1);
        s.Set(19, 72, 1 << 16);
        s.Set(19, 76, 0x10001);
        s.Set(19, 6 * 88, s.Name("IReader"));
        s.Set(19, 6 * 88 + 16, -1);
        s.Set(19, 6 * 88 + 28, 0xa1);
        s.Set(5, 0, s.Name("IReader.Read"));
        s.Set(5, 24, 0x1e1);
        s.Set(5, 28, 0);
        s.Set(5, 32, s.Name("Read"));
        s.Set(5, 40, 0);
        s.Set(5, 56, 0x5c6);
        s.Set(5, 60, 0);
        s.Tables[16].AddRange(Words(8));
        s.Tables[17].AddRange(Words(constructed ? unchecked((int)0xa0000000) : 0x40000000));
        s.Tables[18].AddRange(Words(8, 0));
        if (constructed)
        {
            s.Set(19, 0, s.Name("Reader`1"));
            AddGenericClass(s, 0);
        }
        Pack108(s);
        if (constructed) Section(s, 32, 1, 0, 0);
        CheckDummy(s, reader =>
        {
            var type = reader.GetTypeDefinition(reader.TypeDefinitions.Last());
            var row = reader.GetMethodImplementation(Assert.Single(type.GetMethodImplementations()));
            Assert.Equal(Assert.Single(reader.MethodDefinitions), (MethodDefinitionHandle)row.MethodBody);
            Assert.Equal("Read", reader.GetString(reader.GetMemberReference((MemberReferenceHandle)row.MethodDeclaration).Name));
        });
    }

    [Fact]
    public void ResolveVirtualCallUsingCompactMethodKind()
    {
        var s = new BinarySample();
        s.Set(19, 28, 1);
        s.Set(19, 72, 1 << 16);
        s.Set(5, 24, 0x46);
        s.Set(5, 28, 0);
        s.Tables[17].AddRange(Words(0x40000000));
        s.Word(1400, 0x40000001);
        byte[] code = [0x48, 0x89, 0xcb, 0x48, 0x8b, 1, 0x48, 0x8b, 0x15, .. Words(8192 + 1400 - 4109),
            0xff, 0x90, .. Words(0x130), 0x48, 0x89, 0xd9, 0x48, 0x8b, 1, 0x48, 0x8b, 0x90,
            .. Words(0x138), 0xff, 0x90, .. Words(0x130), 0xc3];
        code.CopyTo(s.Image, 512);
        Assert.Equal(0, Pack108(s).Root().Calls[1].Slot);
    }

    [Fact]
    public void InspectAndSliceRelocatedElf64()
    {
        var s = Generics();
        s.Word(1280, 0xa0000005);
        s.Image = ElfAndEhTests.BuildElfSample(sample: s, relativePointers: [72, 168, 968, 2280 + 16]).Elf;
        byte[] code = [0x48, 0x8b, 0x05, .. Words(8192 + 1280 - 4103), 0xc3];
        code.CopyTo(s.Image, 4096);
        s.Files((binary, metadata) =>
        {
            using var file = new MappedFile(binary);
            using var data = new MappedFile(metadata);
            var image = BinaryImages.Open(file);
            var m = new Metadata(data);
            var r = Registrations.Find(image, m);
            var runtime = new RuntimeTypes(image, m, r);
            Assert.Contains("ELF64 AMD64 SysV v108", Native.Inspect(image, m, r, runtime, "Sample.dll"));
            Assert.Equal(0x401000UL, Assert.Single(r.Entries));
            Assert.Equal(0x401040UL, r.SpecEntries[2]);
            var body = Slice.Extract(image, m, r, runtime, Small.Key)[0];
            Assert.Equal(6, Assert.Single(body.Usages).Usage.Kind);
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoverUsingNativeReferences(bool elf)
    {
        var s = Pack108(NativeCoreCliTests.Create());
        if (elf) s.Image = ElfAndEhTests.BuildElfSample(sample: s, relativePointers: [72]).Elf;
        s.Files((binary, metadata) =>
        {
            string root = Path.GetDirectoryName(binary)!;
            string dummy = Path.Combine(root, "dummy"), workspace = Path.Combine(root, "workspace");
            int Run(string verb, params string[] options) => Program.Main([verb, "--binary", binary, "--metadata", metadata, .. options]);
            Assert.Equal(0, Run("inspect", "--assembly", "Sample.dll"));
            Assert.Equal(0, Run("dummy", "--assembly", "Sample.dll", "--out", dummy));
            Assert.True(File.Exists(Path.Combine(dummy, "Sample.dll")));
            Assert.Equal(0, Run("slice", "--method", Small.Key));
            Assert.Equal(0, Run("scaffold", "--assembly", "Sample.dll", "--out", workspace));
            Assert.Single(Directory.GetFiles(Path.Combine(workspace, "src"), "*.cs", SearchOption.AllDirectories));
            return 0;
        });
    }
}
