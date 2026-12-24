using System.Reflection;
using System.Reflection.Metadata;

namespace Cpp2Cs;

sealed partial class NativeAssembly
{
    string? InterfacePrefix(StorageType contract, int container)
    {
        string name = runtime.Name(contract.Definition);
        if (contract.Code != 0x15) return name.Replace('+', '.');
        var arguments = contract.Arguments!;
        if (container < 0 || arguments.Where((a, i) => a.Code != 0x13 || a.Definition != i).Any()) return null;
        var parameters = catalog.Containers[container].Parameters;
        if (parameters.Count < arguments.Length) return null;

        string[] parts = name.Split('+');
        int used = 0;
        for (int i = 0; i < parts.Length; i++)
        {
            int tick = parts[i].IndexOf('`');
            if (tick < 0) continue;
            if (!int.TryParse(parts[i].AsSpan(tick + 1), out int count) || count <= 0 || count > arguments.Length - used) return null;
            var names = Enumerable.Range(parameters.Start + used, count).Select(n => catalog.GenericParameters[n].Name);
            parts[i] = parts[i][..tick] + "<" + string.Join(",", names) + ">";
            used += count;
        }
        return used == arguments.Length ? string.Join('.', parts) : null;
    }

    void AddOverrides(int index)
    {
        var type = catalog.Types[index];
        void Add(int native, int declaration, int target)
        {
            var method = catalog.Methods[declaration];
            EntityHandle declared = runtime.DeclarationSignature(native).Code == 0x15
                ? MemberReference(TypeHandle(native), Text(method.Name), MethodSignature(method))
                : Constructor(declaration);
            builder.AddMethodImplementation((TypeDefinitionHandle)types[index], methods[target], declared);
        }

        if ((type.Flags & (uint)TypeAttributes.Interface) != 0 && type.InterfaceOffsets.Count == 0)
        {
            // Default interface implementations can lack a class vtable slot.
            foreach (int n in Indices(type.Interfaces))
            {
                int native = catalog.Interfaces[n];
                var contract = runtime.DeclarationSignature(native);
                if (contract.Code is not (0x12 or 0x15) || (catalog.Types[contract.Definition].Flags & (uint)TypeAttributes.Interface) == 0) continue;
                if (InterfacePrefix(contract, type.Container) is not string prefix) continue;
                foreach (int d in Indices(catalog.Types[contract.Definition].Methods))
                {
                    var declaration = catalog.Methods[d];
                    if ((declaration.Flags & (ushort)MethodAttributes.Virtual) == 0) continue;
                    const MethodAttributes flags = MethodAttributes.Private | MethodAttributes.Virtual | MethodAttributes.Final;
                    string name = prefix + "." + declaration.Name;
                    var matches = Indices(type.Methods).Where(i => catalog.Methods[i].Name == name &&
                        ((MethodAttributes)catalog.Methods[i].Flags & (MethodAttributes.MemberAccessMask | flags)) == flags &&
                        MethodSignature(catalog.Methods[i]) == MethodSignature(declaration)).Take(2).ToArray();
                    if (matches is [int target]) Add(native, d, target);
                }
            }
        }
        foreach (int n in Indices(type.InterfaceOffsets))
        {
            var (native, offset) = catalog.InterfaceOffsets[n];
            var contract = runtime.DeclarationSignature(native);
            if (contract.Code is not (0x12 or 0x15) || (catalog.Types[contract.Definition].Flags & (uint)TypeAttributes.Interface) == 0)
                throw Invalid("interface offset type");
            foreach (int d in Indices(catalog.Types[contract.Definition].Methods))
            {
                var declaration = catalog.Methods[d];
                if (declaration.Slot == ushort.MaxValue || (declaration.Flags & (ushort)MethodAttributes.Static) != 0) continue;
                long slot = (long)offset + declaration.Slot;
                if (offset < 0 || slot >= type.Vtable.Count) throw Invalid("interface slot");
                uint entry = catalog.Vtable[type.Vtable.Start + (int)slot];
                int target = (int)((entry & 0x1ffffffe) >> 1);
                int kind = catalog.CanonicalUsageKind((int)(entry >> 29));
                if (kind == 6) target = runtime.SpecMethod(target);
                else if (kind != 3) continue;
                if ((uint)target >= catalog.Methods.Length) throw Invalid("interface method index");
                var body = catalog.Methods[target];
                if (body.Owner != index || target == d || (body.Name == declaration.Name && (body.Flags & 7) == (ushort)MethodAttributes.Public)) continue;
                Add(native, d, target);
            }
        }
    }
}
