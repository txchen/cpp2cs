using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace Cpp2Cs;

static class DeclarationMetadata
{
    public static bool Matches(PEReader original, PEReader candidate, bool globalsOnly = false)
    {
        var left = original.GetMetadataReader();
        var right = candidate.GetMetadataReader();
        if (globalsOnly)
        {
            static (string Assembly, string Method, string Value)[]? Attributes(MetadataReader reader, CustomAttributeHandleCollection handles)
            {
                var names = new CallNames(reader);
                List<(string, string, string)> values = [];
                foreach (var h in handles)
                {
                    var attribute = reader.GetCustomAttribute(h);
                    if (attribute.Constructor.Kind != HandleKind.MemberReference) return null;
                    var member = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                    if (member.Parent.Kind != HandleKind.TypeReference) return null;
                    var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
                    if (type.ResolutionScope.Kind != HandleKind.AssemblyReference) return null;
                    var assembly = reader.GetAssemblyReference((AssemblyReferenceHandle)type.ResolutionScope);
                    values.Add((assembly.GetAssemblyName().FullName, names.Method(attribute.Constructor)!, Convert.ToHexString(reader.GetBlobBytes(attribute.Value))));
                }
                return values.ToArray();
            }
            bool Same(CustomAttributeHandleCollection x, CustomAttributeHandleCollection y) =>
                Attributes(left, x) is { } first && Attributes(right, y) is { } second && first.SequenceEqual(second);
            if (!Same(left.GetAssemblyDefinition().GetCustomAttributes(), right.GetAssemblyDefinition().GetCustomAttributes())
                || !Same(left.GetModuleDefinition().GetCustomAttributes(), right.GetModuleDefinition().GetCustomAttributes())) return false;
        }
        var a = original.GetMetadata();
        var b = candidate.GetMetadata();
        // ECMA-335 columns: word, dword, row index, string index, blob index, MVID (-), body RVA (*).
        // Signatures and coded indices refer to rows. Compare them only in matching row contexts.
        string? Schema(TableIndex table) => table switch
        {
            TableIndex.Module => "ws-rr", TableIndex.TypeRef => "rss", TableIndex.TypeDef => "dssrrr",
            TableIndex.Field => "wsb", TableIndex.MethodDef => "*wwsbr", TableIndex.Param => "wws",
            TableIndex.InterfaceImpl => "rr", TableIndex.MemberRef => "rsb", TableIndex.Constant => "wrb",
            TableIndex.CustomAttribute => "rrb", TableIndex.FieldMarshal => "rb", TableIndex.DeclSecurity => "wrb",
            TableIndex.ClassLayout => "wdr", TableIndex.FieldLayout => "dr", TableIndex.StandAloneSig => "b",
            TableIndex.EventMap => "rr", TableIndex.Event => "wsr", TableIndex.PropertyMap => "rr",
            TableIndex.Property => "wsb", TableIndex.MethodSemantics => "wrr", TableIndex.MethodImpl => "rrr",
            TableIndex.ModuleRef => "s", TableIndex.TypeSpec => "b", TableIndex.ImplMap => "wrsr",
            TableIndex.Assembly => "dwwwwdbss", TableIndex.AssemblyRef => "wwwwdbssb",
            TableIndex.NestedClass => "rr", TableIndex.GenericParam => "wwrs", TableIndex.MethodSpec => "rb",
            TableIndex.GenericParamConstraint => "rr", _ => null
        };
        foreach (var table in Enum.GetValues<TableIndex>())
        {
            if (globalsOnly && table is not (TableIndex.Assembly or TableIndex.Module or TableIndex.DeclSecurity or TableIndex.File or TableIndex.ExportedType or TableIndex.ManifestResource or TableIndex.ModuleRef)) continue;
            int count = left.GetTableRowCount(table);
            if (count != right.GetTableRowCount(table)) return false;
            if (count == 0) continue;
            if (Schema(table) is not string schema) return false;
            int size = left.GetTableRowSize(table);
            // Small tables use two-byte heap and row indices. Leave wide layouts open.
            if (size != right.GetTableRowSize(table) || size != schema.Sum(c => c is 'd' or '*' ? 4 : 2)) return false;
            var x = a.GetReader(left.GetTableMetadataOffset(table), checked(size * count));
            var y = b.GetReader(right.GetTableMetadataOffset(table), checked(size * count));
            for (int n = 0; n < count; n++)
                foreach (char c in schema)
                {
                    switch (c)
                    {
                        case '*':
                            if ((x.ReadUInt32() == 0) != (y.ReadUInt32() == 0)) return false;
                            break;
                        case '-': x.ReadUInt16(); y.ReadUInt16(); break;
                        case 'd': if (x.ReadUInt32() != y.ReadUInt32()) return false; break;
                        case 's': if (left.GetString(MetadataTokens.StringHandle(x.ReadUInt16())) != right.GetString(MetadataTokens.StringHandle(y.ReadUInt16()))) return false; break;
                        case 'b': if (!left.GetBlobBytes(MetadataTokens.BlobHandle(x.ReadUInt16())).AsSpan().SequenceEqual(right.GetBlobBytes(MetadataTokens.BlobHandle(y.ReadUInt16())))) return false; break;
                        default: if (x.ReadUInt16() != y.ReadUInt16()) return false; break;
                    }
                }
        }
        return true;
    }
}
