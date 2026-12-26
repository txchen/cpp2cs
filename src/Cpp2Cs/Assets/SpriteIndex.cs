using System.Buffers.Binary;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

public sealed class SpriteIndex
{
    private readonly Dictionary<(string, long), float[]?> originals = [];
    private const string Number = @"(?<v>[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)";
    private const string End = @"[ \t]*(?=\r?$)";
    private static Regex Field(string expression) => new(expression, RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex Header = Field(@"^--- !u!(?<type>[0-9]+) ");
    private static readonly Regex Render = Field(@"^  m_RD:" + End);
    private static readonly Regex Settings = Field(@"^    settingsRaw: ([0-9]+)" + End);
    private static readonly Regex Key = Field(@"^  m_RenderDataKey:[ \t]*\r?\n    ([a-fA-F0-9]{32}): (-?[0-9]+)" + End);
    private static Regex Rect(string indent, string name) => Field("^" + indent + name + @":[ \t]*\r?\n" + indent + @"  serializedVersion: [0-9]+" + string.Concat(new[] { "x", "y", "width", "height" }.Select(k => @"[ \t]*\r?\n" + indent + "  " + k + ": " + Number)) + End);
    private static Regex Vector(string field, params string[] keys) => Field("^" + field + @": \{" + string.Join(@",[ \t]*", keys.Select(k => k + @":[ \t]*" + Number)) + @"\}" + End);
    private static readonly Regex Bounds = Rect("  ", "m_Rect"), Texture = Rect("    ", "textureRect");
    private static readonly Regex Offset = Vector("  m_Offset", "x", "y"), Border = Vector("  m_Border", "x", "y", "z", "w"), Pivot = Vector("  m_Pivot", "x", "y");
    private static readonly Regex Trim = Vector("    textureRectOffset", "x", "y");

    public static SpriteIndex Load(string[] originalFiles)
    {
        var index = new SpriteIndex();
        void Add((string, long) key, float[] values)
        {
            if (!index.originals.TryAdd(key, values) && index.originals[key] is { } previous && !previous.AsSpan().SequenceEqual(values)) index.originals[key] = null;
        }
        Span<byte> prefix = stackalloc byte[12];
        foreach (string path in originalFiles)
        {
            using var stream = File.OpenRead(path);
            if (stream.ReadAtLeast(prefix, prefix.Length, false) != prefix.Length) continue;
            bool bundle = prefix.StartsWith("UnityFS\0"u8);
            if (!bundle && BinaryPrimitives.ReadInt32BigEndian(prefix[8..]) != 22) continue;
            stream.Position = 0;
            if (bundle) SpriteBundle.Read(stream, Add); else SpriteBinary.Read(new(stream), Add);
        }
        return index;
    }

    private static bool Standalone(string yaml)
    {
        var header = Header.Match(yaml);
        return header.Success && header.Groups["type"].Value == "213" && !header.NextMatch().Success;
    }
    private static double[] Values(Match match) => match.Groups["v"].Captures.Select(c => double.Parse(c.Value, CultureInfo.InvariantCulture)).ToArray();
    private static bool Collapsed(string head, string tail)
    {
        if (!uint.TryParse(Settings.Match(tail).Groups[1].Value, out uint flags) || (flags & 64) == 0) return false;
        var rect = Values(Bounds.Match(head));
        var texture = Values(Texture.Match(tail));
        var offset = Values(Trim.Match(tail));
        return rect.Length == 4 && texture.Length == 4 && offset.Length == 2 &&
            offset.All(v => Math.Abs(v) <= .01) && rect.Zip(texture).All(p => Math.Abs(p.First - p.Second) <= .01);
    }

    public string Repair(string yaml)
    {
        var changes = new List<(int Start, int Length, string Value)>();
        if (!Standalone(yaml)) return yaml;
        var render = Render.Match(yaml);
        if (!render.Success) return yaml;
        int split = render.Index;
        string head = yaml[..split], tail = yaml[split..];
        if (!Collapsed(head, tail)) return yaml;
        var key = Key.Match(head);
        if (!key.Success || !long.TryParse(key.Groups[2].Value, CultureInfo.InvariantCulture, out long id) || !originals.TryGetValue((key.Groups[1].Value.ToLowerInvariant(), id), out var values) || values == null) return yaml;
        var fields = new[] { Bounds.Match(head), Offset.Match(head), Border.Match(head), Pivot.Match(head), Trim.Match(tail) };
        if (fields.Any(f => !f.Success)) return yaml;
        if (fields.SelectMany(Values).Skip(2).Select(v => (float)v).SequenceEqual(values.Skip(2))) return yaml;
        bool sameSize = Values(fields[0]).Skip(2).Select(v => (float)v).SequenceEqual(values.Skip(2).Take(2));
        int i = sameSize ? 4 : 0;
        foreach (var field in fields.Skip(sameSize ? 1 : 0))
            foreach (Capture capture in field.Groups["v"].Captures)
                changes.Add(((field == fields[^1] ? split : 0) + capture.Index, capture.Length, values[i++].ToString("R", CultureInfo.InvariantCulture)));
        var result = new System.Text.StringBuilder(yaml);
        foreach (var edit in changes.OrderByDescending(e => e.Start)) result.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Value);
        return result.ToString();
    }
}
