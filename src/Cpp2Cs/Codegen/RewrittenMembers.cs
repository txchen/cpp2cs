using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using static Cpp2Cs.DeclarationJoin;

namespace Cpp2Cs;

static class RewrittenMembers
{
    internal static string EncodedOwner(string owner)
    {
        var parts = owner.Split('+');
        for (int i = 1; i < parts.Length; i++)
        {
            int arity = parts[i].LastIndexOf('`');
            if (arity < 0) arity = parts[i].Length;
            parts[i] = Declarations.Identifier(parts[i][..arity]) + parts[i][arity..];
        }
        return string.Join('+', parts);
    }

    static string Stem(string name)
    {
        const string marker = "__metadata_";
        int at = name.LastIndexOf(marker, StringComparison.Ordinal);
        if (at <= 0) return name;
        string suffix = name[(at + marker.Length)..];
        return suffix.Length > 0 && suffix.All(char.IsAsciiHexDigit) ? name[..at] : name;
    }

    static string InterfaceName(string name) => name.Replace("global::", "").Replace(" ", "");

    static bool SameInterface(IMethodSymbol source, IMethodSymbol target, MetadataReader reader)
    {
        if (target.ExplicitInterfaceImplementations is [var slot] && source.ExplicitInterfaceImplementations is [var original])
            return original.MetadataName == slot.MetadataName && OpenName(original.ContainingType) == OpenName(slot.ContainingType);

        // A facade can leave Roslyn without a resolved interface symbol. Check the MethodImpl row itself.
        var handle = MetadataTokens.MethodDefinitionHandle(target.MetadataToken & 0xffffff);
        var type = reader.GetTypeDefinition(reader.GetMethodDefinition(handle).GetDeclaringType());
        if (type.GetMethodImplementations().Select(reader.GetMethodImplementation).Where(i => i.MethodBody == handle)
            .ToArray() is not [var impl] || new CallNames(reader).Method(impl.MethodDeclaration) is not string signature) return false;
        int start = signature.IndexOf('!') + 1, end = signature.IndexOf("::", StringComparison.Ordinal);
        string owner = signature[start..end];
        string method = signature[(end + 2)..signature.IndexOf('(')];
        if (source.MetadataName == "MoveNext")
            return method == source.MetadataName && source.ContainingType.AllInterfaces.Any(t => OpenName(t) == owner);
        string declared = System.Text.RegularExpressions.Regex.Replace(owner, @"`[0-9]+", "").Replace('+', '.') + "." + method;
        return InterfaceName(source.MetadataName) == declared && InterfaceName(target.MetadataName) == declared;
    }

    static bool Created(PEReader pe, IMethodSymbol source, IMethodSymbol target)
    {
        var owner = source.ContainingType;
        string name = source.MetadataName;
        bool state = name == "MoveNext";
        if (state)
        {
            if (!GeneratedAliases.TryParseStateMachineNestedName(owner.MetadataName, out _, out _)) return false;
            name = owner.MetadataName;
        }
        int end = name.IndexOf('>');
        if (!name.StartsWith('<') || end <= 1) return false;
        if (state || owner.MetadataName.StartsWith("<>c", StringComparison.Ordinal)) owner = owner.ContainingType;
        if (owner == null || owner.GetMembers(name[1..end]).OfType<IMethodSymbol>().ToArray() is not [var parent]) return false;
        var container = state || source.ContainingType.MetadataName.StartsWith("<>c", StringComparison.Ordinal)
            ? target.ContainingType.ContainingType : target.ContainingType;
        if (container == null || container.GetMembers(parent.MetadataName).OfType<IMethodSymbol>()
            .Where(m => GeneratedAliases.SameOwnerSignature(parent, m)).ToArray() is not [var caller] || caller.MetadataToken == 0) return false;
        var reader = pe.GetMetadataReader();
        var method = reader.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(caller.MetadataToken & 0xffffff));
        if (method.RelativeVirtualAddress == 0) return false;
        var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
        bool References(CilInstruction i)
        {
            if (i.Member.Kind != HandleKind.MethodDefinition) return false;
            if (state) return i.Op.Name == "newobj" && MetadataTokens.GetToken(reader.GetMethodDefinition((MethodDefinitionHandle)i.Member)
                .GetDeclaringType()) == target.ContainingType.MetadataToken;
            return i.Op.Name is "ldftn" or "ldvirtftn" or "call" or "callvirt" && MetadataTokens.GetToken(i.Member) == target.MetadataToken;
        }
        return body.Instructions.Count(References) == 1;
    }

    static bool Scaffold(IMethodSymbol source)
    {
        string type = source.ContainingType.MetadataName;
        if (type != "<>c" && !type.StartsWith("<>c`", StringComparison.Ordinal) &&
            !type.StartsWith("<>c__DisplayClass", StringComparison.Ordinal) &&
            !GeneratedAliases.TryParseStateMachineNestedName(type, out _, out _)) return false;
        string name = source.MetadataName;
        return name is ".ctor" or ".cctor" || name[(name.LastIndexOf('.') + 1)..] is "Dispose" or "Reset" or "get_Current";
    }

    static HashSet<int> ReferencedTypes(PEReader pe, MetadataReader reader)
    {
        HashSet<int> types = [];
        var names = new CallNames(reader);
        foreach (var handle in reader.MethodDefinitions)
        {
            var method = reader.GetMethodDefinition(handle);
            if (method.RelativeVirtualAddress == 0 ||
                (method.ImplAttributes & MethodImplAttributes.CodeTypeMask) != MethodImplAttributes.IL) continue;
            var body = CilBody.Read(pe.GetMethodBody(method.RelativeVirtualAddress), reader);
            foreach (var instruction in body.Instructions)
            {
                if (instruction.Op.Name is not ("newobj" or "ldsfld")) continue;
                var member = instruction.Member;
                EntityHandle owner = member.Kind switch
                {
                    HandleKind.MethodDefinition => reader.GetMethodDefinition((MethodDefinitionHandle)member).GetDeclaringType(),
                    HandleKind.FieldDefinition => reader.GetFieldDefinition((FieldDefinitionHandle)member).GetDeclaringType(),
                    HandleKind.MemberReference => names.TypeInstance(reader.GetMemberReference((MemberReferenceHandle)member).Parent).Type,
                    _ => default
                };
                // A singleton initializer can construct its own type even when no caller uses it.
                if (owner.Kind == HandleKind.TypeDefinition && owner != method.GetDeclaringType())
                    types.Add(MetadataTokens.GetToken(owner));
            }
        }
        return types;
    }

    internal static Dictionary<int, IMethodSymbol> Resolve(
        IEnumerable<(int Index, string Owner, IMethodSymbol Source, MethodSignature Signature)> methods,
        IAssemblySymbol candidate, PEReader pe, IReadOnlyDictionary<string, string> aliases, HashSet<int> claimed)
    {
        List<(int Index, IMethodSymbol Target)> edges = [];
        HashSet<int>? referenced = null;
        var reader = pe.GetMetadataReader();
        foreach (var group in methods.GroupBy(m => m.Owner))
        {
            string owner = aliases.GetValueOrDefault(group.Key, group.Key);
            var type = candidate.GetTypeByMetadataName(owner);
            string encoded = EncodedOwner(owner);
            bool restored = type == null && encoded != owner;
            if (restored) type = candidate.GetTypeByMetadataName(encoded);
            if (type == null) continue;
            var members = type.GetMembers().OfType<IMethodSymbol>().Where(m => m.MetadataToken != 0).ToArray();
            var names = members.ToLookup(m => Stem(m.MetadataName));
            var implementations = members.Where(m => m.MetadataName.Contains('.') && m.MetadataName[0] != '.').ToArray();
            List<(int Index, IMethodSymbol Target)> scaffold = [];
            bool created = false;
            foreach (var (index, _, source, signature) in group)
            {
                string name = source.MetadataName;
                string id = name is ".ctor" or ".cctor" ? name : Declarations.Identifier(name);
                var possible = names[Stem(name)].Concat(names[id]);
                if (name.IndexOf('.') > 0 || name == "MoveNext")
                    possible = possible.Concat(implementations.Where(m => SameInterface(source, m, reader)));
                var matches = possible.DistinctBy(m => m.MetadataToken).Where(m => Matches(m, source, signature)).ToArray();
                if (matches.Length != 1 || !restored && matches[0].MetadataName == name)
                {
                    foreach (var match in matches) claimed.Add(match.MetadataToken);
                    continue;
                }
                if (name.StartsWith('<') || name == "MoveNext")
                {
                    if (!Created(pe, source, matches[0])) continue;
                    created = true;
                }
                if (restored && Scaffold(source)) scaffold.Add((index, matches[0]));
                else edges.Add((index, matches[0]));
            }
            if (scaffold.Count != 0 && (created || (referenced ??= ReferencedTypes(pe, reader)).Contains(type.MetadataToken)))
                edges.AddRange(scaffold);
        }
        return edges.GroupBy(e => e.Target.MetadataToken).Where(g => !claimed.Contains(g.Key) && g.Count() == 1)
            .Select(g => g.Single()).ToDictionary(e => e.Index, e => e.Target);
    }
}
