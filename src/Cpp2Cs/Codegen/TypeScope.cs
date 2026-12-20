namespace Cpp2Cs;

static class TypeScope
{
    public static HashSet<string>? DeclaringTypes(Metadata catalog, IReadOnlyDictionary<string, int> indices, HashSet<string>? family) => family?.Select(key =>
    {
        int owner = catalog.Methods[indices[key]].Owner;
        return $"{catalog.Images[catalog.TypeImages[owner]].Name}!0x{catalog.Types[owner].Token:X8}";
    }).ToHashSet(StringComparer.Ordinal);

    public static (HashSet<string> Methods, HashSet<string> Types) Resolve(
        Metadata catalog, RuntimeTypes runtime, Func<string, bool> target,
        IReadOnlyList<string> exactTypes, IReadOnlyList<string> prefixes)
    {
        HashSet<string> matchedMethods = new(StringComparer.Ordinal);
        HashSet<string> matchedTypes = new(StringComparer.Ordinal);
        HashSet<string> matchedExact = new(StringComparer.Ordinal);
        HashSet<string> matchedPrefix = new(StringComparer.Ordinal);
        for (int t = 0; t < catalog.Types.Length; t++)
        {
            string imgName = catalog.Images[catalog.TypeImages[t]].Name;
            if (!target(imgName)) continue;
            string typeName = runtime.Name(t);
            bool hit = false;
            foreach (string filter in exactTypes)
            {
                if (typeName == filter || typeName.StartsWith(filter + "+", StringComparison.Ordinal))
                {
                    matchedExact.Add(filter);
                    hit = true;
                }
            }
            foreach (string prefix in prefixes)
            {
                if (typeName.StartsWith(prefix, StringComparison.Ordinal))
                {
                    matchedPrefix.Add(prefix);
                    hit = true;
                }
            }
            if (!hit) continue;
            matchedTypes.Add($"{imgName}!0x{catalog.Types[t].Token:X8}");
            var row = catalog.Types[t];
            for (int m = row.Methods.Start; m < row.Methods.Start + row.Methods.Count; m++)
                matchedMethods.Add($"{imgName}!0x{catalog.Methods[m].Token:X8}");
        }
        foreach (string filter in exactTypes)
            if (!matchedExact.Contains(filter))
                throw new InvalidDataException($"Unknown type: {filter}.");
        foreach (string prefix in prefixes)
            if (!matchedPrefix.Contains(prefix))
                throw new InvalidDataException($"No types matched prefix: {prefix}.");
        return (matchedMethods, matchedTypes);
    }
}
