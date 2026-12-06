using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed record AssetManifestEntry(string Path, long Size, string Sha256);
sealed record AssetManifestDocument(int SchemaVersion, AssetManifestEntry[] Files);

static class AssetManifest
{
    static readonly Regex LowerHex64 = new(@"\A[0-9a-f]{64}\z");
    static readonly JsonDocumentOptions StrictJson = new() { CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false };

    public static AssetManifestDocument Compute(string projectRoot, string[] files)
    {
        var entries = files
            .Select(full =>
            {
                string rel = Path.GetRelativePath(projectRoot, full).Replace(Path.DirectorySeparatorChar, '/');
                using var stream = File.OpenRead(full);
                long size = stream.Length;
                string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
                return new AssetManifestEntry(rel, size, hash);
            })
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .ToArray();
        return new(1, entries);
    }

    public static void Write(string destination, string projectRoot, string[] files) =>
        Reports.Save(destination, Compute(projectRoot, files));

    public static AssetManifestDocument Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path), StrictJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Asset manifest must be a JSON object.");

        var rootSeen = new HashSet<string>(StringComparer.Ordinal);
        int? schemaVersion = null;
        JsonElement? filesElement = null;
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            if (!rootSeen.Add(prop.Name))
                throw new InvalidDataException($"Duplicate asset manifest property: {prop.Name}.");
            if (prop.Name == "schemaVersion" && prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt32(out int v))
                schemaVersion = v;
            else if (prop.Name == "files" && prop.Value.ValueKind == JsonValueKind.Array)
                filesElement = prop.Value;
            else
                throw new InvalidDataException($"Unsupported asset manifest property: {prop.Name}.");
        }
        if (schemaVersion != 1 || filesElement == null)
            throw new InvalidDataException("Asset manifest requires schemaVersion 1 and a files array.");

        var entries = new List<AssetManifestEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in filesElement.Value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Each asset manifest entry must be a JSON object.");
            var itemSeen = new HashSet<string>(StringComparer.Ordinal);
            string? relPath = null, sha = null;
            long? size = null;
            foreach (var prop in item.EnumerateObject())
            {
                if (!itemSeen.Add(prop.Name))
                    throw new InvalidDataException($"Duplicate asset manifest entry field: {prop.Name}.");
                switch (prop.Name)
                {
                    case "path" when prop.Value.ValueKind == JsonValueKind.String:
                        relPath = prop.Value.GetString();
                        break;
                    case "size" when prop.Value.ValueKind == JsonValueKind.Number && prop.Value.TryGetInt64(out long s) && s >= 0:
                        size = s;
                        break;
                    case "sha256" when prop.Value.ValueKind == JsonValueKind.String:
                        sha = prop.Value.GetString();
                        break;
                    default:
                        throw new InvalidDataException($"Invalid asset manifest entry field: {prop.Name}.");
                }
            }
            if (!IsValidRelativePath(relPath) || size == null || sha == null || !LowerHex64.IsMatch(sha))
                throw new InvalidDataException("Invalid asset manifest entry values.");
            if (!seen.Add(relPath!))
                throw new InvalidDataException($"Duplicate asset manifest path: {relPath}.");
            entries.Add(new(relPath!, size.Value, sha));
        }
        return new(1, entries.ToArray());
    }

    static bool IsValidRelativePath(string? relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath)) return false;
        if (relPath.StartsWith('/') || relPath.Contains('\\') || relPath.Contains('\0')) return false;
        if (relPath.Length >= 2 && relPath[1] == ':') return false;
        if (Path.IsPathRooted(relPath)) return false;
        var segments = relPath.Split('/');
        foreach (string seg in segments)
            if (seg.Length == 0 || seg is "." or "..") return false;
        return true;
    }

    public static void Verify(string manifestPath, string projectRoot, string[] files, Action<string, string, string> add)
    {
        var expected = Load(manifestPath);
        var actual = Compute(projectRoot, files);
        var actualMap = actual.Files.ToDictionary(e => e.Path, StringComparer.Ordinal);
        var expectedMap = expected.Files.ToDictionary(e => e.Path, StringComparer.Ordinal);

        foreach (var entry in expected.Files)
        {
            string fullPath = Path.Combine(projectRoot, entry.Path.Replace('/', Path.DirectorySeparatorChar));
            if (!actualMap.TryGetValue(entry.Path, out var current))
                add(fullPath, "MANIFEST_FILE_MISSING", $"Expected {entry.Size} bytes (sha256 {entry.Sha256}).");
            else if (current.Size != entry.Size || !string.Equals(current.Sha256, entry.Sha256, StringComparison.Ordinal))
                add(fullPath, "MANIFEST_HASH_MISMATCH", $"Expected {entry.Size}B/{entry.Sha256}, actual {current.Size}B/{current.Sha256}.");
        }

        foreach (var current in actual.Files)
        {
            if (!expectedMap.ContainsKey(current.Path))
            {
                string fullPath = Path.Combine(projectRoot, current.Path.Replace('/', Path.DirectorySeparatorChar));
                add(fullPath, "MANIFEST_UNEXPECTED_FILE", $"Unexpected file ({current.Size} bytes, sha256 {current.Sha256}).");
            }
        }
    }
}
