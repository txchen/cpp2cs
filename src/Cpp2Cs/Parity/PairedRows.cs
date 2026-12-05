using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;

namespace Cpp2Cs;

static class PairedRows
{
    public static Dictionary<(TableIndex, int), int>? Create(MetadataReader left, MetadataReader right, IReadOnlyDictionary<uint, uint> pairs)
    {
        var moves = pairs.Where(p => p.Key != p.Value).ToArray();
        Dictionary<(TableIndex, int), int> rows = [];
        if (moves.Length == 0) return rows;
        if (left.MethodDefinitions.Count != right.MethodDefinitions.Count || !moves.Select(p => p.Key).ToHashSet().SetEquals(moves.Select(p => p.Value))) return null;
        foreach (var (before, after) in moves)
        {
            int n = (int)(before & 0xffffff), m = (int)(after & 0xffffff);
            if (before >> 24 != 6 || after >> 24 != 6 || n < 1 || m < 1 || n > left.MethodDefinitions.Count || m > right.MethodDefinitions.Count) return null;
            var original = left.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(n));
            var candidate = right.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(m));
            string name = left.GetString(original.Name);
            if (original.GetDeclaringType() != candidate.GetDeclaringType() || !name.Contains(">g__", StringComparison.Ordinal) || !SimpleScope.SameLocal(name, right.GetString(candidate.Name))) return null;
            rows.Add((TableIndex.MethodDef, n), m);
        }
        int paramCount = left.GetTableRowCount(TableIndex.Param);
        if (paramCount != right.GetTableRowCount(TableIndex.Param)) return null;
        HashSet<int> originalParams = [], candidateParams = [];
        foreach (var handle in left.MethodDefinitions)
        {
            int n = MetadataTokens.GetRowNumber(handle);
            var target = MetadataTokens.MethodDefinitionHandle(rows.GetValueOrDefault((TableIndex.MethodDef, n), n));
            var a = left.GetMethodDefinition(handle).GetParameters();
            var b = right.GetMethodDefinition(target).GetParameters();
            if (a.Count != b.Count) return null;
            foreach (var (x, y) in a.Zip(b))
            {
                int i = MetadataTokens.GetRowNumber(x), j = MetadataTokens.GetRowNumber(y);
                if (!originalParams.Add(i) || !candidateParams.Add(j) || i < 1 || j < 1 || i > paramCount || j > paramCount) return null;
                if (i != j) rows.Add((TableIndex.Param, i), j);
            }
        }
        return originalParams.Count == paramCount ? rows : null;
    }

    public static int SortColumn(TableIndex table) => table switch
    {
        TableIndex.CustomAttribute or TableIndex.FieldMarshal or TableIndex.GenericParamConstraint => 0,
        TableIndex.Constant or TableIndex.DeclSecurity or TableIndex.ImplMap => 1,
        TableIndex.GenericParam => 2,
        _ => -1
    };

    public static int Reference(Dictionary<(TableIndex, int), int> rows, TableIndex table, int column, int value)
    {
        // ECMA-335 II.24.2.6 defines the tag and row bits for each coded index.
        int Map(TableIndex target, int bits, int tag)
        {
            int row = value >> bits;
            return (value & ((1 << bits) - 1)) == tag && rows.TryGetValue((target, row), out int paired) ? (paired << bits) | tag : value;
        }
        return (table, column) switch
        {
            (TableIndex.CustomAttribute, 0) => (value & 31) switch
            {
                0 => Map(TableIndex.MethodDef, 5, 0), 4 => Map(TableIndex.Param, 5, 4), 8 => Map(TableIndex.DeclSecurity, 5, 8),
                19 => Map(TableIndex.GenericParam, 5, 19), 20 => Map(TableIndex.GenericParamConstraint, 5, 20), _ => value
            },
            (TableIndex.CustomAttribute, 1) => Map(TableIndex.MethodDef, 3, 2),
            (TableIndex.MemberRef, 0) => Map(TableIndex.MethodDef, 3, 3),
            (TableIndex.Constant, 1) => Map(TableIndex.Param, 2, 1),
            (TableIndex.FieldMarshal, 0) => Map(TableIndex.Param, 1, 1),
            (TableIndex.DeclSecurity, 1) => Map(TableIndex.MethodDef, 2, 1),
            (TableIndex.MethodSemantics, 1) => Map(TableIndex.MethodDef, 0, 0),
            (TableIndex.MethodImpl, 1 or 2) or (TableIndex.MethodSpec, 0) => Map(TableIndex.MethodDef, 1, 0),
            (TableIndex.ImplMap, 1) or (TableIndex.GenericParam, 2) => Map(TableIndex.MethodDef, 1, 1),
            (TableIndex.GenericParamConstraint, 0) => Map(TableIndex.GenericParam, 0, 0),
            _ => value
        };
    }
}
