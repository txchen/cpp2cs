using System.Globalization;
using System.Reflection;

namespace Cpp2Cs;

static class DynamicCommand
{
    public static int Run(Dictionary<string, string> options, SortedSet<string> assemblies,
        List<string> references, List<string> dummies, IBinaryImage image, Metadata metadata,
        Registration registration, RuntimeTypes types)
    {
        string? Arg(string key) => options.GetValueOrDefault(key);
        int Number(string key, int fallback, int minimum = 1)
        {
            if (Arg(key) is not string text) return fallback;
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) || value < minimum)
                throw new InvalidDataException($"Invalid {key}.");
            return value;
        }
        if (image.Format == BinaryFormat.Elf64SysV)
            throw new InvalidDataException("Use Win64 PE, AArch64 ELF or arm64 Mach-O with verify-dynamic.");
        if (options.ContainsKey("--in") == options.ContainsKey("--assemblies"))
            throw new InvalidDataException("Use either --in DIR or --assemblies DIR.");
        if (Arg("--json") is string output)
        {
            var inputs = references.Concat(dummies).Append(options["--binary"]).Append(options["--metadata"])
                .Append(Arg("--unicorn") ?? Environment.GetEnvironmentVariable("CPP2CS_UNICORN_LIBRARY"));
            if (Directory.Exists(output) || inputs.Any(p => !string.IsNullOrWhiteSpace(p) &&
                Path.GetFullPath(p).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase)) ||
                File.Exists(output) && Path.GetExtension(output).ToLowerInvariant() is ".cs" or ".dll")
                throw new InvalidDataException("Use separate input and report files.");
        }
        int cases = Number("--cases", 100), seed = Number("--seed", 1, int.MinValue);
        int budget = Number("--max-instructions", 100000);
        int ulp = Number("--float-ulp", 0, 0);
        if (!double.TryParse(Arg("--float-epsilon") ?? "0", NumberStyles.Float, CultureInfo.InvariantCulture, out double epsilon)
            || !double.IsFinite(epsilon) || epsilon < 0)
            throw new InvalidDataException("Use a finite, nonnegative --float-epsilon.");
        string? filter = Arg("--method");
        var selected = metadata.Images.Where(i => (assemblies.Count == 0 || assemblies.Contains(i.Name)) &&
            (filter == null || filter.StartsWith(i.Name + "!", StringComparison.Ordinal))).ToArray();
        bool classify = options.ContainsKey("--classify-only");
        using var unicorn = classify ? null : new Unicorn(Arg("--unicorn"));
        using var runner = new ManagedRunner(Arg("--assemblies"), Arg("--in"), references, dummies, metadata, types, selected);
        using var sandbox = unicorn == null ? null : new Sandbox(unicorn, image);
        var report = new DynamicReport { Seed = seed, ClassifyOnly = classify };
        var eligibility = new Eligibility(image, metadata, registration, types);
        var images = selected.Select(i => i.Name).ToHashSet(StringComparer.Ordinal);
        for (int index = 0; index < metadata.Methods.Length; index++)
        {
            var row = metadata.Methods[index];
            string name = metadata.Images[metadata.TypeImages[row.Owner]].Name;
            if (!images.Contains(name)) continue;
            string key = $"{name}!0x{row.Token:X8}";
            if (filter != null && key != filter) continue;
            string? reason = eligibility.Check(index, out var leaf);
            ManagedMethod? method = null;
            string signature = "";
            if (reason == null)
            {
                signature = types.Method(index);
                reason = runner.Bind(name, signature, leaf!, classify, out method);
            }
            if (reason != null) report.Methods.Add(new(key, "skipped:" + reason));
            else if (sandbox == null) report.Methods.Add(new(key, "eligible"));
            else report.Methods.Add(Test(key, signature, registration.Entries[index], image.Base, leaf!, method!,
                sandbox, cases, seed, budget, new((ulong)ulp, epsilon)));
        }
        if (filter != null && report.Methods.Count == 0) throw new InvalidDataException("Unknown method key.");
        return report.Finish(Arg("--json"), options.ContainsKey("--require-coverage"));
    }

    static DynamicResult Test(string key, string signature, ulong entry, ulong imageBase, Leaf leaf,
        ManagedMethod method, Sandbox sandbox, int cases, int seed, int budget, ValueComparison comparison)
    {
        int index = 0;
        foreach (var inputs in CaseGenerator.Generate(leaf, cases, seed))
        {
            try
            {
                Difference? Run() => sandbox.Run(entry, leaf, inputs, budget).Compare(method.Run(inputs, leaf), leaf, comparison);
                if (Run() is { } diff)
                {
                    CaseGenerator.Minimize(leaf, inputs, () =>
                    {
                        try
                        {
                            if (Run() is not { } reduced || reduced.Path != diff.Path) return false;
                            diff = reduced;
                            return true;
                        }
                        catch (Exception ex) when (ex is InvalidOperationException or TargetInvocationException) { return false; }
                    });
                    return new(key, "mismatched", index + 1, Counterexample: new(key, signature, entry - imageBase,
                        index, inputs.Select((v, i) => v.Format(leaf.Inputs[i])).ToArray(), diff.Native, diff.Managed, diff.Path));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or TargetInvocationException or TypeInitializationException)
            {
                if (ex is InvalidOperationException { Message: "unmodeled_access" })
                    return new(key, "skipped:unmodeled_access", index + 1);
                return new(key, "failed", index + 1, ex.GetBaseException().Message);
            }
            index++;
        }
        return new(key, "passed", index);
    }
}
