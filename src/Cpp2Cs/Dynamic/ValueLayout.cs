namespace Cpp2Cs;

record ValueField(string Name, int Offset, ValueLayout Layout);
record ValueLayout(string Name, int Size, byte Code, ValueField[] Fields, string? Image = null,
    int InstanceSize = 0, ValueLayout? Element = null, bool ByRef = false, int Rank = 0, int Definition = -1)
{
    public bool Reference => Code is 14 or 0x12 or 0x14 or 0x1d;
    public bool Mutable => ByRef || Code is 0x12 or 0x14 or 0x1d;
    public ValueLayout Argument => ByRef ? new(Name, 8, 0x10, []) : this;
    public bool Floating => Code is 12 or 13;
    public bool Composite => Code == 0x11;
    public int HfaWidth
    {
        get
        {
            if (!Composite) return 0;
            var lanes = Lanes().ToArray();
            if (lanes.Length is < 1 or > 4 || !lanes[0].Layout.Floating) return 0;
            int width = lanes[0].Layout.Size;
            return lanes.Length * width == Size && lanes.All(l => l.Layout.Code == lanes[0].Layout.Code) ? width : 0;
        }
    }

    public IEnumerable<(int Offset, ValueLayout Layout)> Lanes(int start = 0)
    {
        if (!Composite)
        {
            yield return (start, this);
            yield break;
        }
        foreach (var field in Fields)
            foreach (var lane in field.Layout.Lanes(start + field.Offset))
                yield return lane;
    }

    public byte[] Clean(ReadOnlySpan<byte> bytes)
    {
        if (!Composite) return bytes.ToArray();
        byte[] result = new byte[Size];
        foreach (var (offset, lane) in Lanes())
            bytes.Slice(offset, lane.Size).CopyTo(result.AsSpan(offset));
        return result;
    }

    public static ValueLayout Resolve(Metadata metadata, RuntimeTypes types, int type)
    {
        int remaining = 256;
        ValueLayout Read(StorageType signature, string name, int depth, int objects, bool insideStruct)
        {
            if (depth > 16 || --remaining < 0) throw new InvalidDataException("unknown_layout");
            byte code = signature.Code;
            int size = code switch
            {
                2 or 4 or 5 => 1,
                3 or 6 or 7 => 2,
                8 or 9 or 12 => 4,
                10 or 11 or 13 => 8,
                _ => 0
            };
            if (insideStruct && code is not (>= 4 and <= 13 or 0x11))
                throw new InvalidDataException("non_blittable");
            if (size != 0) return new(name, size, code, []);
            if (code == 1 && depth == 0) return new(name, 0, code, []);
            if (code == 14) return new(name, 8, code, []);
            if (code is 0x14 or 0x1d)
            {
                int rank = code == 0x1d ? 1 : signature.Rank;
                if (code == 0x14 && (rank is not (2 or 3) || signature.Sizes is { Length: > 0 } ||
                    signature.LowerBounds?.Any(n => n != 0) == true))
                    throw new InvalidDataException("unsupported_array");
                var element = Read(signature.Arguments![0], name[..^(rank + 1)], depth + 1, objects, false);
                if (element.Element != null) throw new InvalidDataException("unsupported_array");
                return new(name, 8, code, [], Element: element, Rank: rank);
            }
            if (code is not (0x11 or 0x12))
                throw new InvalidDataException(code switch
                {
                    0x15 or 0x13 or 0x1e => "generic_method",
                    0xf or 0x18 or 0x19 => "pointer", _ => "non_blittable"
                });
            int owner = signature.Definition;
            var row = metadata.Types[owner];
            string image = metadata.Images[metadata.TypeImages[owner]].Name;
            bool poco = code == 0x12;
            if (row.Container >= 0) throw new InvalidDataException("generic_method");
            if (poco)
            {
                if (++objects > 3) throw new InvalidDataException("object_depth_exceeded");
                if (name.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                    (row.Flags & 0xa0) != 0 || row.Parent < 0 || types.Type(row.Parent) != "System.Object")
                    throw new InvalidDataException("unsupported_class");
            }
            if ((row.Bits & 1) != (poco ? 0u : 1u) || types.InstanceSize(owner) is not int boxed ||
                boxed is < 16 or > 4112) throw new InvalidDataException("unknown_layout");
            int length = poco ? boxed : boxed - 16;
            List<ValueField> fields = [];
            for (int i = 0; i < row.Fields.Count; i++)
            {
                var field = metadata.Fields[row.Fields.Start + i];
                if (types.IsStaticField(field.Type))
                {
                    if (poco && (types.Attributes(field.Type) & 0x40) == 0)
                        throw new InvalidDataException("global_access");
                    continue;
                }
                var layout = Read(types.DeclarationSignature(field.Type), types.Type(field.Type), depth + 1, objects, !poco);
                int offset = types.FieldOffset(owner, i);
                if (offset < (poco ? 16 : 0) || offset > length - layout.Size)
                    throw new InvalidDataException("unknown_layout");
                fields.Add(new(field.Name, offset, layout));
            }
            fields.Sort((a, b) => a.Offset.CompareTo(b.Offset));
            if ((!poco && fields.Count == 0) || fields.Zip(fields.Skip(1)).Any(p => p.First.Offset + p.First.Layout.Size > p.Second.Offset))
                throw new InvalidDataException("unknown_layout");
            if (poco) return new(name, 8, code, [.. fields], image, length, Definition: owner);
            if ((row.Bits & 2) != 0)
            {
                if (fields is not [{ Offset: 0, Layout: var value }] || value.Code is < 4 or > 11 || length != value.Size)
                    throw new InvalidDataException("unknown_layout");
                return new(name, length, value.Code, [], image);
            }
            return new(name, length, code, [.. fields], image);
        }
        var signature = types.DeclarationSignature(type);
        string name = types.Type(type);
        if (signature.Code != 0x10) return Read(signature, name, 0, 0, false);
        var value = Read(signature.Arguments![0], name[..^1], 0, 0, false);
        if (value.Reference || value.Size == 0) throw new InvalidDataException("non_blittable");
        return value with { ByRef = true };
    }
}
