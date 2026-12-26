using Iced.Intel;

namespace Cpp2Cs;

record Getter(
    string Image,
    string Namespace,
    string Type,
    string Name,
    uint Token,
    ulong Address,
    int Rva,
    string Result,
    double Value
)
{
    public string Key => $"{Image}!0x{Token:X8}";
}

static class Native
{
    public static bool SingleScalarDeclaration(Metadata metadata, Registration registration, RuntimeTypes types)
    {
        if (metadata.Images.Length != 1 || metadata.Images[0].AttributeCount != 0 || metadata.Types.Length != 1 || metadata.Methods.Length != 1)
            return false;
        var type = metadata.Types[0];
        var method = metadata.Methods[0];
        var image = metadata.Images[0];
        var assembly = metadata.Assemblies[image.Assembly];
        if (image.Name != assembly.Name + ".dll" || assembly.Version != new Version(0, 0, 0, 0)
            || assembly.Culture.Length != 0 || assembly.Flags != 0 || assembly.PublicKeyToken != 0 || assembly.References.Count != 0)
            return false;
        if (type.Declaring != -1 || type.Container != -1 || type.Flags is not (0x181 or 0x100181)
            || type.Token != 0x02000001 || method.Container != -1 || method.Flags != 0x96
            || method.Implementation != 0 || method.Parameters.Count != 0 || method.Token != 0x06000001
            || type.Fields.Count + type.Events.Count + type.Properties.Count + type.Nested.Count
                + type.Interfaces.Count + type.InterfaceOffsets.Count + type.Vtable.Count != 0
            || types.Type(method.Result) is not ("System.Double" or "System.Single" or "System.Int32" or "System.Boolean") || types.Type(type.Parent) != "System.Object"
            || types.Type(type.Self) != types.Name(0) || registration.Specs.Length != 0)
            return false;
        return true;
    }

    public static Getter? ProvenScalar(IBinaryImage image, Metadata metadata, Registration registration, RuntimeTypes types)
    {
        if (!SingleScalarDeclaration(metadata, registration, types)) return null;
        var type = metadata.Types[0];
        var method = metadata.Methods[0];
        ulong address = registration.Entries[0];
        string result = types.Type(method.Result);
        if (address == 0 || ScalarReturn.Prove(image, PhysicalMethods.Trace(image, address, [address]), result) is not double value) return null;
        return new(metadata.Images[0].Name, type.Namespace, type.Name, method.Name, method.Token, address,
            checked((int)(address - image.Base)), result, value);
    }

    public static HashSet<int> GenericBodies(Registration registration) => registration.Specs
        .Where((_, index) => registration.SpecEntries[index] != 0).Select(spec => spec.Method).ToHashSet();

    public static int Summary(IBinaryImage image, Metadata catalog, Registration registration, SortedSet<string> filters, bool json)
    {
        string format = image.Format == BinaryFormat.Elf64SysV ? "ELF64 AMD64 SysV" : "PE32+ AMD64";
        var generic = GenericBodies(registration);
        var assemblies = catalog.Images.Where(i => filters.Count == 0 || filters.Contains(i.Name))
            .OrderBy(i => i.Name, StringComparer.Ordinal).Select(i =>
            {
                int total = 0, direct = 0, shared = 0, imports = 0;
                for (int t = i.Types.Start; t < i.Types.Start + i.Types.Count; t++)
                {
                    var range = catalog.Types[t].Methods;
                    for (int m = range.Start; m < range.Start + range.Count; m++)
                    {
                        total++;
                        if (registration.Entries[m] != 0) direct++;
                        if (generic.Contains(m)) shared++;
                        if (((System.Reflection.MethodAttributes)catalog.Methods[m].Flags & System.Reflection.MethodAttributes.PinvokeImpl) != 0) imports++;
                    }
                }
                return new { i.Name, types = i.Types.Count, total, direct_entry = direct, generic_only_or_shared = shared, pinvoke = imports };
            }).ToArray();
        var totals = new { total = assemblies.Sum(a => a.total), direct_entry = assemblies.Sum(a => a.direct_entry),
            generic_only_or_shared = assemblies.Sum(a => a.generic_only_or_shared), pinvoke = assemblies.Sum(a => a.pinvoke) };
        bool customAttributesV29Ready = catalog.Version >= 29;
        if (json) Reports.Print(new { schemaVersion = 1, format, metadataVersion = catalog.Version, customAttributesV29Ready, assemblies, totals });
        else
        {
            Console.WriteLine($"{format} v{catalog.Version}; registration unique; custom attributes v29 ready: {customAttributesV29Ready}");
            Console.WriteLine("assembly\ttypes\ttotal\tdirect_entry\tgeneric_only_or_shared\tpinvoke");
            foreach (var a in assemblies) Console.WriteLine($"{a.Name}\t{a.types}\t{a.total}\t{a.direct_entry}\t{a.generic_only_or_shared}\t{a.pinvoke}");
            Console.WriteLine($"Total\t{assemblies.Sum(a => a.types)}\t{totals.total}\t{totals.direct_entry}\t{totals.generic_only_or_shared}\t{totals.pinvoke}");
        }
        return 0;
    }

    public static string Inspect(IBinaryImage image, Metadata metadata, Registration registration, RuntimeTypes types, string? filter)
    {
        using var writer = new StringWriter();
        WriteInspection(writer, image, metadata, registration, types, filter == null ? [] : [filter]);
        return writer.ToString();
    }

    public static void WriteInspection(TextWriter output, IBinaryImage image, Metadata metadata, Registration registration, RuntimeTypes types, SortedSet<string> filters)
    {
        var entries = registration.Entries.Concat(registration.SpecEntries).Where(a => a != 0).CountBy(a => a).ToDictionary();
        var sorted = entries.Keys.Order().ToArray();
        var fieldDefaults = metadata.FieldDefaults.ToDictionary(d => d.Member);
        var parameterDefaults = metadata.ParameterDefaults.ToDictionary(d => d.Member);
        string Constant(DefaultRow value) => types.Default(value) switch
        {
            null => "null",
            string text => System.Text.Json.JsonSerializer.Serialize(text),
            var number => Convert.ToString(number, System.Globalization.CultureInfo.InvariantCulture)!
        };
        var specifications = registration.Specs.Select((s, index) => (s.Method, index)).ToLookup(p => p.Method, p => p.index);
        Dictionary<ulong, PhysicalMethod> traces = [];
        if (filters.Except(metadata.Images.Select(i => i.Name), StringComparer.Ordinal).Any())
            throw new InvalidDataException("Unknown metadata image.");
        string formatName = image.Format == BinaryFormat.Elf64SysV ? "ELF64 AMD64 SysV" : "PE32+ AMD64";
        output.WriteLine($"{formatName} v{metadata.Version}; method stride {metadata.MethodStride}; registration unique; generic stride {registration.GenericStride}; pointer offset {registration.PointerOffset}");
        foreach (var img in metadata.Images.Where(i => filters.Count == 0 || filters.Contains(i.Name)).OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            output.WriteLine(img.Name);
            for (int t = img.Types.Start; t < img.Types.Start + img.Types.Count; t++)
            {
                output.WriteLine(types.Name(t));
                var fields = metadata.Types[t].Fields;
                for (int f = 0; f < fields.Count; f++)
                {
                    int index = fields.Start + f;
                    var field = metadata.Fields[index];
                    string value = !fieldDefaults.TryGetValue(index, out var d) ? "" : (types.Attributes(field.Type) & 0x100) != 0 ? $" initial data offset {d.Data}" : " default " + Constant(d);
                    output.WriteLine($"  field {field.Name}: {types.Type(field.Type)} offset {registration.FieldOffsets[t][f]}{value}");
                }
                var methods = metadata.Types[t].Methods;
                for (int i = methods.Start; i < methods.Start + methods.Count; i++)
                {
                    void Entry(ulong address, string suffix, string signature)
                    {
                        output.Write($"{img.Name}!0x{metadata.Methods[i].Token:X8}{suffix}");
                        if (address == 0)
                        {
                            output.WriteLine(" no native entry");
                        }
                        else
                        {
                            if (traces.Count >= 256) traces.Clear();
                            if (!traces.TryGetValue(address, out var trace))
                                traces.Add(address, trace = PhysicalMethods.Trace(image, address, sorted));
                            output.WriteLine($" RVA 0x{address - image.Base:X8}; aliases {entries[address]}; {(trace.Complete ? "bounded" : "incomplete")}; handler {trace.Handler}; fragments {string.Join(",", trace.Fragments.Select(f => $"[0x{f.Begin:X8},0x{f.End:X8})"))}");
                            foreach (var operation in trace.Instructions)
                            {
                                if (operation.Code != Code.Mov_r64_rm64 || !operation.IsIPRelativeMemoryOperand)
                                    continue;
                                var usage = types.Slot(operation.IPRelativeMemoryAddress);
                                if (usage != null)
                                    output.WriteLine($"  0x{operation.IP - image.Base:X8} usage {usage.Kind}:{usage.Index} {System.Text.Json.JsonSerializer.Serialize(usage.Value)}");
                            }
                        }
                        output.WriteLine(signature);
                    }
                    Entry(registration.Entries[i], "", types.Method(i));
                    if (((System.Reflection.MethodAttributes)metadata.Methods[i].Flags & System.Reflection.MethodAttributes.PinvokeImpl) != 0)
                        output.WriteLine("  " + (types.PInvoke(i, traces.GetValueOrDefault(registration.Entries[i]))?.Describe() ?? "P/Invoke metadata unresolved"));
                    var parameters = metadata.Methods[i].Parameters;
                    for (int p = parameters.Start; p < parameters.Start + parameters.Count; p++)
                        if (parameterDefaults.TryGetValue(p, out var d))
                            output.WriteLine($"  parameter {metadata.Parameters[p].Name} default {Constant(d)}");
                    foreach (int j in specifications[i])
                    {
                        var spec = registration.Specs[j];
                        Entry(registration.SpecEntries[j], $" spec {j}", types.Method(i, spec.ClassInst, spec.MethodInst));
                    }
                }
            }
        }

    }
}
