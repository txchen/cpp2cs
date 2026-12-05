namespace Cpp2Cs;

static class ExtentParity
{
    public static Finding[] Compare(MethodContract original, int ilBytes)
    {
        if (original.CompleteExtent || ilBytes <= 0) return [];
        long bytes = 0;
        uint end = 0;
        foreach (var fragment in original.Fragments.OrderBy(f => f.Begin))
        {
            if (fragment.End <= fragment.Begin) return [];
            if (fragment.End <= end) continue;
            bytes += fragment.End - Math.Max(end, fragment.Begin);
            end = fragment.End;
        }
        if (bytes < 600 || bytes < 20L * ilBytes) return [];
        const string code = "ISIL_TRUNCATED_SIZE_GAP";
        return [new(code, "HIGH", null, $"{bytes} owned native bytes", $"{ilBytes} IL bytes", Reports.Fingerprint(new[] { original.Key, code, bytes.ToString(System.Globalization.CultureInfo.InvariantCulture), ilBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) }), false)];
    }
}
