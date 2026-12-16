using System.Buffers.Binary;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

public sealed partial class ImporterRules
{
    static (int Width, int Height, int PngColor) Dimensions(string path)
    {
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
            ImageCodecs.TryReadPngBitDepth(path, out int width, out int height, out byte depth, out byte color))
            return (width, height, depth == 8 ? color : -1);
        if (path.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
        {
            using var stream = File.OpenRead(path);
            Span<byte> header = stackalloc byte[18];
            if (stream.Read(header) == header.Length && header[2] is 1 or 2 or 3 or 9 or 10 or 11)
                return (BinaryPrimitives.ReadUInt16LittleEndian(header[12..]), BinaryPrimitives.ReadUInt16LittleEndian(header[14..]), -1);
        }
        return default;
    }

    static bool BlockFormat(int? format) => format is 10 or 12 or >= 24 and <= 29;

    static bool LossyFormat(int? format) => format is 10 or 12 or >= 24 and <= 36 or >= 41 and <= 53 or >= 64 and <= 71 or -5 or -7 or >= -61 and <= -48;

    static bool ProtectedTexture(string relativePath, string root) =>
        Regex.IsMatch(relativePath, @"(?i)(?:^|[/\\_. -])(?:ui|fonts?|atlas|sdf|normal)(?:[/\\_. -]|$)") ||
        Regex.IsMatch(root, @"(?m)^  (?:textureType: *[1-9]|textureShape: *(?!1\b)\d|(?:isReadable|spriteMode|convertToNormalMap): *[1-9])");

    string Texture(string path, string guid, string root, Action<string, string, string> issue, Action<string, string>? finding, bool restore)
    {
        string image = path[..^5], stem = Path.GetFileNameWithoutExtension(image);
        var exports = images[stem];
        if (!exports.Contains(image)) return root;
        var (width, height, color) = Dimensions(image);
        if (width == 0 || height == 0) return root;
        var matches = originals[stem];
        var source = exports.Count() == 1 && matches.Count() == 1 && matches.First() is { ClassId: 28, ImageCount: 1, Dimension: 2 } original &&
            original.Width == width && original.Height == height ? original : null;
        var filter = Regex.Match(root, @"(?m)^(?:  filterMode: *|  textureSettings:[ \t]*\r?\n(?:    [^\n]*\n)*?    filterMode: *)(\d+|Point)[ \t]*\r?$").Groups[1].Value;
        bool point = filter is "0" or "Point";
        bool lookup = IsDataLookupTexture(stem);
        bool aligned = width % 4 == 0 && height % 4 == 0;
        bool knownBlock = BlockFormat(source?.TextureFormat);
        bool pixelArt = !lookup && !knownBlock && Math.Max(width, height) <= 512 &&
            (point || finding != null && source is { FilterMode: 0, IsUncompressed: true });
        bool expansion = (knownBlock || !matches.Any() && (long)width * height >= 1024 * 1024) &&
            !lookup && !point && source is not { FilterMode: 0 } and not { IsReadable: true } &&
            !uiTextures.Contains(guid) && !ProtectedTexture(Path.GetRelativePath(project, image), root);
        if (!pixelArt && !expansion && (aligned || finding == null)) return root;
        bool canRestore = restore && expansion && aligned && color is 2 or 6 && guid.Length != 0 && filter is "1" or "2" &&
            source is { TextureFormat: 10 or 12 or 25, FilterMode: 1 or 2 } &&
            Regex.IsMatch(root, @"(?m)^  textureType: *0 *\r?$") && Regex.IsMatch(root, @"(?m)^  isReadable: *0 *\r?$");

        string Inspect(string entry, string target, string indent)
        {
            string Pattern(string key) => $@"(?m)^({indent}{key}: *)(-?\d+)(?=[ \t]*\r?$)";
            int? Number(string key) => int.TryParse(Regex.Match(entry, Pattern(key)).Groups[2].Value, out int n) ? n : null;
            string Set(string text, string key, int value) => Regex.Replace(text, Pattern(key), "${1}" + value);
            int? format = Number("textureFormat"), compression = Number("textureCompression");
            bool crunch = Number("crunchedCompression") == 1;
            bool automatic = format is null or -1;
            if (!aligned && (BlockFormat(format) || automatic && crunch && compression != 0) &&
                !Regex.IsMatch(root, @"(?m)^  nPOTScale: *[1-3]\b"))
                finding?.Invoke("TEXTURE_BLOCK_MISALIGNED", $"{target}: {width}x{height} is not a multiple of four. DXT, BC or Crunch can fall back to RGBA32.");
            if (pixelArt && (LossyFormat(format) || automatic && compression > 0))
            {
                string result = Set(entry, "textureCompression", 0);
                return LossyFormat(format) ? Set(result, "textureFormat", 4) : result;
            }
            if (!expansion || !(format is 3 or 4 || automatic && compression == 0)) return entry;
            string evidence = knownBlock ? $"Original format: {source!.TextureFormat}." : "Check whether this large image needs uncompressed storage.";
            finding?.Invoke("TEXTURE_UNCOMPRESSED_EXPANSION", $"{target}: {width}x{height} is uncompressed. {evidence}");
            if (!canRestore || crunch || compression != 0) return entry;
            // Default settings select the codec per build target. Do not force desktop BC formats on mobile.
            int? desired = target switch
            {
                "DefaultTexturePlatform" when source!.TextureFormat != 25 => -1,
                "Standalone" when format != null && (source!.TextureFormat != 10 || color == 2) => source.TextureFormat,
                _ => null
            };
            if (desired == null) return entry;
            issue("TEXTURE_COMPRESSION_RESTORE", "TEXTURE_UNCOMPRESSED_EXPANSION",
                $"{target}: set textureFormat to {desired} and textureCompression to 1. Original format: {source!.TextureFormat}.");
            return Set(Set(entry, "textureFormat", desired.Value), "textureCompression", 1);
        }

        string result = Regex.Matches(root, PlatformEntry).Any(e => DefaultPlatform(e.Value))
            ? root : Inspect(root, "DefaultTexturePlatform", "  ");
        result = Regex.Replace(result, PlatformEntry, m =>
        {
            if (!DefaultPlatform(m.Value) && !Regex.IsMatch(m.Value, @"(?m)^    overridden: *1 *\r?$")) return m.Value;
            string target = Regex.Match(m.Value, @"(?m)^(?:  - |    )buildTarget: *([^\r\n]+?) *\r?$").Groups[1].Value;
            return Inspect(m.Value, target, "    ");
        });
        if (pixelArt && result != root) issue("PIXEL_ART_META", "PIXEL_ART_LOSSY_COMPRESSION", $"{width}x{height} point-filtered texture.");
        return result;
    }
}
