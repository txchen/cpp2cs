using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class DeclarationMetadata
{
    public static bool NativeGlobalsMatch(PEReader original, PEReader candidate, CSharpCompilation compilation)
    {
        var reader = original.GetMetadataReader();
        if (reader.GetModuleDefinition().GetCustomAttributes().Count != 0)
            return Matches(original, candidate, globalsOnly: true);
        using var bytes = new MemoryStream();
        // Roslyn emits module ref safety metadata only when the source declares a type.
        var empty = CSharpSyntaxTree.ParseText("internal interface Marker { }", compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions);
        if (!compilation.RemoveAllSyntaxTrees().AddSyntaxTrees(empty).Emit(bytes).Success) return false;
        bytes.Position = 0;
        using var snapshot = new PEReader(bytes);
        return Matches(original, candidate, true, null, snapshot.GetMetadataReader());
    }

    public static bool Matches(PEReader original, PEReader candidate, bool globalsOnly = false, IReadOnlyDictionary<uint, uint>? localTokens = null) =>
        Matches(original, candidate, globalsOnly, localTokens, null);

    static bool Matches(PEReader original, PEReader candidate, bool globalsOnly, IReadOnlyDictionary<uint, uint>? localTokens, MetadataReader? attributeSource)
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
            bool Same(MetadataReader source, CustomAttributeHandleCollection x, CustomAttributeHandleCollection y) =>
                Attributes(source, x) is { } first && Attributes(right, y) is { } second && first.SequenceEqual(second);
            var assemblySource = left.GetAssemblyDefinition().GetCustomAttributes().Count == 0 ? attributeSource ?? left : left;
            var moduleSource = left.GetModuleDefinition().GetCustomAttributes().Count == 0 ? attributeSource ?? left : left;
            if (!Same(assemblySource, assemblySource.GetAssemblyDefinition().GetCustomAttributes(), right.GetAssemblyDefinition().GetCustomAttributes())
                || !Same(moduleSource, moduleSource.GetModuleDefinition().GetCustomAttributes(), right.GetModuleDefinition().GetCustomAttributes())) return false;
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
        var rows = localTokens == null || globalsOnly ? [] : PairedRows.Create(left, right, localTokens);
        if (rows == null) return false;
        bool moved = rows.Count != 0;
        // Custom attributes can refer to remapped rows in the other sorted tables.
        foreach (var table in Enum.GetValues<TableIndex>().OrderBy(t => t == TableIndex.CustomAttribute))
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
            int sortColumn = PairedRows.SortColumn(table);
            if (moved && sortColumn >= 0)
            {
                int offset = schema.Take(sortColumn).Sum(c => c is 'd' or '*' ? 4 : 2);
                var order = Enumerable.Range(1, count).OrderBy(row =>
                {
                    var reader = x;
                    reader.Offset = (row - 1) * size + offset;
                    return PairedRows.Reference(rows, table, sortColumn, reader.ReadUInt16());
                }).ToArray();
                for (int i = 0; i < count; i++) if (order[i] != i + 1) rows[(table, order[i])] = i + 1;
            }
            for (int n = 0; n < count; n++)
            {
                int target = moved ? rows.GetValueOrDefault((table, n + 1), n + 1) : n + 1;
                y.Offset = (target - 1) * size;
                for (int column = 0; column < schema.Length; column++)
                {
                    switch (schema[column])
                    {
                        case '*':
                            if ((x.ReadUInt32() == 0) != (y.ReadUInt32() == 0)) return false;
                            break;
                        case '-': x.ReadUInt16(); y.ReadUInt16(); break;
                        case 'd': if (x.ReadUInt32() != y.ReadUInt32()) return false; break;
                        case 's':
                            string before = left.GetString(MetadataTokens.StringHandle(x.ReadUInt16())), after = right.GetString(MetadataTokens.StringHandle(y.ReadUInt16()));
                            if (before == after) break;
                            uint token = 0x06000001u + (uint)n;
                            if (table != TableIndex.MethodDef || localTokens?.TryGetValue(token, out uint paired) != true || paired != 0x06000000u + (uint)target || !SimpleScope.SameLocal(before, after)) return false;
                            break;
                        case 'b': if (!left.GetBlobBytes(MetadataTokens.BlobHandle(x.ReadUInt16())).AsSpan().SequenceEqual(right.GetBlobBytes(MetadataTokens.BlobHandle(y.ReadUInt16())))) return false; break;
                        default:
                            int l = x.ReadUInt16(), r = y.ReadUInt16();
                            // The paired parameter rows already establish each method's list boundaries.
                            if (moved && table == TableIndex.MethodDef && column == 5) break;
                            if ((moved ? PairedRows.Reference(rows, table, column, l) : l) != r) return false;
                            break;
                    }
                }
            }
        }
        return true;
    }
}
