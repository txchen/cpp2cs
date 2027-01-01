using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

sealed class ManagedRunner : AssemblyLoadContext, IDisposable
{
    readonly Dictionary<string, byte[]> candidates;
    readonly Dictionary<string, string> declarations;
    readonly Dictionary<string, string> dummyFiles;
    readonly Metadata catalog;
    readonly RuntimeTypes runtime;
    readonly Dictionary<(string Assembly, string Owner), Dictionary<string, string>> aliases = [];

    string ManagedName(string assembly, string owner, string field)
    {
        if (!field.EndsWith(">k__BackingField", StringComparison.Ordinal) || !candidates.ContainsKey(assembly)) return field;
        if (!aliases.TryGetValue((assembly, owner), out var names))
        {
            var type = LoadFromAssemblyName(new AssemblyName(assembly)).GetType(owner);
            if (type == null || type.IsGenericType || type.Assembly.GetName().Name != assembly) return field;
            names = FieldParity.BackingFields(Index(assembly).Pe, (TypeDefinitionHandle)MetadataTokens.Handle(type.MetadataToken));
            aliases.Add((assembly, owner), names);
        }
        return names.GetValueOrDefault(field, field);
    }
    readonly Dictionary<string, (PEReader Pe, Dictionary<string, MethodDefinitionHandle> Methods)> indexes = [];

    static Dictionary<string, string> Files(IEnumerable<string> files)
    {
        Dictionary<string, string> result = new(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            string name = AssemblyName.GetAssemblyName(file).Name!;
            if (!result.TryAdd(name, file) && !File.ReadAllBytes(result[name]).AsSpan().SequenceEqual(File.ReadAllBytes(file)))
                throw new InvalidDataException($"Conflicting DLLs for {name}.");
        }
        return result;
    }

    public ManagedRunner(string? directory, string? source, List<string> references, List<string> dummies,
        Metadata metadata, RuntimeTypes types, ImageRow[] selected) : base(isCollectible: true)
    {
        catalog = metadata;
        runtime = types;
        dummyFiles = Files(dummies);
        declarations = Files(references);
        foreach (var pair in dummyFiles) declarations.TryAdd(pair.Key, pair.Value);
        candidates = new(StringComparer.OrdinalIgnoreCase);
        if (directory != null)
        {
            foreach (var (name, path) in Files(Directory.GetFiles(directory, "*.dll")))
                candidates.Add(name, File.ReadAllBytes(path));
            return;
        }
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(source!));
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("Missing source directory.");
        var compilerRefs = declarations.ToDictionary(p => p.Key, p => MetadataReference.CreateFromFile(p.Value), StringComparer.OrdinalIgnoreCase);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true,
            optimizationLevel: OptimizationLevel.Release, allowUnsafe: true);
        foreach (var image in selected)
        {
            string name = metadata.Assemblies[image.Assembly].Name;
            string folder = Path.Combine(root, image.Name);
            var paths = AssemblyRecovery.EnumerateVerifiedSourceFiles(root, folder);
            if (selected.Length == 1 && !Directory.Exists(folder))
            {
                foreach (string path in Directory.GetFiles(root, "*.cs").Order(StringComparer.Ordinal))
                {
                    AssemblyRecovery.RejectSymlinkChain(root, path, isFile: true);
                    paths.Add(path);
                }
            }
            if (paths.Count == 0) continue;
            var pending = new Queue<int>();
            pending.Enqueue(image.Assembly);
            foreach (var core in metadata.Images.Where(i => NativeAssembly.IsCoreLibrary(i, metadata)))
                pending.Enqueue(core.Assembly);
            HashSet<int> seen = [];
            while (pending.TryDequeue(out int index))
            {
                if (!seen.Add(index)) continue;
                var dependency = metadata.Assemblies[index];
                if (index != image.Assembly && !compilerRefs.ContainsKey(dependency.Name))
                    compilerRefs.Add(dependency.Name, MetadataReference.CreateFromImage(
                        NativeAssembly.EmitCompilerReference(metadata.Images[dependency.Image], metadata, types)));
                var rows = dependency.References;
                for (int i = 0; i < rows.Count; i++) pending.Enqueue(metadata.ReferencedAssemblies[rows.Start + i]);
            }
            var compilation = CSharpCompilation.Create(name, references: compilerRefs
                .Where(p => !p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Value), options: options);
            var project = CheckProject.Create(compilation, []).Update(paths.ToDictionary(p => p, File.ReadAllText), true);
            var emitted = AssemblyEdits.Emit(project.Compilation, project.Compilation.SyntaxTrees.ToArray());
            if (emitted.Diagnostics != null)
                throw new InvalidDataException(string.Join(Environment.NewLine, emitted.Diagnostics.Take(10)));
            candidates.Add(name, emitted.Bytes);
            compilerRefs[name] = MetadataReference.CreateFromImage(emitted.Bytes);
        }
    }

    static bool ModuleInitializer(MetadataReader reader)
    {
        var module = reader.GetTypeDefinition(MetadataTokens.TypeDefinitionHandle(1));
        return module.GetMethods().Any(h => reader.GetString(reader.GetMethodDefinition(h).Name) == ".cctor");
    }

    Assembly LoadBytes(byte[] bytes)
    {
        using var pe = new PEReader(new MemoryStream(bytes));
        var reader = pe.GetMetadataReader();
        if (ModuleInitializer(reader)) throw new FileLoadException("Module initializer.");
        // A failed reference assembly load can reserve its name in this context.
        var names = new CallNames(reader);
        foreach (var handle in reader.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = reader.GetCustomAttribute(handle);
            if (names.Method(attribute.Constructor)?.EndsWith(
                "!System.Runtime.CompilerServices.ReferenceAssemblyAttribute::.ctor()->System.Void", StringComparison.Ordinal) == true)
                throw new BadImageFormatException("Reference assembly.");
        }
        return LoadFromStream(new MemoryStream(bytes));
    }

    protected override Assembly? Load(AssemblyName name)
    {
        if (name.Name is null or "System.Private.CoreLib" or "System.Runtime" or "mscorlib" or "netstandard") return null;
        if (candidates.TryGetValue(name.Name, out var bytes)) return LoadBytes(bytes);
        if (name.Name.StartsWith("System.", StringComparison.Ordinal) &&
            Default.Assemblies.Any(a => a.GetName().Name == name.Name)) return null;
        var image = catalog.Images.FirstOrDefault(i => catalog.Assemblies[i.Assembly].Name == name.Name);
        var dummy = dummyFiles.GetValueOrDefault(name.Name);
        if (declarations.TryGetValue(name.Name, out var path) && path != dummy)
        {
            try { return LoadBytes(File.ReadAllBytes(path)); }
            catch (BadImageFormatException) when (dummy != null || image != null) { }
        }
        if (dummy != null)
        {
            try { return LoadBytes(File.ReadAllBytes(dummy)); }
            catch (BadImageFormatException) when (image != null) { }
        }
        return image == null ? null : LoadBytes(NativeAssembly.EmitRuntimeReference(image, catalog, runtime));
    }

    static string Key(string signature) => signature[(signature.IndexOf('!') + 1)..];

    static int Receiver(CilInstruction[] instructions, int call)
    {
        if (call == 0 || instructions.Any(i => i.Targets.Contains(instructions[call].Offset) ||
            i.Op.Name is "starg" or "starg.s" or "ldarga" or "ldarga.s")) return -1;
        var load = instructions[call - 1];
        return load.Op.Name switch
        {
            "ldarg.0" => 0, "ldarg.1" => 1, "ldarg.2" => 2, "ldarg.3" => 3,
            "ldarg" or "ldarg.s" => (int)load.Bits, _ => -1
        };
    }

    readonly Dictionary<(PEReader, TypeDefinitionHandle), bool> initializers = [];

    bool SafeInitialization(Type type)
    {
        if (type.TypeInitializer == null) return true;
        string name = type.Assembly.GetName().Name!;
        if (!candidates.ContainsKey(name) || type.IsGenericType) return false;
        return SafeInitialization(Index(name).Pe, (TypeDefinitionHandle)MetadataTokens.Handle(type.MetadataToken));
    }

    bool SafeInitialization(PEReader pe, TypeDefinitionHandle type)
    {
        if (initializers.TryGetValue((pe, type), out bool safe)) return safe;
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        bool LocalField(EntityHandle id) => id.Kind == HandleKind.FieldDefinition &&
            reader.GetFieldDefinition((FieldDefinitionHandle)id).GetDeclaringType() == type;

        bool EmptyConstructor(CilBody body) =>
            body.Regions.Length == 0 &&
            body.Instructions is [{ Op.Name: "ldarg.0" }, { Op.Name: "call" } init, { Op.Name: "ret" }] &&
            names.Method(init.Member) is "mscorlib.dll!System.Object::.ctor()->System.Void" or
                "System.Runtime.dll!System.Object::.ctor()->System.Void" or "netstandard.dll!System.Object::.ctor()->System.Void";

        bool EmptyContainer(EntityHandle id)
        {
            if (id.Kind != HandleKind.MemberReference) return false;
            var member = reader.GetMemberReference((MemberReferenceHandle)id);
            if (member.Parent.Kind != HandleKind.TypeSpecification || reader.GetString(member.Name) != ".ctor" ||
                reader.GetBlobBytes(member.Signature) is not [0x20, 0, 1]) return false;
            var spec = reader.GetTypeSpecification((TypeSpecificationHandle)member.Parent);
            var signature = reader.GetBlobReader(spec.Signature);
            if (signature.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance || signature.ReadByte() != 0x12 ||
                signature.ReadTypeHandle() is not { Kind: HandleKind.TypeDefinition } owner ||
                signature.ReadCompressedInteger() != 1 || signature.ReadByte() != 0x12 ||
                signature.ReadTypeHandle() is not { Kind: HandleKind.TypeDefinition } argument || signature.RemainingBytes != 0 ||
                reader.GetTypeDefinition((TypeDefinitionHandle)argument).GetGenericParameters().Count != 0) return false;
            var definition = reader.GetTypeDefinition((TypeDefinitionHandle)owner);
            if (definition.GetGenericParameters().Count != 1 || names.Owner(definition.BaseType) != "System.Object" ||
                definition.Attributes.HasFlag(TypeAttributes.Abstract)) return false;
            var methods = definition.GetMethods().Select(reader.GetMethodDefinition).ToArray();
            if (methods.Any(m => reader.GetString(m.Name) is ".cctor" or "Finalize")) return false;
            return methods.Where(m => reader.GetString(m.Name) == ".ctor").ToArray() is [var ctor] &&
                ctor.RelativeVirtualAddress != 0 && reader.GetBlobBytes(ctor.Signature) is [0x20, 0, 1] &&
                EmptyConstructor(CilBody.Read(pe.GetMethodBody(ctor.RelativeVirtualAddress), reader));
        }

        bool Check(MethodDefinition method)
        {
            if (method.RelativeVirtualAddress == 0) return false;
            var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            if (body.Regions.Length != 0 || body.Instructions.Length > 256) return false;
            foreach (var op in body.Instructions)
            {
                if (op.Op.Name is "nop" or "ldstr" or "ldnull" or "dup" or "ret" or "newarr" or "stelem.ref" ||
                    op.Op.Name!.StartsWith("ldc.", StringComparison.Ordinal)) continue;
                if (op.Op.Name == "stsfld" && LocalField(op.Member)) continue;
                if (op.Op.Name == "ldsfld" && op.Member.Kind == HandleKind.MemberReference)
                {
                    var member = reader.GetMemberReference((MemberReferenceHandle)op.Member);
                    if (reader.GetString(member.Name) == "Empty" && names.Owner(member.Parent) == "System.String" &&
                        names.TypeImage(member.Parent) is "netstandard.dll" or "mscorlib.dll" or "System.Runtime.dll") continue;
                }
                if (op.Op.Name is "call" or "newobj" && op.Member.Kind == HandleKind.MethodDefinition)
                {
                    var helper = reader.GetMethodDefinition((MethodDefinitionHandle)op.Member);
                    if (helper.GetDeclaringType() != type || helper.RelativeVirtualAddress == 0) return false;
                    var code = CilBody.Read(pe.GetMethodBody(helper.RelativeVirtualAddress), reader);
                    if (code.Regions.Length != 0) return false;
                    if (op.Op.Name == "call" && helper.Attributes.HasFlag(MethodAttributes.Static) &&
                        code.Instructions is [{ Op.Name: "ldarg.0" }, { Op.Name: "stsfld" } store, { Op.Name: "ret" }] &&
                        LocalField(store.Member)) continue;
                    if (op.Op.Name == "newobj" && reader.GetString(helper.Name) == ".ctor" && EmptyConstructor(code)) continue;
                    if (op.Op.Name == "newobj" && reader.GetString(helper.Name) == ".ctor" &&
                        code.Instructions.All(i => i.Op.Name is "ret" or "nop" || i.Op.Name!.StartsWith("ldarg", StringComparison.Ordinal)
                            || i.Op.Name == "stfld" && LocalField(i.Member))) continue;
                }
                if (op.Op.Name == "newobj" && EmptyContainer(op.Member)) continue;
                if (op.Op.Name == "newobj" && names.Method(op.Member) is string target &&
                    target.Split('!')[0] is "mscorlib.dll" or "System.Collections.dll" or "netstandard.dll" &&
                    Key(target).EndsWith(">::.ctor()->System.Void", StringComparison.Ordinal) &&
                    (Key(target).StartsWith("System.Collections.Generic.List`1<", StringComparison.Ordinal) ||
                     Key(target).StartsWith("System.Collections.Generic.HashSet`1<", StringComparison.Ordinal) ||
                     Key(target).StartsWith("System.Collections.Generic.Dictionary`2<", StringComparison.Ordinal))) continue;
                return false;
            }
            return true;
        }
        return initializers[(pe, type)] = reader.GetTypeDefinition(type).GetMethods()
            .Select(reader.GetMethodDefinition).All(m => reader.GetString(m.Name) != ".cctor" || Check(m));
    }

    string? Verify(string name, MethodDefinitionHandle root, Leaf leaf, HashSet<(string, EntityHandle)> fields)
    {
        HashSet<(string, MethodDefinitionHandle)> active = [];
        Dictionary<(string, MethodDefinitionHandle), int> visited = [];
        string? Visit(string assembly, MethodDefinitionHandle id, int depth)
        {
            var node = (assembly, id);
            if (depth > Eligibility.MaxDepth || active.Contains(node) || visited.Count >= 256) return "call_depth_exceeded";
            if (visited.GetValueOrDefault(node, -1) >= depth) return null;
            visited[node] = depth;
            active.Add(node);
            var (pe, methods) = Index(assembly);
            var reader = pe.GetMetadataReader();
            var names = new CallNames(reader);
            var method = reader.GetMethodDefinition(id);
            if (method.ImplAttributes.HasFlag(MethodImplAttributes.InternalCall)) return "icall";
            if (method.Attributes.HasFlag(MethodAttributes.PinvokeImpl)) return "external_call";
            if (method.RelativeVirtualAddress == 0) return "managed_stub";
            if (method.GetGenericParameters().Count > 0) return "generic_method";
            if (!SafeInitialization(pe, method.GetDeclaringType())) return "global_access";
            var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            if (body.IsNotImplementedStub(reader) || body.Instructions is [{ Op.Name: "ldnull" }, { Op.Name: "throw" }])
                return "managed_stub";
            if (body.Regions.Length != 0) return "unsupported_instruction";
            for (int i = 0; i < body.Instructions.Length; i++)
            {
                var op = body.Instructions[i];
                if (op.Op.Name is "ldsfld" or "ldsflda" or "stsfld" or "ldfld" or "ldflda" or "stfld")
                    fields.Add((assembly, op.Member));
                if (op.Op.Name == "box") return "allocation";
                if (op.Op.Name is "calli" or "jmp" or "ldftn" or "ldvirtftn") return "external_call";
                if (op.Op.Name is "throw" or "rethrow" or "cpblk" or "initblk" or "localloc" or "mkrefany" or "refanyval")
                    return "unsupported_instruction";
                if (op.Op.Name is not ("call" or "newobj" or "callvirt")) continue;
                if (op.Member.Kind == HandleKind.MethodSpecification) return "generic_method";
                if (op.Member.Kind == HandleKind.MethodDefinition)
                {
                    var callee = (MethodDefinitionHandle)op.Member;
                    var definition = reader.GetMethodDefinition(callee);
                    if (op.Op.Name == "callvirt" && definition.Attributes.HasFlag(MethodAttributes.Virtual))
                    {
                        var type = definition.GetDeclaringType();
                        if (!leaf.VirtualMethods.Contains(Leaf.VirtualKey(names.Method(callee)!)) ||
                            !reader.GetTypeDefinition(type).Attributes.HasFlag(TypeAttributes.Sealed) &&
                            !definition.Attributes.HasFlag(MethodAttributes.Final) &&
                            reader.TypeDefinitions.Any(h => reader.GetTypeDefinition(h).BaseType == type)) return "virtual_call";
                    }
                    if (Visit(assembly, callee, depth + 1) is { } reason) return reason;
                    continue;
                }
                string target = names.Method(op.Member) ?? "";
                if (op.Member.Kind == HandleKind.MemberReference &&
                    reader.GetMemberReference((MemberReferenceHandle)op.Member).Parent is { Kind: HandleKind.TypeSpecification } parent)
                {
                    var spec = reader.GetTypeSpecification((TypeSpecificationHandle)parent);
                    var code = reader.GetBlobReader(spec.Signature).ReadSignatureTypeCode();
                    if (code == SignatureTypeCode.GenericTypeInstance) return "generic_method";
                    if (code == SignatureTypeCode.Array &&
                        reader.GetString(reader.GetMemberReference((MemberReferenceHandle)op.Member).Name) is "Get" or "Set" or "Address" or ".ctor")
                        continue;
                }
                if (target.Contains("!System.NotImplementedException::.ctor(", StringComparison.Ordinal))
                    return "managed_stub";
                string key = Key(target);
                string dependency = Path.GetFileNameWithoutExtension(target.Split('!')[0]);
                if (dependency is not ("mscorlib" or "System.Runtime" or "System.Private.CoreLib" or "netstandard"))
                {
                    if (!candidates.ContainsKey(dependency) || op.Member.Kind != HandleKind.MemberReference)
                        return "external_call";
                    var other = Index(dependency);
                    if (!other.Methods.TryGetValue(key, out var direct) || direct.IsNil) return "external_call";
                    var otherReader = other.Pe.GetMetadataReader();
                    if (ModuleInitializer(otherReader)) return "module_initializer";
                    if (op.Op.Name == "callvirt" && otherReader.GetMethodDefinition(direct).Attributes.HasFlag(MethodAttributes.Virtual))
                        return "virtual_call";
                    if (Visit(dependency, direct, depth + 1) is { } skip) return skip;
                    continue;
                }
                if (op.Op.Name == "callvirt" && depth == 0 && key is
                    "System.Object::GetHashCode()->System.Int32" or "System.Object::ToString()->System.String")
                {
                    int input = Receiver(body.Instructions, i);
                    if ((uint)input >= leaf.Inputs.Length || leaf.Inputs[input].Code != 0x12) return "virtual_call";
                    string signature = leaf.Inputs[input].Name + key["System.Object".Length..];
                    if (!methods.TryGetValue(signature, out var handle) || handle.IsNil ||
                        !leaf.VirtualMethods.Contains(Leaf.VirtualKey(names.Method(handle)!))) return "virtual_call";
                    var implementation = reader.GetMethodDefinition(handle);
                    if ((implementation.Attributes & (MethodAttributes.NewSlot | MethodAttributes.Virtual)) != MethodAttributes.Virtual ||
                        !reader.GetTypeDefinition(implementation.GetDeclaringType()).Attributes.HasFlag(TypeAttributes.Sealed)) return "virtual_call";
                    if (Visit(assembly, handle, depth + 1) is { } reason) return reason;
                    continue;
                }
                if (key is "System.Array::GetLength(System.Int32)->System.Int32" or "System.Array::get_Rank()->System.Int32" or
                    "System.Array::get_Length()->System.Int32" or "System.Object::.ctor()->System.Void" or "System.String::get_Length()->System.Int32" or
                    "System.String::get_Chars(System.Int32)->System.Char" or
                    "System.String::op_Equality(System.String,System.String)->System.Boolean" or
                    "System.String::op_Inequality(System.String,System.String)->System.Boolean" or
                    "System.String::Equals(System.String)->System.Boolean" or
                    "System.String::IsNullOrEmpty(System.String)->System.Boolean" or
                    "System.String::.ctor(System.Char[])->System.Void" or "System.String::ToCharArray()->System.Char[]" ||
                    key.StartsWith("System.Math::", StringComparison.Ordinal) ||
                    key.StartsWith("System.MathF::", StringComparison.Ordinal)) continue;
                return "external_call";
            }
            active.Remove(node);
            return null;
        }
        return Visit(name, root, 0);
    }

    (PEReader Pe, Dictionary<string, MethodDefinitionHandle> Methods) Index(string name)
    {
        if (!indexes.TryGetValue(name, out var index))
        {
            var pe = new PEReader(new MemoryStream(candidates[name]));
            var reader = pe.GetMetadataReader();
            var names = new CallNames(reader);
            Dictionary<string, MethodDefinitionHandle> methods = [];
            foreach (var handle in reader.MethodDefinitions)
            {
                var method = reader.GetMethodDefinition(handle);
                if (method.GetGenericParameters().Count > 0) continue;
                string key = Key(names.Method(handle)!);
                if (!methods.TryAdd(key, handle)) methods[key] = default;
            }
            indexes.Add(name, index = (pe, methods));
        }
        return index;
    }

    public string? Bind(string image, string signature, Leaf leaf, bool classify, out ManagedMethod? candidate)
    {
        candidate = null;
        string name = Path.GetFileNameWithoutExtension(image);
        if (name is "System.Private.CoreLib" or "System.Runtime" or "mscorlib" or "netstandard" ||
            !candidates.ContainsKey(name)) return "missing_candidate";
        var index = Index(name);
        var metadata = index.Pe.GetMetadataReader();
        if (ModuleInitializer(metadata)) return "module_initializer";
        if (!index.Methods.TryGetValue(Key(signature), out var id) || id.IsNil ||
            metadata.GetMethodDefinition(id).Attributes.HasFlag(MethodAttributes.Static) == leaf.Instance)
            return "missing_candidate";
        HashSet<(string, EntityHandle)> fields = [];
        if (Verify(name, id, leaf, fields) is { } reason) return reason;
        try
        {
            var assembly = LoadFromAssemblyName(new AssemblyName(name));
            var module = assembly.ManifestModule;
            var method = module.ResolveMethod(MetadataTokens.GetToken(id))!;
            if (method.IsConstructor != leaf.Constructor) return "missing_candidate";
            var projection = new FieldProjection(catalog, runtime, leaf, ManagedName);
            foreach (var (source, handle) in fields)
            {
                var origin = LoadFromAssemblyName(new AssemblyName(source)).ManifestModule;
                var field = origin.ResolveField(MetadataTokens.GetToken(handle))!;
                var type = field.DeclaringType!;
                if (field.IsStatic && !SafeInitialization(type)) return "global_access";
                projection.Include(field);
            }
            foreach (var (owner, offset) in leaf.StaticAccesses)
            {
                string declaring = runtime.Name(owner);
                string dependency = catalog.Assemblies[catalog.Images[catalog.TypeImages[owner]].Assembly].Name;
                if (!candidates.ContainsKey(dependency)) continue;
                var descriptor = projection.StaticOwner(owner);
                var member = catalog.Types[owner].Container < 0 ? runtime.FieldAt(owner, (ulong)offset, true)
                    : offset == 0 ? descriptor.Singleton : null;
                if (member == null) continue;
                var type = LoadFromAssemblyName(new AssemblyName(dependency)).GetType(declaring);
                if (type == null) continue;
                if (type.IsGenericTypeDefinition)
                {
                    int argument = descriptor.TypeArgument;
                    if (argument < 0) return "generic_method";
                    string imageName = catalog.Assemblies[catalog.Images[catalog.TypeImages[argument]].Assembly].Name;
                    var concrete = LoadFromAssemblyName(new AssemblyName(imageName)).GetType(runtime.Name(argument));
                    if (concrete == null) return "unknown_layout";
                    type = type.MakeGenericType(concrete);
                }
                if (!SafeInitialization(type)) return "global_access";
                var field = type.GetField(projection.Member(owner, member.Name),
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly);
                if (field != null) projection.Include(field);
            }
            projection.Apply();
            if (leaf.Result.Size == 0 && leaf.Statics.Length == 0 && !leaf.Inputs.Any(v => v.Mutable))
                return "unobservable_void";
            List<ValueCodec> inputs = [];
            if (leaf.Instance) inputs.Add(ValueCodec.Bind(method.DeclaringType!, leaf.Inputs[0], classify, SafeInitialization));
            foreach (var parameter in method.GetParameters())
            {
                var type = parameter.ParameterType;
                var layout = leaf.Inputs[inputs.Count];
                if (type.IsByRef != layout.ByRef) return "unknown_layout";
                inputs.Add(ValueCodec.Bind(type.IsByRef ? type.GetElementType()! : type, layout, classify, SafeInitialization));
            }
            foreach (var slot in leaf.Statics) inputs.Add(ValueCodec.Bind(slot.Field.FieldType, slot.Layout, classify, SafeInitialization));
            var result = ValueCodec.Bind(method is MethodInfo info ? info.ReturnType : typeof(void), leaf.Result, classify, SafeInitialization);
            if (!classify) candidate = new(method, [.. inputs], result);
            return null;
        }
        catch (Exception ex) when (ex is TypeLoadException or FileNotFoundException or FileLoadException or
            InvalidDataException or ArgumentException or NotSupportedException or BadImageFormatException or TargetInvocationException or
            MissingMemberException or ReflectionTypeLoadException)
        {
            return ex.Message is "global_access" or "generic_method" or "object_depth_exceeded" or "non_blittable" or
                "unsupported_class" or "pointer" or "unsupported_array" ? ex.Message : "unknown_layout";
        }
    }

    public void Dispose()
    {
        foreach (var index in indexes.Values) index.Pe.Dispose();
        Unload();
    }
}
