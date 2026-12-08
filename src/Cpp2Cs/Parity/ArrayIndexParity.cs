namespace Cpp2Cs;

static class ArrayIndexParity
{
    public static Finding[] Compare(MethodContract original, MethodContract candidate, ulong imageBase)
    {
        if (!original.CompleteExtent || original.OpaqueHandler || !candidate.CompleteExtent ||
            original.ArrayIndexLoads.Length == 0 || candidate.ArrayIndexLoads.Length == 0)
            return [];

        var unresolvedArrays = original.ArrayIndexLoads.Concat(candidate.ArrayIndexLoads)
            .Where(load => load.Index == "?")
            .Select(load => load.Array)
            .ToHashSet(StringComparer.Ordinal);
        var nativeByKey = original.ArrayIndexLoads
            .Where(load => !unresolvedArrays.Contains(load.Array))
            .GroupBy(load => (load.Array, load.Index))
            .ToDictionary(group => group.Key, group => group.ToArray());
        var managedByKey = candidate.ArrayIndexLoads
            .Where(load => !unresolvedArrays.Contains(load.Array))
            .GroupBy(load => (load.Array, load.Index))
            .ToDictionary(group => group.Key, group => group.ToArray());

        List<Finding> findings = [];
        foreach (var (key, nativeLoads) in nativeByKey)
        {
            if (!managedByKey.TryGetValue(key, out var managedLoads)) continue;
            int[] nativeOffsets = [.. nativeLoads.Select(l => l.Offset).Distinct()];
            int[] managedOffsets = [.. managedLoads.Select(l => l.Offset).Distinct()];
            if (nativeOffsets is not [int nativeOffset] || managedOffsets is not [int managedOffset]) continue;
            if (nativeOffset == managedOffset || nativeOffset != 0 && managedOffset != 0) continue;

            string expected = Format(key.Array, key.Index, nativeOffset);
            string actual = Format(key.Array, key.Index, managedOffset);
            findings.Add(new(
                "ARRAY_INDEX_OFFSET_MISMATCH",
                "HIGH",
                $"0x{nativeLoads[0].Site - imageBase:X8}",
                expected,
                actual,
                Reports.Fingerprint(new[] { original.Key, "ARRAY_INDEX_OFFSET_MISMATCH", expected, actual }),
                false));
        }
        return [.. findings];
    }

    static string Format(string array, string index, int offset) => offset switch
    {
        0 => $"{array}[{index}]",
        > 0 => $"{array}[{index} + {offset}]",
        < 0 => $"{array}[{index} - {-offset}]"
    };
}
