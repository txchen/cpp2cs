using System.Reflection;
using System.Reflection.Metadata;

namespace Cpp2Cs;

sealed partial class NativeAssembly
{
    void AddOverrides(int index)
    {
        var type = catalog.Types[index];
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
                EntityHandle declared = contract.Code == 0x15
                    ? MemberReference(TypeHandle(native), Text(declaration.Name), MethodSignature(declaration))
                    : Constructor(d);
                builder.AddMethodImplementation((TypeDefinitionHandle)types[index], methods[target], declared);
            }
        }
    }
}
