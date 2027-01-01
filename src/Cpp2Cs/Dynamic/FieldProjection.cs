using System.Reflection;

namespace Cpp2Cs;

record StaticSlot(FieldInfo Field, int Owner, int Offset, ValueLayout Layout)
{
    public string Path => $"static.{Field.DeclaringType!.FullName}.{Field.Name}";
}

sealed class FieldProjection(Metadata metadata, RuntimeTypes types, Leaf leaf, Func<string, string, string, string> managedName)
{
    readonly HashSet<(string Assembly, string Owner, string Field)> selected = [];
    readonly HashSet<FieldInfo> globals = [];
    readonly Dictionary<int, ValueLayout> layouts = [];
    int remaining = 256;

    public void Include(FieldInfo field)
    {
        var type = field.DeclaringType!;
        if (type.ContainsGenericParameters || type.IsGenericType && !field.IsStatic) throw new InvalidDataException("generic_method");
        if (field.IsStatic) globals.Add(field);
        else if (!type.IsValueType) selected.Add((type.Assembly.GetName().Name!, type.FullName!, field.Name));
    }

    string Assembly(int owner) => metadata.Assemblies[metadata.Images[metadata.TypeImages[owner]].Assembly].Name;

    public string Member(int owner, string field)
    {
        string name = managedName(Assembly(owner), types.Name(owner), field);
        var fields = metadata.Types[owner].Fields;
        if (name != field && Enumerable.Range(fields.Start, fields.Count).Any(i => metadata.Fields[i].Name == name))
            throw new InvalidDataException("unknown_layout");
        return name;
    }

    ValueLayout Project(ValueLayout value, int depth = 0)
    {
        if (value.Element != null) return value with { Element = Project(value.Element, depth) };
        if (value.Code != 0x12 || value.Definition < 0) return value;
        if (depth >= 3) throw new InvalidDataException("object_depth_exceeded");
        if (layouts.TryGetValue(value.Definition, out var previous)) return previous;
        List<ValueField> fields = [];
        int owner = value.Definition;
        bool genericBase = false;
        for (int level = 0; ; level++)
        {
            if (level >= 32) throw new InvalidDataException("unknown_layout");
            var row = metadata.Types[owner];
            string name = types.Name(owner), assembly = Assembly(owner);
            var required = selected.Where(s => s.Owner == name && s.Assembly == assembly).Select(s => s.Field).ToHashSet();
            genericBase |= row.Container >= 0;
            if (genericBase && required.Count != 0) throw new InvalidDataException("generic_method");
            for (int i = 0; !genericBase && i < row.Fields.Count; i++)
            {
                var field = metadata.Fields[row.Fields.Start + i];
                if (types.IsStaticField(field.Type)) continue;
                int offset = types.FieldOffset(owner, i);
                string member = Member(owner, field.Name);
                if (!required.Remove(member) && !leaf.Accesses.Any(a =>
                    a.Owner == value.Definition && offset >= a.Offset && offset < a.Offset + a.Width)) continue;
                if (--remaining < 0) throw new InvalidDataException("unknown_layout");
                var layout = Project(ValueLayout.Resolve(metadata, types, field.Type), depth + 1);
                if (layout.ByRef || layout.Size == 0 || offset < 16 || offset > value.InstanceSize - layout.Size)
                    throw new InvalidDataException("unknown_layout");
                fields.Add(new(member, offset, layout, name, assembly));
            }
            if (required.Count != 0) throw new InvalidDataException("unknown_layout");
            if (row.Parent < 0 || types.Type(row.Parent) == "System.Object") break;
            var parent = types.DeclarationSignature(row.Parent);
            if (parent.Code is not (0x12 or 0x15)) throw new InvalidDataException("unsupported_class");
            owner = parent.Definition;
        }
        fields.Sort((a, b) => a.Offset.CompareTo(b.Offset));
        if (fields.Zip(fields.Skip(1)).Any(p => p.First.Offset + p.First.Layout.Size > p.Second.Offset))
            throw new InvalidDataException("unknown_layout");
        var result = value with { Fields = [.. fields] };
        layouts.Add(value.Definition, result);
        return result;
    }

    public ValueLayout StaticOwner(int owner)
    {
        var descriptors = leaf.Classes.Values.Where(v => v.Definition == owner).DistinctBy(v => (v.Name, v.Image, v.TypeArgument)).ToArray();
        if (descriptors.Length != 1) throw new InvalidDataException("global_access");
        return descriptors[0];
    }

    StaticSlot Static(FieldInfo field)
    {
        var type = field.DeclaringType!;
        if (leaf.StaticOffset is not (>= 8 and <= GuestHeap.VtableOffset - 16) || leaf.StaticOffset % 8 != 0 ||
            leaf.ClassChecks.Any(c => (c.Offset & ~7UL) == leaf.StaticOffset) || field.IsInitOnly || field.IsLiteral ||
            field.IsDefined(typeof(ThreadStaticAttribute), false))
            throw new InvalidDataException("global_access");
        var definition = type.IsGenericType ? type.GetGenericTypeDefinition() : type;
        var owners = leaf.Classes.Values.Where(v => v.Definition >= 0 && types.Name(v.Definition) == definition.FullName &&
            Assembly(v.Definition) == type.Assembly.GetName().Name).Select(v => v.Definition).Distinct().ToArray();
        if (owners.Length != 1) throw new InvalidDataException("global_access");
        int owner = owners[0];
        var descriptor = StaticOwner(owner);
        if (type.IsGenericType)
        {
            if (descriptor.Singleton is not { } singleton || singleton.Name != field.Name ||
                type.GetGenericArguments() is not [var argument] || argument != field.FieldType ||
                argument.FullName != types.Name(descriptor.TypeArgument) ||
                argument.Assembly.GetName().Name != Assembly(descriptor.TypeArgument))
                throw new InvalidDataException("generic_method");
            var concrete = ValueLayout.Resolve(metadata, types, metadata.Types[descriptor.TypeArgument].Self);
            if (concrete.Code != 0x12 || concrete.Definition != descriptor.TypeArgument)
                throw new InvalidDataException("unknown_layout");
            return new(field, owner, 0, Project(concrete));
        }
        var fields = metadata.Types[owner].Fields;
        for (int i = 0; i < fields.Count; i++)
        {
            var row = metadata.Fields[fields.Start + i];
            if (!types.IsStaticField(row.Type) || (types.Attributes(row.Type) & 0x60) != 0 ||
                Member(owner, row.Name) != field.Name) continue;
            int offset = types.FieldOffset(owner, i);
            var layout = Project(ValueLayout.Resolve(metadata, types, row.Type));
            if (offset < 0 || offset > 4096 - layout.Size || layout.ByRef || layout.Size == 0)
                throw new InvalidDataException("global_access");
            return new(field, owner, offset, layout);
        }
        throw new InvalidDataException("global_access");
    }

    public void Apply()
    {
        if (globals.Count > 32) throw new InvalidDataException("global_access");
        leaf.Statics = globals.Select(Static).OrderBy(s => s.Owner).ThenBy(s => s.Offset).ToArray();
        if (leaf.Statics.Zip(leaf.Statics.Skip(1)).Any(p => p.First.Owner == p.Second.Owner &&
            p.First.Offset + p.First.Layout.Size > p.Second.Offset)) throw new InvalidDataException("global_access");
        leaf.Inputs = [.. leaf.Inputs.Select(v => Project(v)), .. leaf.Statics.Select(s => s.Layout)];
        leaf.Result = Project(leaf.Result);
        foreach (var (address, layout) in leaf.Classes)
            if (layout.InstanceSize != 0 || layout.Element != null) leaf.Classes[address] = Project(layout);
    }
}
