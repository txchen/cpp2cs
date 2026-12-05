using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

record Usage(int Kind, int Index, string Value);
record MethodSignature(string Name, string[] Parameters, string Result, string[] Arguments)
{
    public override string ToString() => $"{Name}({string.Join(",", Parameters)})->{Result}";
}

sealed class RuntimeTypes(PeImage pe, Metadata metadata, Registration registration)
{
    static InvalidDataException Invalid(string table) => new($"Invalid {table} index or type cycle.");

    public int Declaring(int index) => metadata.Types[index].Declaring < 0 ? -1 : Definition(Descriptor(metadata.Types[index].Declaring));

    public string Name(int type)
    {
        HashSet<int> path = [];
        string Visit(int i)
        {
            if ((uint)i >= metadata.Types.Length || path.Count >= 128 || !path.Add(i))
                throw Invalid("types");
            var t = metadata.Types[i];
            if (t.Declaring >= 0)
                return Visit(Declaring(i)) + "+" + t.Name;
            return t.Namespace.Length == 0 ? t.Name : t.Namespace + "." + t.Name;
        }
        return Visit(type);
    }

    int Definition(ulong descriptor)
    {
        HashSet<ulong> path = [];
        while (path.Count < 128 && path.Add(descriptor))
        {
            switch ((Integer(descriptor + 8) >> 16) & 255)
            {
                case 0x11:
                case 0x12:
                    return Integer(descriptor);
                case 0x15:
                    descriptor = pe.Word(pe.Word(descriptor));
                    break;
                default:
                    throw Invalid("declaring types");
            }
        }
        throw Invalid("declaring types");
    }

    int Integer(ulong p) => BinaryPrimitives.ReadInt32LittleEndian(pe.Read(p, 4, SectionCharacteristics.MemRead));
    ulong Descriptor(int i) => (uint)i < registration.TypeCount ? pe.Word(registration.Types + 8UL * (uint)i) : throw Invalid("runtime types");
    public string Type(int i) => Decode(Descriptor(i), [], []);

    public bool IsReference(int type)
    {
        ulong descriptor = Descriptor(type);
        uint bits = (uint)Integer(descriptor + 8);
        if ((bits & (1u << registration.ByRefBit)) != 0) return false;
        uint kind = bits >> 16 & 255;
        return kind is 0x0e or 0x12 or 0x14 or 0x1c or 0x1d || kind == 0x15 && (metadata.Types[Definition(descriptor)].Bits & 1) == 0;
    }

    public bool? NeedsBuffer(int type)
    {
        var descriptor = Descriptor(type);
        uint bits = (uint)Integer(descriptor + 8);
        if ((bits & (1u << registration.ByRefBit)) != 0) return false;
        uint kind = bits >> 16 & 255;
        if (kind is 0x13 or 0x1e or 0x16) return null;
        if (kind is not (0x11 or 0x15)) return false;
        int definition = Definition(descriptor);
        if ((uint)definition >= metadata.Types.Length) throw Invalid("type definitions");
        if ((metadata.Types[definition].Bits & 1) == 0) return false;
        if (kind == 0x15) return null;
        return ValueSize(definition) is int size ? Win64.HiddenBuffer(size) : null;
    }

    public int? ValueSize(int definition)
    {
        if ((metadata.Types[definition].Bits & 1) == 0) return null;
        ulong sizes = pe.Word(registration.MetadataAddress + 104);
        ulong row = pe.Word(sizes + 8u * (uint)definition);
        if (row == 0) return null;
        int boxed = Integer(row);
        return boxed <= 16 ? null : boxed - 16;
    }

    public (int Owner, int Instance)? InterfaceType(int type)
    {
        ulong descriptor = Descriptor(type);
        int kind = (Integer(descriptor + 8) >> 16) & 255;
        if (kind is not (0x12 or 0x15)) return null;
        int owner = Definition(descriptor);
        if ((uint)owner >= metadata.Types.Length || (metadata.Types[owner].Flags & 32) == 0) return null;
        if (kind == 0x12) return (owner,-1);
        ulong inst = pe.Word(pe.Word(descriptor) + 8);
        for (int n = 0; n < registration.InstanceCount; n++)
            if (pe.Word(registration.Instances + 8UL * (uint)n) == inst) return (owner,n);
        return null;
    }

    public ushort Attributes(int type) => (ushort)Integer(Descriptor(type) + 8);
    public bool IsStaticField(int type) => (Integer(Descriptor(type) + 8) & 16) != 0;

    public string StorageType(int type)
    {
        ulong descriptor = Descriptor(type);
        if (((Integer(descriptor + 8) >> 16) & 255) == 0x11)
        {
            int index = Integer(descriptor);
            if ((uint)index >= metadata.Types.Length) throw Invalid("types");
            var definition = metadata.Types[index];
            if ((definition.Bits & 2) != 0) return Type(definition.Element);
        }
        return Type(type);
    }

    public object? Default(DefaultRow row)
    {
        ulong descriptor = Descriptor(row.Type);
        int type = row.Type;
        if (((Integer(descriptor + 8) >> 16) & 255) == 0x11)
        {
            int index = Integer(descriptor);
            if ((uint)index >= metadata.Types.Length)
                throw Invalid("types");
            if ((metadata.Types[index].Bits & 2) != 0)
                type = metadata.Types[index].Element;
        }
        return DefaultValues.Read(metadata, row, Type(type));
    }

    string Decode(ulong p, HashSet<ulong> path, Dictionary<int, string> arguments)
    {
        if (path.Count >= 128 || !path.Add(p))
            throw Invalid("runtime types");
        try
        {
            uint bits = (uint)Integer(p + 8);
            string Element() => Decode(pe.Word(p), path, arguments);
            string Parameter(bool method)
            {
                int index = Integer(p);
                if ((uint)index >= metadata.GenericParameters.Length)
                    throw Invalid("generic parameters");
                var parameter = metadata.GenericParameters[index];
                if (metadata.Containers[parameter.Container].IsMethod != method)
                    throw Invalid("generic parameters");
                return arguments.GetValueOrDefault(index, parameter.Name);
            }
            string ArrayType()
            {
                ulong array = pe.Word(p);
                int rank = pe.Read(array + 8, 1, SectionCharacteristics.MemRead)[0];
                if (rank is < 1 or > 32)
                    throw Invalid("array types");
                return Decode(pe.Word(array), path, arguments) + "[" + (rank == 1 ? "*" : new string(',', rank - 1)) + "]";
            }
            string Generic()
            {
                ulong generic = pe.Word(p);
                string definition = Decode(pe.Word(generic), path, arguments);
                return definition + Format(Arguments(pe.Word(generic + 8), path, arguments));
            }
            string value = ((bits >> 16) & 255) switch
            {
                1 => "System.Void",
                2 => "System.Boolean",
                3 => "System.Char",
                4 => "System.SByte",
                5 => "System.Byte",
                6 => "System.Int16",
                7 => "System.UInt16",
                8 => "System.Int32",
                9 => "System.UInt32",
                10 => "System.Int64",
                11 => "System.UInt64",
                12 => "System.Single",
                13 => "System.Double",
                14 => "System.String",
                0x14 => ArrayType(),
                0x16 => "System.TypedReference",
                24 => "System.IntPtr",
                25 => "System.UIntPtr",
                28 => "System.Object",
                0x11 or 0x12 => Name(Integer(p)),
                0x1d => Element() + "[]",
                0xf => Element() + "*",
                0x10 => Element() + "&",
                0x13 => Parameter(false),
                0x1e => Parameter(true),
                0x15 => Generic(),
                _ => throw new InvalidDataException("Unsupported runtime type.")
            };
            return (bits & (1u << registration.ByRefBit)) == 0 ? value : value + "&";
        }
        finally { path.Remove(p); }
    }

    static string Format(string[] args) => args.Length == 0 ? "" : "<" + string.Join(",", args) + ">";

    string[] Arguments(ulong p, HashSet<ulong> path, Dictionary<int, string> arguments)
    {
        int count = Integer(p);
        if (count <= 0 || count > 65535)
            throw Invalid("generic instances");
        ulong array = pe.Word(p + 8);
        pe.Read(array, count * 8, SectionCharacteristics.MemRead);
        return Enumerable.Range(0, count).Select(i => Decode(pe.Word(array + 8u * (uint)i), path, arguments)).ToArray();
    }

    string Bind(int instance, int container, Dictionary<int, string> arguments)
    {
        if (instance == -1)
        {
            if (container == -1) return "";
            var open=metadata.Containers[container].Parameters;
            return Format(Enumerable.Range(Math.Max(0,open.Start),open.Count).Select(i=>metadata.GenericParameters[i].Name).ToArray());
        }
        if ((uint)instance >= registration.InstanceCount || (uint)container >= metadata.Containers.Length)
            throw Invalid("generic instances");
        var actuals = Arguments(pe.Word(registration.Instances + 8UL * (uint)instance), [], arguments);
        var formals = metadata.Containers[container].Parameters;
        if (formals.Count != actuals.Length)
            throw Invalid("generic instances");
        for (int i = 0; i < formals.Count; i++)
            arguments.Add(formals.Start + i, actuals[i]);
        return Format(actuals);
    }

    public string Method(int index, int classInst = -1, int methodInst = -1) => Signature(index,classInst,methodInst).ToString();

    public MethodSignature Signature(int index, int classInst = -1, int methodInst = -1)
    {
        if ((uint)index >= metadata.Methods.Length)
            throw Invalid("methods");
        var m = metadata.Methods[index];
        var image = metadata.Images[metadata.TypeImages[m.Owner]];
        Dictionary<int, string> arguments = [];
        string classArguments = Bind(classInst, metadata.Types[m.Owner].Container, arguments);
        string methodArguments = Bind(methodInst, m.Container, arguments);
        string Bound(int i) => Decode(Descriptor(i), [], arguments);
        var parameters = Enumerable.Range(Math.Max(0, m.Parameters.Start), m.Parameters.Count).Select(i => Bound(metadata.Parameters[i].Type));
        return new($"{image.Name}!{Name(m.Owner)}{classArguments}::{m.Name}{methodArguments}", parameters.ToArray(), Bound(m.Result), arguments.Values.ToArray());
    }

    public Usage? Slot(ulong address)
    {
        if (!pe.IsDataWord(address)) return null;
        ulong raw = pe.Word(address);
        if (raw >> 32 != 0 || (raw & 1) == 0)
            return null;
        int kind = (int)(raw >> 29), index = (int)((raw & 0x1ffffffe) >> 1);
        try { return UsageAt(kind, index); }
        catch (InvalidDataException) { return null; }
    }

    Usage? UsageAt(int kind, int index)
    {
        string Identity(int i, int c = -1, int m = -1) => Method(i, c, m) + $" [0x{metadata.Methods[i].Token:X8}]";
        switch (kind)
        {
            case 1:
            case 2:
                return new(kind, index, Type(index));
            case 3:
                return new(kind, index, Identity(index));
            case 5:
                return new(kind, index, metadata.Literal(index));
            case 6:
                if ((uint)index >= registration.Specs.Length)
                    return null;
                var s = registration.Specs[index];
                return new(kind, index, Identity(s.Method, s.ClassInst, s.MethodInst));
            default:
                return null;
        }
    }
}
