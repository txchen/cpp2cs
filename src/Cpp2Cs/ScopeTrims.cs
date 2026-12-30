using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;

namespace Cpp2Cs;

sealed record ScopeTrim(string? Method = null, string? Type = null, string? NamespacePrefix = null, string? Reason = null)
{
    public bool Matches(string method, string owner)
    {
        if (Method != null) return method == Method;
        if (Type != null) return owner == Type;
        return owner.AsSpan(owner.IndexOf('!') + 1).StartsWith(NamespacePrefix + ".", StringComparison.Ordinal);
    }
}

sealed record VerifyScope(string[]? MetadataImages, string? ScopeTrimsSha256, Dictionary<string, ScopeTrim>? Rules)
{
    public static VerifyScope? Create(Metadata catalog, RuntimeTypes runtime, SortedSet<string> assemblies, bool listImages, string? path)
    {
        string[]? images = listImages ? [.. catalog.Images.Select(i => i.Name)] : null;
        if (path == null) return listImages ? new(images, null, null) : null;
        byte[] bytes = File.ReadAllBytes(path);
        var trims = ScopeTrims.Load(bytes).Trims;
        var methodOwners = trims.Where(t => t.Method != null).Select(t => t.Method!.Split("::", 2)[0]).ToHashSet(StringComparer.Ordinal);
        Dictionary<string, ScopeTrim> rules = [];
        foreach (var (index, type) in catalog.Types.Index())
        {
            string image = catalog.Images[catalog.TypeImages[index]].Name;
            if (assemblies.Count != 0 && !assemblies.Contains(image)) continue;
            string owner = $"{image}!{runtime.Name(index)}";
            var match = trims.FirstOrDefault(t => t.Matches("", owner));
            if (match != null) rules.Add($"{image}!0x{type.Token:X8}", match);
            bool hasMethods = methodOwners.Contains(owner);
            if (match == null && !hasMethods) continue;
            foreach (int i in Enumerable.Range(Math.Max(0, type.Methods.Start), type.Methods.Count))
            {
                string method = hasMethods ? runtime.OpenMethod(i) : "";
                if (trims.FirstOrDefault(t => t.Matches(method, owner)) is { } rule)
                    rules.Add($"{image}!0x{catalog.Methods[i].Token:X8}", rule);
            }
        }
        return new(images, Reports.Hash(bytes), rules);
    }
}

sealed record ScopeTrims(int SchemaVersion, ScopeTrim[] Trims)
{
    public static ScopeTrims Load(ReadOnlySpan<byte> data)
    {
        ScopeTrims manifest;
        try { manifest = Reports.Load<ScopeTrims>(data); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException) { throw new InvalidDataException($"Invalid --scope-trims JSON: {ex.Message}", ex); }
        if (manifest.SchemaVersion != 1) throw new InvalidDataException("Use schemaVersion 1 for --scope-trims.");
        HashSet<(string? Method, string? Type, string? NamespacePrefix)> selectors = [];
        foreach (var (index, trim) in manifest.Trims.Index())
        {
            bool valid = trim switch
            {
                { Method: string method, Type: null, NamespacePrefix: null } => ManagedSelector.Method(method),
                { Method: null, Type: string type, NamespacePrefix: null } => ManagedSelector.Type(type),
                { Method: null, Type: null, NamespacePrefix: string prefix } => prefix.Split('.').All(SyntaxFacts.IsValidIdentifier),
                _ => false
            };
            if (!valid || trim == null || trim.Reason is string reason && string.IsNullOrWhiteSpace(reason))
                throw new InvalidDataException($"Invalid --scope-trims entry at trims[{index}]. Supply one method, type or namespacePrefix and an optional non-empty reason.");
            if (!selectors.Add((trim.Method, trim.Type, trim.NamespacePrefix)))
                throw new InvalidDataException($"Duplicate --scope-trims selector at trims[{index}].");
        }
        return manifest;
    }
}
