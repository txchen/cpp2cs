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
        return image == null ? null : LoadBytes(NativeAssembly.EmitCompilerReference(image, catalog, runtime));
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

    static string? Verify(PEReader pe, MethodDefinitionHandle root, Leaf leaf, Dictionary<string, MethodDefinitionHandle> methods)
    {
        var reader = pe.GetMetadataReader();
        var names = new CallNames(reader);
        HashSet<MethodDefinitionHandle> active = [];
        Dictionary<MethodDefinitionHandle, int> visited = [];
        string? Visit(MethodDefinitionHandle id, int depth)
        {
            if (depth > Eligibility.MaxDepth || active.Contains(id) || visited.Count >= 256) return "call_depth_exceeded";
            if (visited.GetValueOrDefault(id, -1) >= depth) return null;
            visited[id] = depth;
            active.Add(id);
            var method = reader.GetMethodDefinition(id);
            if (method.ImplAttributes.HasFlag(MethodImplAttributes.InternalCall)) return "icall";
            if (method.Attributes.HasFlag(MethodAttributes.PinvokeImpl)) return "external_call";
            if (method.RelativeVirtualAddress == 0) return "managed_stub";
            if (method.GetGenericParameters().Count > 0) return "generic_method";
            var owner = reader.GetTypeDefinition(method.GetDeclaringType());
            if (owner.GetMethods().Any(h => reader.GetString(reader.GetMethodDefinition(h).Name) == ".cctor"))
                return "global_access";
            var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            if (body.IsNotImplementedStub(reader) || body.Instructions is [{ Op.Name: "ldnull" }, { Op.Name: "throw" }])
                return "managed_stub";
            if (body.Regions.Length != 0) return "unsupported_instruction";
            for (int i = 0; i < body.Instructions.Length; i++)
            {
                var op = body.Instructions[i];
                if (op.Op.Name is "ldsfld" or "ldsflda" or "stsfld") return "global_access";
                if (op.Op.Name == "box") return "allocation";
                if (op.Op.Name is "calli" or "jmp" or "ldftn" or "ldvirtftn") return "external_call";
                if (op.Op.Name is "throw" or "rethrow" or "cpblk" or "initblk" or "localloc" or "mkrefany" or "refanyval")
                    return "unsupported_instruction";
                if (op.Op.Name is not ("call" or "newobj" or "callvirt")) continue;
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
                    if (Visit(callee, depth + 1) is { } reason) return reason;
                    continue;
                }
                string target = names.Method(op.Member) ?? "";
                if (op.Member.Kind == HandleKind.MemberReference &&
                    reader.GetMemberReference((MemberReferenceHandle)op.Member).Parent is { Kind: HandleKind.TypeSpecification } parent &&
                    reader.GetBlobReader(reader.GetTypeSpecification((TypeSpecificationHandle)parent).Signature).ReadSignatureTypeCode() == SignatureTypeCode.Array &&
                    reader.GetString(reader.GetMemberReference((MemberReferenceHandle)op.Member).Name) is "Get" or "Set" or "Address" or ".ctor")
                    continue;
                if (target.Contains("!System.NotImplementedException::.ctor(", StringComparison.Ordinal))
                    return "managed_stub";
                if (target.Split('!')[0] is not ("mscorlib.dll" or "System.Runtime.dll" or "System.Private.CoreLib.dll" or "netstandard.dll"))
                    return "external_call";
                string key = Key(target);
                if (op.Op.Name == "callvirt" && id == root && key is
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
                    if (Visit(handle, depth + 1) is { } reason) return reason;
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
            active.Remove(id);
            return null;
        }
        return Visit(root, 0);
    }

    public string? Bind(string image, string signature, Leaf leaf, bool classify, out ManagedMethod? candidate)
    {
        candidate = null;
        string name = Path.GetFileNameWithoutExtension(image);
        if (name is "System.Private.CoreLib" or "System.Runtime" or "mscorlib" or "netstandard" ||
            !candidates.TryGetValue(name, out var bytes)) return "missing_candidate";
        if (!indexes.TryGetValue(name, out var index))
        {
            var pe = new PEReader(new MemoryStream(bytes));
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
        var metadata = index.Pe.GetMetadataReader();
        if (ModuleInitializer(metadata)) return "module_initializer";
        if (!index.Methods.TryGetValue(Key(signature), out var id) || id.IsNil ||
            metadata.GetMethodDefinition(id).Attributes.HasFlag(MethodAttributes.Static) == leaf.Instance)
            return "missing_candidate";
        if (Verify(index.Pe, id, leaf, index.Methods) is { } reason) return reason;
        try
        {
            var assembly = LoadFromAssemblyName(new AssemblyName(name));
            var method = (MethodInfo)assembly.ManifestModule.ResolveMethod(MetadataTokens.GetToken(id))!;
            List<ValueCodec> inputs = [];
            if (leaf.Instance) inputs.Add(ValueCodec.Bind(method.DeclaringType!, leaf.Inputs[0], classify));
            foreach (var parameter in method.GetParameters())
            {
                var type = parameter.ParameterType;
                var layout = leaf.Inputs[inputs.Count];
                if (type.IsByRef != layout.ByRef) return "unknown_layout";
                inputs.Add(ValueCodec.Bind(type.IsByRef ? type.GetElementType()! : type, layout, classify));
            }
            var result = ValueCodec.Bind(method.ReturnType, leaf.Result, classify);
            if (!classify) candidate = new(method, [.. inputs], result);
            return null;
        }
        catch (Exception ex) when (ex is TypeLoadException or FileNotFoundException or FileLoadException or
            InvalidDataException or ArgumentException or NotSupportedException or BadImageFormatException or TargetInvocationException)
        {
            return ex.Message == "global_access" ? ex.Message : "unknown_layout";
        }
    }

    public void Dispose()
    {
        foreach (var index in indexes.Values) index.Pe.Dispose();
        Unload();
    }
}
