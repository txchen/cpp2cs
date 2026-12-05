using System.Text;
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

    public static Getter? ProvenScalar(PeImage image, Metadata metadata, Registration registration, RuntimeTypes types)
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

    public static string Inspect(PeImage image, Metadata metadata, Registration registration, RuntimeTypes types, string? filter)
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
        var output = new StringBuilder();
        if (filter != null && !metadata.Images.Any(i => i.Name == filter))
            throw new InvalidDataException("Unknown metadata image.");
        output.AppendLine($"PE32+ AMD64 v{metadata.Version}; method stride {metadata.MethodStride}; registration unique; generic stride {registration.GenericStride}; pointer offset {registration.PointerOffset}");
        foreach (var img in metadata.Images.Where(i => filter == null || i.Name == filter).OrderBy(i => i.Name, StringComparer.Ordinal))
        {
            output.AppendLine(img.Name);
            for (int t = img.Types.Start; t < img.Types.Start + img.Types.Count; t++)
            {
                output.AppendLine(types.Name(t));
                var fields = metadata.Types[t].Fields;
                for (int f = 0; f < fields.Count; f++)
                {
                    int index = fields.Start + f;
                    var field = metadata.Fields[index];
                    string value = fieldDefaults.TryGetValue(index, out var d) ? " default " + Constant(d) : "";
                    output.AppendLine($"  field {field.Name}: {types.Type(field.Type)} offset {registration.FieldOffsets[t][f]}{value}");
                }
                var methods = metadata.Types[t].Methods;
                for (int i = methods.Start; i < methods.Start + methods.Count; i++)
                {
                    void Entry(ulong address, string suffix, string signature)
                    {
                        output.Append($"{img.Name}!0x{metadata.Methods[i].Token:X8}{suffix}");
                        if (address == 0)
                        {
                            output.AppendLine(" no native entry");
                        }
                        else
                        {
                            if (!traces.TryGetValue(address, out var trace))
                                traces.Add(address, trace = PhysicalMethods.Trace(image, address, sorted));
                            output.AppendLine($" RVA 0x{address - image.Base:X8}; aliases {entries[address]}; {(trace.Complete ? "bounded" : "incomplete")}; handler {trace.Handler}; fragments {string.Join(",", trace.Fragments.Select(f => $"[0x{f.Begin:X8},0x{f.End:X8})"))}");
                            foreach (var operation in trace.Instructions)
                            {
                                if (operation.Code != Code.Mov_r64_rm64 || !operation.IsIPRelativeMemoryOperand)
                                    continue;
                                var usage = types.Slot(operation.IPRelativeMemoryAddress);
                                if (usage != null)
                                    output.AppendLine($"  0x{operation.IP - image.Base:X8} usage {usage.Kind}:{usage.Index} {System.Text.Json.JsonSerializer.Serialize(usage.Value)}");
                            }
                        }
                        output.AppendLine(signature);
                    }
                    Entry(registration.Entries[i], "", types.Method(i));
                    var parameters = metadata.Methods[i].Parameters;
                    for (int p = parameters.Start; p < parameters.Start + parameters.Count; p++)
                        if (parameterDefaults.TryGetValue(p, out var d))
                            output.AppendLine($"  parameter {metadata.Parameters[p].Name} default {Constant(d)}");
                    foreach (int j in specifications[i])
                    {
                        var spec = registration.Specs[j];
                        Entry(registration.SpecEntries[j], $" spec {j}", types.Method(i, spec.ClassInst, spec.MethodInst));
                    }
                }
            }
        }
        return output.ToString();
    }
}
