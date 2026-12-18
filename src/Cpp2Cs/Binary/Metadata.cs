using System.Buffers.Binary;
using System.Text;

namespace Cpp2Cs;

readonly record struct Rows(int Start, int Count);
record ImageRow(string Name, int Assembly, Rows Types, int AttributeCount = 0, int AttributeStart = 0);
record TypeRow(string Name, string Namespace, int Self, int Declaring, int Parent, int Element, int Container, uint Flags, Rows Fields, Rows Methods, Rows Events, Rows Properties, Rows Nested, Rows Interfaces, Rows Vtable, Rows InterfaceOffsets, uint Bits, uint Token);
record MethodRow(string Name, int Owner, int Result, Rows Parameters, int Container, uint Token, ushort Flags, ushort Implementation, ushort Slot, uint ReturnToken = 0);
record MemberRow(string Name, int Type, uint Token);
record DefaultRow(int Member, int Type, int Data);
record ContainerRow(int Owner, bool IsMethod, Rows Parameters);
record GenericParameterRow(string Name, int Container, Rows Constraints, ushort Position, ushort Flags);
record AssemblyRow(string Name, string Culture, Version Version, uint Flags, ulong PublicKeyToken, int Image, uint Token, Rows References)
{
    public byte[] PublicKey { get; init; } = [];
    public System.Reflection.AssemblyHashAlgorithm HashAlgorithm { get; init; }
}
record PropertyRow(string Name, int Get, int Set, uint Flags, uint Token);
record EventRow(string Name, int Type, int Add, int Remove, int Raise, uint Token);

sealed class Metadata
{
    static readonly string[] Names = ["string literals", "literal data", "strings", "events", "properties", "methods", "parameter defaults", "field defaults", "default data", "marshaled sizes", "parameters", "fields", "generic parameters", "generic constraints", "generic containers", "nested types", "interfaces", "vtable", "interface offsets", "types", "images", "assemblies", "field references", "referenced assemblies"];
    readonly MappedFile file;
    readonly Rows[] tables;
    public readonly int Version, MethodStride, TypeIndexSize;
    public readonly ImageRow[] Images;
    public readonly AssemblyRow[] Assemblies;
    public readonly int[] ReferencedAssemblies;
    public readonly TypeRow[] Types;
    public readonly MethodRow[] Methods;
    public readonly MemberRow[] Parameters, Fields;
    public readonly DefaultRow[] ParameterDefaults, FieldDefaults;
    public readonly PropertyRow[] Properties;
    public readonly EventRow[] Events;
    public readonly GenericParameterRow[] GenericParameters;
    public readonly ContainerRow[] Containers;
    public readonly int[] Nested, Interfaces, Constraints, TypeImages;
    public readonly uint[] Vtable;
    public readonly (int Type, int Offset)[] InterfaceOffsets;
    readonly Rows[] literals;
    public string Literal(int index)
    {
        var row = literals[Index(index, literals.Length, 0)];
        return Utf8(file.Bytes.Slice(tables[1].Start + row.Start, row.Count), 1);
    }
    int Int(int p) => BinaryPrimitives.ReadInt32LittleEndian(file.Bytes[p..]);
    ushort Short(int p) => BinaryPrimitives.ReadUInt16LittleEndian(file.Bytes[p..]);
    static InvalidDataException Invalid(int t) => new($"Invalid {(t < Names.Length ? Names[t] : "metadata extension")} table range or index.");
    static Rows Range(int start, int count, int limit, int t)
    {
        if (count < 0 || start < (count == 0 ? -1 : 0) || (long)start + count > limit)
            throw Invalid(t);
        return new(start, count);
    }
    int Count(int t, int stride)
    {
        if (tables[t].Count % stride != 0)
            throw Invalid(t);
        return tables[t].Count / stride;
    }
    public static int IndexSize(int count) => count <= byte.MaxValue ? 1 : count <= ushort.MaxValue ? 2 : 4;

    int ReadIndex(int p, int size)
    {
        int value = size switch { 1 => file.Bytes[p], 2 => Short(p), _ => Int(p) };
        return (size, value) is (1, byte.MaxValue) or (2, ushort.MaxValue) ? -1 : value;
    }

    Rows[] ReadLiterals(int stride)
    {
        int count = Count(0, stride);
        if (Version == 39 && count > 0)
        {
            count--;
            if (Int(tables[0].Start + count * stride) != tables[1].Count)
                throw Invalid(0);
        }
        var result = new Rows[count];
        for (int i = 0; i < count; i++)
        {
            int p = tables[0].Start + i * stride;
            int start = Int(Version == 39 ? p : p + 4);
            if (start < 0) throw Invalid(0);
            int length = Version == 39 ? Int(p + 4) - start : Int(p);
            result[i] = Range(start, length, tables[1].Count, 0);
        }
        return result;
    }

    string Text(int p)
    {
        int i = Int(p);
        var heap = tables[2];
        if ((uint)i >= heap.Count)
            throw Invalid(2);
        var bytes = file.Bytes.Slice(heap.Start + i, heap.Count - i);
        int end = bytes.IndexOf((byte)0);
        if (end < 0)
            throw Invalid(2);
        return Utf8(bytes[..end], 2);
    }
    static string Utf8(ReadOnlySpan<byte> bytes, int t)
    {
        try
        {
            return Encoding.GetString(bytes);
        }
        catch (DecoderFallbackException) { throw Invalid(t); }
    }
    static readonly UTF8Encoding Encoding = new(false, true);
    static int Index(int index, int limit, int t, bool optional = false) => (uint)index < limit || optional && index == -1 ? index : throw Invalid(t);
    byte[] PublicKey(int index)
    {
        var heap = tables[2];
        if ((uint)index >= heap.Count) throw Invalid(21);
        var blob = file.Bytes.Slice(heap.Start + index, heap.Count - index);
        int prefix = blob[0] < 128 ? 1 : blob[0] < 192 ? 2 : blob[0] < 224 ? 4 : throw Invalid(21);
        if (blob.Length < prefix) throw Invalid(21);
        int length = prefix switch { 1 => blob[0], 2 => BinaryPrimitives.ReadUInt16BigEndian(blob) & 0x3fff, _ => BinaryPrimitives.ReadInt32BigEndian(blob) & 0x1fffffff };
        if (length == 0 || length > blob.Length - prefix) throw Invalid(21);
        return blob.Slice(prefix, length).ToArray();
    }
    public Metadata(MappedFile file)
    {
        this.file = file;
        if (file.Length < 8 || Int(0) != unchecked((int)0xFAB11BAF))
            throw new InvalidDataException("Invalid metadata header magic.");
        Version = Int(4);
        bool compact = Version == 39;
        if (Version is not (>= 27 and <= 31 or 39) || file.Length < (compact ? 380 : 248))
            throw new InvalidDataException("Unsupported metadata header layout.");
        int header = 380;
        if (!compact)
        {
            header = Int(8);
            if (header == 0 && Int(12) == 0)
                header = Enumerable.Range(1, 29).Select(t => Int(8 + t * 8)).Where(start => start >= 248).DefaultIfEmpty(0).Min();
            if (header < 248 || header > file.Length || header > 512 || header % 8 != 0)
                throw new InvalidDataException("Invalid string literals offset or metadata header layout.");
        }
        int sectionSize = compact ? 12 : 8;
        tables = new Rows[(header - 8) / sectionSize];
        var counts = new int[tables.Length];
        for (int t = 0; t < tables.Length; t++)
        {
            int p = 8 + sectionSize * t;
            int start = Int(p), size = Int(p + 4);
            if (compact) counts[t] = Int(p + 8);
            if (start < 0 || size < 0 || counts[t] < 0 || (long)start + size > file.Length || size > 0 && start < header)
                throw Invalid(t);
            tables[t] = new(start, size);
        }
        int end = header;
        foreach (int t in Enumerable.Range(0, tables.Length).Where(t => tables[t].Count > 0).OrderBy(t => tables[t].Start))
        {
            if (tables[t].Start < end)
                throw Invalid(t);
            end = tables[t].Start + tables[t].Count;
        }
        int definitionWidth = compact ? IndexSize(counts[19]) : 4;
        int containerWidth = compact ? IndexSize(counts[14]) : 4;
        int parameterWidth = compact ? IndexSize(counts[10]) : 4;
        int Stride(int t, int typeWidth) => t switch
        {
            0 => compact ? 4 : 8,
            3 => 20 + typeWidth,
            4 => 20,
            5 => compact ? 20 + definitionWidth + typeWidth + parameterWidth + containerWidth : MethodStride,
            6 => 4 + parameterWidth + typeWidth,
            7 or 9 or 10 or 11 => 8 + typeWidth,
            12 => 12 + containerWidth,
            13 or 16 or 26 => typeWidth,
            14 => 16,
            15 or 17 or 23 or 30 => 4,
            18 or 22 or 28 => 4 + typeWidth,
            19 => compact ? 68 + 3 * typeWidth + containerWidth : 88,
            20 => 32 + 2 * definitionWidth,
            21 => compact ? 68 : 64,
            25 or 27 => 8,
            _ => 0
        };
        int InferTypeIndexSize()
        {
            List<int> widths = [1, 2, 4];
            for (int t = 0; t < tables.Length; t++)
            {
                if (Stride(t, 1) == 0) continue;
                widths.RemoveAll(width => (long)counts[t] * Stride(t, width) != tables[t].Count);
                if (widths.Count == 0) throw Invalid(t);
            }
            return widths.Count == 1 ? widths[0] : 0;
        }
        TypeIndexSize = compact ? InferTypeIndexSize() : 4;
        int RowCount(int t) => compact ? counts[t] : Count(t, Stride(t, TypeIndexSize));
        T[] Read<T>(int t, Func<int, T> read)
        {
            int stride = Stride(t, TypeIndexSize);
            return Enumerable.Range(0, RowCount(t)).Select(i => read(tables[t].Start + i * stride)).ToArray();
        }
        int TypeIndex(int p) => ReadIndex(p, TypeIndexSize);

        literals = ReadLiterals(Stride(0, TypeIndexSize));
        Fields = Read(11, p => new MemberRow(Text(p), TypeIndex(p + 4), (uint)Int(p + 4 + TypeIndexSize)));
        Parameters = Read(10, p => new MemberRow(Text(p), TypeIndex(p + 8), (uint)Int(p + 4)));
        DefaultRow Default(int p, int count, int t, int width) => new(
            Index(ReadIndex(p, width), count, t), TypeIndex(p + width), Index(Int(p + width + TypeIndexSize), tables[8].Count, t, true));
        FieldDefaults = Read(7, p => Default(p, Fields.Length, 7, 4));
        ParameterDefaults = Read(6, p => Default(p, Parameters.Length, 6, parameterWidth));
        if (FieldDefaults.DistinctBy(r => r.Member).Count() != FieldDefaults.Length)
            throw Invalid(7);
        if (ParameterDefaults.DistinctBy(r => r.Member).Count() != ParameterDefaults.Length)
            throw Invalid(6);
        Nested = Read(15, p => Index(Int(p), RowCount(19), 15));
        Interfaces = Read(16, TypeIndex);
        Constraints = Read(13, TypeIndex);
        Vtable = Read(17, p => (uint)Int(p));
        InterfaceOffsets = Read(18, p => (TypeIndex(p), Int(p + TypeIndexSize)));
        GenericParameters = Read(12, p =>
        {
            int name = p + containerWidth;
            int count = Short(name + 6);
            return new GenericParameterRow(Text(name), Index(ReadIndex(p, containerWidth), RowCount(14), 12),
                Range((short)Short(name + 4), compact ? (short)count : count, Constraints.Length, 12),
                Short(name + 8), Short(name + 10));
        });
        Containers = Read(14, p => new ContainerRow(Int(p), Int(p + 8) switch { 0 => false, 1 => true, _ => throw Invalid(14) }, Range(Int(p + 12), Int(p + 4), GenericParameters.Length, 14)));
        Types = Read(19, p =>
        {
            int self = TypeIndex(p + 8);
            int container = p + 8 + 3 * TypeIndexSize + (compact ? 0 : 4);
            int starts = container + containerWidth + 4;
            Rows Members(int start, int count, int table) =>
                Range(Int(starts + start * 4), Short(starts + 32 + count * 2), RowCount(table), table);
            return new TypeRow(Text(p), Text(p + 4), self, TypeIndex(p + 8 + TypeIndexSize), TypeIndex(p + 8 + 2 * TypeIndexSize), compact ? self : Int(p + 20),
                Index(ReadIndex(container, containerWidth), Containers.Length, 19, true), (uint)Int(container + containerWidth),
                Members(0, 2, 11), new(Int(starts + 4), Short(starts + 32)),
                Members(2, 3, 3), Members(3, 1, 4), Members(4, 4, 15), Members(5, 6, 16),
                Members(6, 5, 17), Members(7, 7, 18), (uint)Int(starts + 48), (uint)Int(starts + 52));
        });
        Properties = Read(4, p => new PropertyRow(Text(p), Int(p + 4), Int(p + 8), (uint)Int(p + 12), (uint)Int(p + 16)));
        Events = Read(3, p =>
        {
            int add = p + 4 + TypeIndexSize;
            return new EventRow(Text(p), TypeIndex(p + 4), Int(add), Int(add + 4), Int(add + 8), (uint)Int(add + 12));
        });
        Assemblies = Read(21, p =>
        {
            int name = p + (compact ? 20 : 16);
            if (Enumerable.Range(0, 4).Any(i => (uint)Int(name + 24 + 4 * i) > ushort.MaxValue))
                throw Invalid(21);
            var version = new Version(Int(name + 24), Int(name + 28), Int(name + 32), Int(name + 36));
            return new AssemblyRow(Text(name), Int(name + 4) == -1 ? "" : Text(name + 4), version, (uint)Int(name + 20),
                BinaryPrimitives.ReadUInt64LittleEndian(file.Bytes[(name + 40)..]), Index(Int(p), RowCount(20), 21),
                (uint)Int(p + 4), Range(Int(name - 8), Int(name - 4), RowCount(23), 23))
            {
                PublicKey = (Int(name + 20) & 1) == 0 ? [] : PublicKey(Int(name + 8)),
                HashAlgorithm = (System.Reflection.AssemblyHashAlgorithm)Int(name + 12)
            };
        });
        Images = Read(20, p =>
        {
            int attributes = p + 24 + 2 * definitionWidth;
            return new ImageRow(Text(p), Index(Int(p + 4), Assemblies.Length, 20),
                Range(ReadIndex(p + 8, definitionWidth), Int(p + 8 + definitionWidth), Types.Length, 20),
                Int(attributes + 4), Int(attributes));
        });
        TypeImages = Owners(Images.Select(i => i.Types), Types.Length, 20);
        if (compact)
        {
            ResolveEnumParents();
            MethodStride = Stride(5, TypeIndexSize);
        }
        else
        {
            long methodCount = Types.Sum(t => (long)t.Methods.Count);
            int[] strides = [.. new[] { 32, 36 }.Where(stride => methodCount * stride == tables[5].Count)];
            if (strides.Length != 1)
                throw Invalid(5);
            MethodStride = strides[0];
        }
        var methodOwners = Owners(Types.Select(t => t.Methods), RowCount(5), 5);
        HashSet<(int, uint)> tokens = [];
        Methods = Read(5, p =>
        {
            int owner = ReadIndex(p + 4, definitionWidth);
            int result = p + 4 + definitionWidth;
            int tail = p + MethodStride;
            int container = tail - 12 - containerWidth;
            uint token = (uint)Int(tail - 12);
            if (owner != methodOwners[(p - tables[5].Start) / MethodStride]
                || token >> 24 != 6 || (token & 0xffffff) == 0 || !tokens.Add((TypeImages[owner], token)))
                throw Invalid(5);
            ushort implementation = Short(tail - 6);
            if (compact) implementation &= 0x7fff;
            uint returnToken = compact || MethodStride == 36 ? (uint)Int(result + TypeIndexSize) : 0;
            return new MethodRow(Text(p), owner, TypeIndex(result),
                Range(ReadIndex(container - parameterWidth, parameterWidth), Short(tail - 2), Parameters.Length, 10),
                Index(ReadIndex(container, containerWidth), Containers.Length, 5, true), token,
                Short(tail - 8), implementation, Short(tail - 4), returnToken);
        });
        foreach (var c in Containers)
            Index(c.Owner, c.IsMethod ? Methods.Length : Types.Length, 14);
        void CheckContainer(int container, int owner, bool method)
        {
            if (container >= 0 && (Containers[container].Owner != owner || Containers[container].IsMethod != method))
                throw Invalid(14);
        }
        for (int i = 0; i < Methods.Length; i++)
            CheckContainer(Methods[i].Container, i, true);
        for (int i = 0; i < Types.Length; i++)
            CheckContainer(Types[i].Container, i, false);
        Owners(Containers.Select(c => c.Parameters), GenericParameters.Length, 12);
        for (int i = 0; i < Containers.Length; i++)
        {
            var c = Containers[i];
            if ((c.IsMethod ? Methods[c.Owner].Container : Types[c.Owner].Container) != i)
                throw Invalid(14);
            for (int n = 0; n < c.Parameters.Count; n++)
            {
                var p = GenericParameters[c.Parameters.Start + n];
                if (p.Container != i || p.Position != n)
                    throw Invalid(12);
            }
        }
        Owners(Types.Select(t => t.Fields), Fields.Length, 11);
        Owners(Methods.Select(m => m.Parameters), Parameters.Length, 10);
        Owners(Types.Select(t => t.Properties), Properties.Length, 4);
        Owners(Types.Select(t => t.Events), Events.Length, 3);
        foreach (var t in Types)
        {
            if (t.Token >> 24 != 2 || (t.Token & 0xffffff) == 0)
                throw Invalid(19);
            for (int j = 0; j < t.Properties.Count; j++)
            {
                var p = Properties[t.Properties.Start + j];
                Index(p.Get, t.Methods.Count, 4, true);
                Index(p.Set, t.Methods.Count, 4, true);
            }
            for (int j = 0; j < t.Events.Count; j++)
            {
                var e = Events[t.Events.Start + j];
                Index(e.Add, t.Methods.Count, 3, true);
                Index(e.Remove, t.Methods.Count, 3, true);
                Index(e.Raise, t.Methods.Count, 3, true);
            }
        }
        if (Images.Any(i => string.IsNullOrWhiteSpace(i.Name) || i.Name.StartsWith('.') || Path.HasExtension(i.Name) && !i.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) || i.Name.IndexOfAny(['/', '\\', ':']) >= 0)
            || Images.DistinctBy(i => i.Name).Count() != Images.Length)
            throw Invalid(20);
        for (int i = 0; i < Images.Length; i++)
        {
            if (Assemblies[Images[i].Assembly].Image != i)
                throw Invalid(21);
            var run = Images[i].Types;
            if (Types.AsSpan(Math.Max(0, run.Start), run.Count).ToArray().DistinctBy(t => t.Token).Count() != run.Count)
                throw Invalid(19);
        }
        ReferencedAssemblies = Read(23, p => Index(Int(p), Assemblies.Length, 23));
    }

    void ResolveEnumParents()
    {
        int enumType = Enumerable.Range(0, Types.Length)
            .Where(i => Types[i] is { Namespace: "System", Name: "Enum", Declaring: -1 })
            .OrderByDescending(i => Images[TypeImages[i]].Name is "mscorlib.dll" or "System.Private.CoreLib.dll")
            .Select(i => Types[i].Self).FirstOrDefault(-1);
        for (int i = 0; i < Types.Length; i++)
        {
            var t = Types[i];
            if ((t.Bits & 2) != 0)
                Types[i] = t with { Element = t.Parent, Parent = enumType };
        }
    }

    static int[] Owners(IEnumerable<Rows> ranges, int count, int t)
    {
        var owners = Enumerable.Repeat(-1, count).ToArray();
        int owner = 0;
        foreach (var r in ranges)
        {
            Range(r.Start, r.Count, count, t);
            for (int i = 0; i < r.Count; i++)
            {
                if (owners[r.Start + i] != -1)
                    throw Invalid(t);
                owners[r.Start + i] = owner;
            }
            owner++;
        }
        if (owners.Contains(-1))
            throw Invalid(t);
        return owners;
    }
    public Rows AttributeRanges(ImageRow image) => Range(image.AttributeStart, image.AttributeCount, Count(25, 8), 25);

    public ReadOnlySpan<byte> AttributeData(int index, out uint token)
    {
        int count = Count(25, 8);
        int row = tables[25].Start + 8 * Index(index, count, 25);
        token = (uint)Int(row);
        int start = Int(row + 4), end = index + 1 == count ? tables[24].Count : Int(row + 12);
        if (start < 0 || end < start || end > tables[24].Count) throw Invalid(24);
        return file.Bytes.Slice(tables[24].Start + start, end - start);
    }

    public int? MarkerConstructor(ImageRow image, uint token)
    {
        if (Version < 29 || image.AttributeCount == 0) return null;
        int count = Count(25, 8);
        var range = Range(image.AttributeStart, image.AttributeCount, count, 25);
        for (int i = range.Start; i < range.Start + range.Count; i++)
        {
            int row = tables[25].Start + 8 * i;
            if ((uint)Int(row) != token) continue;
            int start = Int(row + 4), end = i + 1 == count ? tables[24].Count : Int(row + 12);
            if (start < 0 || end > tables[24].Count || (long)end - start != 8) return null;
            var bytes = file.Bytes.Slice(tables[24].Start + start, 8);
            if (bytes[0] != 1 || bytes[5] != 0 || bytes[6] != 0 || bytes[7] != 0) return null;
            int method = Int(tables[24].Start + start + 1);
            return (uint)method < Methods.Length && Methods[method] is { Name: ".ctor", Parameters.Count: 0, Container: < 0 } ctor && (ctor.Flags & 16) == 0 ? method : null;
        }
        return null;
    }

    public bool HasCustomAttributes(ImageRow image, uint token)
    {
        if (image.AttributeCount == 0) return false;
        if (Version < 29) return true;
        var range = Range(image.AttributeStart, image.AttributeCount, Count(25, 8), 25);
        for (int i = range.Start; i < range.Start + range.Count; i++)
            if ((uint)Int(tables[25].Start + 8 * i) == token) return true;
        return false;
    }

    public ReadOnlySpan<byte> DefaultData(int index, int size)
    {
        if (index < 0)
            throw Invalid(8);
        Range(index, size, tables[8].Count, 8);
        return file.Bytes.Slice(tables[8].Start + index, size);
    }
}
