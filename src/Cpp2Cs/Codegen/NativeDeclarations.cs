using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

static class NativeDeclarations
{
    public static byte[] Emit(ImageRow image, Metadata catalog, RuntimeTypes runtime, IEnumerable<MetadataReference> dependencies, CSharpCompilationOptions options)
    {
        InvalidDataException Missing(string evidence) => new($"Supply declaration metadata for {image.Name}: {evidence}.");
        if (image.AttributeCount != 0) throw Missing("custom attribute evidence is required");
        var assembly = catalog.Assemblies[image.Assembly];
        if (assembly.Flags != 0 || assembly.PublicKeyToken != 0 || assembly.Culture.Length != 0) throw Missing("assembly identity is not supported");
        string Identifier(string name) => SyntaxFacts.IsValidIdentifier(name) || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : throw Missing("unrepresentable identifier");
        HashSet<string> formals = [];
        string TypeName(string name, int depth = 0)
        {
            if (depth > 128) throw Missing("signature nesting limit");
            if (name == "System.Void") return "void";
            if (formals.Contains(name)) return Identifier(name);
            if (name.EndsWith("[]", StringComparison.Ordinal)) return TypeName(name[..^2],depth+1) + "[]";
            int open = name.IndexOf('<');
            if (open >= 0)
            {
                int arity = name.LastIndexOf('`',open);
                if (arity < 0 || !name.EndsWith('>') || !int.TryParse(name[(arity+1)..open],out int count)) throw Missing("unsupported generic signature");
                List<string> arguments = [];
                int brackets = 0, start = open + 1;
                for (int n = start; n < name.Length; n++)
                {
                    if (brackets == 0 && (name[n] == ',' || n == name.Length - 1)) { arguments.Add(TypeName(name[start..n],depth+1)); start = n + 1; }
                    else if (name[n] == '<') brackets++;
                    else if (name[n] == '>') brackets--;
                }
                if (brackets != 0 || arguments.Count != count) throw Missing("incomplete generic signature");
                return TypeName(name[..arity]) + "<" + string.Join(", ",arguments) + ">";
            }
            return "global::" + string.Join('.', name.Replace('+','.').Split('.').Select(Identifier));
        }
        string Signature(int type) => TypeName(runtime.Type(type));
        GenericParameterRow[] Parameters(int container) => container < 0 ? [] : catalog.GenericParameters.AsSpan(catalog.Containers[container].Parameters.Start, catalog.Containers[container].Parameters.Count).ToArray();
        string Generics(GenericParameterRow[] parameters) => parameters.Length == 0 ? "" : "<" + string.Join(", ", parameters.Select(p => Identifier(p.Name))) + ">";
        string Constraints(GenericParameterRow[] parameters) => string.Concat(parameters.Select(p =>
        {
            if ((p.Flags & ~28) != 0) throw Missing("unsupported generic parameter flags");
            List<string> parts = [];
            if ((p.Flags & 4) != 0) parts.Add("class");
            if ((p.Flags & 8) != 0) parts.Add("struct");
            foreach (int type in catalog.Constraints.AsSpan(Math.Max(0,p.Constraints.Start),p.Constraints.Count))
                if ((p.Flags & 8) == 0 || runtime.Type(type) != "System.ValueType") parts.Add(Signature(type));
            if ((p.Flags & 24) == 16) parts.Add("new()");
            return parts.Count == 0 ? "" : " where " + Identifier(p.Name) + " : " + string.Join(", ",parts);
        }));
        string Access(int flags) => (flags & 7) switch { 1 => "private", 2 => "private protected", 3 => "internal", 4 => "protected", 5 => "protected internal", 6 => "public", _ => throw Missing("unsupported member access") };
        var fieldDefaults = catalog.FieldDefaults.ToDictionary(d => d.Member);
        var parameterDefaults = catalog.ParameterDefaults.ToDictionary(d => d.Member);
        string Literal(DefaultRow value) => runtime.Default(value) is { } result ? SymbolDisplay.FormatPrimitive(result,true,false) ?? throw Missing("unsupported default value") : "null";
        string Argument(int p)
        {
            var parameter = catalog.Parameters[p];
            ushort flags = runtime.Attributes(parameter.Type);
            string name = runtime.Type(parameter.Type);
            if ((flags & ~0x1013) != 0 || (flags & 3) != 0 && !name.EndsWith('&')) throw Missing($"unsupported parameter attributes for {parameter.Name}");
            string type = name.EndsWith('&') ? ((flags & 2) != 0 ? "out " : (flags & 1) != 0 ? "in " : "ref ") + TypeName(name[..^1]) : TypeName(name);
            string suffix = parameterDefaults.TryGetValue(p,out var value) ? " = " + Literal(value) : (flags & 0x1010) != 0 ? throw Missing($"missing default for {parameter.Name}") : "";
            return type + " " + Identifier(parameter.Name) + suffix;
        }
        var source = new StringBuilder();
        if (assembly.Version != new Version(0, 0, 0, 0)) source.AppendLine($"[assembly: global::System.Reflection.AssemblyVersion(\"{assembly.Version}\")]");
        void WriteType(int i)
        {
            var t = catalog.Types[i];
            bool isInterface = (t.Flags & 32) != 0;
            bool isEnum = (t.Bits & 2) != 0, isStruct = (t.Bits & 3) == 1;
            if ((t.Flags & ~0x1021afu) != 0 || (t.Parent < 0) != isInterface || !isEnum && t.Element >= 0 || (t.Flags & 8) != 0 && !isStruct || (t.Bits & 0x1ff80) != 0) throw Missing($"unsupported declaration or layout for {t.Name}");
            string access = (t.Flags & 7) switch { 0 => "internal", 1 or 2 => "public", 3 => "private", 4 => "protected", 5 => "internal", 6 => "private protected", _ => "protected internal" };
            var typeParameters = Parameters(t.Container);
            formals = typeParameters.Select(p => p.Name).ToHashSet();
            string typeName = Identifier(typeParameters.Length == 0 ? t.Name : t.Name.Split('`')[0]);
            string modifier = isInterface || isStruct ? "" : (t.Flags & 0x180) switch { 0x180 => "static ", 0x80 => "abstract ", 0x100 => "sealed ", _ => "" };
            List<string> bases = [];
            if (t.Parent >= 0 && !isStruct && !isEnum && runtime.Type(t.Parent) != "System.Object") bases.Add(Signature(t.Parent));
            foreach (int type in catalog.Interfaces.AsSpan(Math.Max(0,t.Interfaces.Start),t.Interfaces.Count)) bases.Add(Signature(type));
            string parent = bases.Count == 0 ? "" : " : " + string.Join(", ",bases);
            if (t.Declaring < 0 && t.Namespace.Length != 0) source.AppendLine("namespace " + string.Join('.', t.Namespace.Split('.').Select(Identifier)) + " {");
            if ((t.Flags & 0x2000) != 0) source.AppendLine("[global::System.Serializable]");
            if (t.Parent >= 0 && runtime.Type(t.Parent) == "System.MulticastDelegate")
            {
                var invokes = catalog.Methods.AsSpan(Math.Max(0,t.Methods.Start),t.Methods.Count).ToArray().Where(m => m.Name == "Invoke").ToArray();
                if (invokes is not [var invoke] || invoke.Container >= 0) throw Missing($"delegate signature for {t.Name}");
                var parameters = Enumerable.Range(invoke.Parameters.Start,invoke.Parameters.Count).Select(Argument);
                source.AppendLine($"{access} delegate {Signature(invoke.Result)} {typeName}{Generics(typeParameters)}({string.Join(", ",parameters)}){Constraints(typeParameters)};");
                if (t.Declaring < 0 && t.Namespace.Length != 0) source.AppendLine("}");
                return;
            }
            if (isEnum)
            {
                if (t.Element < 0 || runtime.Type(t.Parent) != "System.Enum" || t.Methods.Count != 0) throw Missing($"enum storage for {t.Name}");
                source.AppendLine($"{access} enum {typeName} : {Signature(t.Element)} {{");
                for (int f = t.Fields.Start; f < t.Fields.Start + t.Fields.Count; f++)
                {
                    var field = catalog.Fields[f];
                    if (field.Name == "value__") continue;
                    if (!fieldDefaults.TryGetValue(f,out var data)) throw Missing($"enum constant for {field.Name}");
                    source.AppendLine(Identifier(field.Name) + " = " + Literal(data) + ",");
                }
                source.AppendLine("}");
                if (t.Declaring < 0 && t.Namespace.Length != 0) source.AppendLine("}");
                return;
            }
            source.AppendLine($"{access} {modifier}{(isInterface ? "interface" : isStruct ? "struct" : "class")} {typeName}{Generics(typeParameters)}{parent}{Constraints(typeParameters)} {{");
            for (int f = t.Fields.Start; f < t.Fields.Start + t.Fields.Count; f++)
            {
                var field = catalog.Fields[f];
                ushort flags = runtime.Attributes(field.Type);
                if ((flags & ~0x8077) != 0) throw Missing($"unsupported field attributes for {field.Name}");
                bool literal = (flags & 64) != 0;
                string value = fieldDefaults.TryGetValue(f,out var data) && literal ? " = " + Literal(data) : !literal && !fieldDefaults.ContainsKey(f) ? "" : throw Missing($"field initializer for {field.Name}");
                string storage = literal ? "const " : ((flags & 16) != 0 ? "static " : "") + ((flags & 32) != 0 ? "readonly " : "");
                source.AppendLine($"{Access(flags)} {storage}{Signature(field.Type)} {Identifier(field.Name)}{value};");
            }
            Dictionary<int,(string Kind,string Name,int Type)> accessors = [];
            void Add(int offset,string kind,string name,int type)
            {
                if (offset >= 0 && !accessors.TryAdd(t.Methods.Start + offset,(kind,name,type))) throw Missing("ambiguous accessor");
            }
            foreach (var p in catalog.Properties.AsSpan(Math.Max(0,t.Properties.Start),t.Properties.Count))
            {
                if (p.Flags != 0) throw Missing($"property attributes for {p.Name}");
                int type = p.Get >= 0 ? catalog.Methods[t.Methods.Start + p.Get].Result : -1;
                Add(p.Get,"get",p.Name,type); Add(p.Set,"set",p.Name,type);
            }
            foreach (var e in catalog.Events.AsSpan(Math.Max(0,t.Events.Start),t.Events.Count))
            {
                if (e.Raise >= 0) throw Missing($"event raise method for {e.Name}");
                Add(e.Add,"add",e.Name,e.Type); Add(e.Remove,"remove",e.Name,e.Type);
            }
            var groups = accessors.ToLookup(p => (p.Value.Name,Event: p.Value.Kind is "add" or "remove"));
            for (int j = t.Methods.Start; j < t.Methods.Start + t.Methods.Count; j++)
            {
                var m = catalog.Methods[j];
                var methodParameters = Parameters(m.Container);
                formals = typeParameters.Concat(methodParameters).Select(p => p.Name).ToHashSet();
                bool ctor = m.Name is ".ctor" or ".cctor";
                bool accessor = accessors.TryGetValue(j,out var part);
                if ((m.Flags & ~(ctor ? 0x1897 : accessor ? 0xdf7 : 0x5f7)) != 0 || m.Implementation != 0 || runtime.Attributes(m.Result) != 0) throw Missing($"unsupported signature for {m.Name}");
                var args = Enumerable.Range(m.Parameters.Start, m.Parameters.Count).Select(Argument);
                string prefix = m.Name == ".cctor" ? "" : Access(m.Flags) + " ";
                if ((m.Flags & 16) != 0) prefix += "static ";
                if (!isInterface && (m.Flags & 64) != 0)
                {
                    if ((m.Flags & 32) != 0) prefix += "sealed ";
                    if ((m.Flags & 1024) != 0) prefix += "abstract ";
                    if ((m.Flags & 256) == 0) prefix += "override ";
                    else if ((m.Flags & 1024) == 0) prefix += "virtual ";
                }
                if (accessor)
                {
                    bool isEvent = part.Kind is "add" or "remove";
                    var group = groups[(part.Name,isEvent)].OrderBy(p => p.Key).ToArray();
                    if (group[0].Key != j) continue;
                    if (group.Length > 2) throw Missing($"ambiguous accessor for {part.Name}");
                    int visibility = group.Max(p => catalog.Methods[p.Key].Flags & 7);
                    prefix = Access(visibility) + prefix[Access(m.Flags).Length..];
                    int value = part.Type, indices = m.Parameters.Count - (part.Kind == "get" ? 0 : 1);
                    if (indices < 0) throw Missing($"accessor signature for {part.Name}");
                    if (value < 0) value = catalog.Parameters[m.Parameters.Start + indices].Type;
                    string name = indices == 0 ? Identifier(part.Name) : "this[" + string.Join(", ",args.Take(indices)) + "]";
                    bool declaration = (m.Flags & 1024) != 0;
                    string block = isEvent && declaration ? ";" : " { " + string.Join(" ",group.Select(p => ((catalog.Methods[p.Key].Flags & 7) == visibility ? "" : Access(catalog.Methods[p.Key].Flags) + " ") + p.Value.Kind + (declaration ? ";" : " => throw null;"))) + " }";
                    source.AppendLine(prefix + (isEvent ? "event " : "") + Signature(value) + " " + name + block);
                    continue;
                }
                string member = ctor ? typeName : Signature(m.Result) + " " + Identifier(m.Name) + Generics(methodParameters);
                source.AppendLine($"{prefix}{member}({string.Join(", ", args)}){Constraints(methodParameters)}{((m.Flags & 1024) != 0 ? ";" : " => throw null;")}");
            }
            foreach (int n in catalog.Nested.AsSpan(Math.Max(0,t.Nested.Start),t.Nested.Count)) WriteType(n);
            source.AppendLine("}");
            if (t.Declaring < 0 && t.Namespace.Length != 0) source.AppendLine("}");
        }
        for (int i = image.Types.Start; i < image.Types.Start + image.Types.Count; i++)
            if (catalog.Types[i].Declaring < 0) WriteType(i);
        var compilation = CSharpCompilation.Create(assembly.Name, [CSharpSyntaxTree.ParseText(source.ToString())], dependencies, options);
        using var output = new MemoryStream();
        var result = compilation.Emit(output);
        if (!result.Success) throw Missing(string.Join("; ", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        return output.ToArray();
    }
}
