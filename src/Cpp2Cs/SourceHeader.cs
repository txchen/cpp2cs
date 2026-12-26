using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Cpp2Cs;

sealed record SourceHeader(string Origin, string Method, string Version, string[] Extra)
{
    const string Prefix = "// cpp2cs:";
    public static readonly string ToolVersion = typeof(Program).Assembly.GetName().Version!.ToString(3);

    public static string Format(string origin, string method) =>
        $"{Prefix} {origin.ReplaceLineEndings(" ").Replace('|', '_').Replace('\t', ' ')} | method={method} | tool={ToolVersion}";

    public static SourceHeader? Parse(string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal) || line.Contains('\t')) return null;
        var parts = line[Prefix.Length..].Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length < 3 || parts[0].Length == 0) return null;
        string? method = null, version = null;
        List<string> extra = [];
        foreach (string field in parts.Skip(1))
        {
            int split = field.IndexOf('=');
            if (split <= 0) return null;
            string key = field[..split].Trim(), value = field[(split + 1)..].Trim();
            if (key.Any(char.IsWhiteSpace) || value.Length == 0) return null;
            switch (key)
            {
                case "method":
                    if (method != null || value == "missing" || value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.'))) return null;
                    method = value;
                    break;
                case "tool":
                    if (version != null || value.Any(char.IsWhiteSpace)) return null;
                    version = value;
                    break;
                default: extra.Add(field); break;
            }
        }
        return method == null || version == null ? null : new(parts[0], method, version, [.. extra]);
    }

    public static (string Symbol, string Method, string Evidence, string Reference)? ParseMethod(string text)
    {
        string[] parts = text.Split('|', StringSplitOptions.TrimEntries);
        if (parts.Length is not (3 or 4) || parts[0].Length == 0 ||
            !parts[1].StartsWith("method=", StringComparison.Ordinal) ||
            !parts[2].StartsWith("evidence=", StringComparison.Ordinal) ||
            parts.Length == 4 && (!parts[3].StartsWith("ref=", StringComparison.Ordinal) || parts[3].Length == 4)) return null;
        string method = parts[1][7..], evidence = parts[2][9..];
        if (method is not ("hand-slice" or "hand-shim" or "hand-stub" or "model" or "lift-t0" or "lift-t1") ||
            evidence is not ("slice" or "rva" or "native" or "data" or "oracle" or "spec")) return null;
        return (parts[0], method, evidence, parts.Length == 4 ? parts[3][4..] : "");
    }

    public static string WithoutHeader(string source)
    {
        int end = source.IndexOf('\n');
        return end >= 0 && Parse(source[..end].TrimEnd('\r')) != null ? source[(end + 1)..] : source;
    }

    public static SyntaxTree Stamp(SyntaxTree tree, string image, uint token, string method)
    {
        var text = tree.GetText();
        string header = Format($"{image}!0x{token:X8}", method);
        string eol = text.Lines[0].EndIncludingLineBreak - text.Lines[0].End == 2 ? "\r\n" : "\n";
        // A user can insert a using directive or a region before the generated header.
        var root = tree.GetCompilationUnitRoot();
        int start = root.Members.FirstOrDefault()?.SpanStart ?? text.Length;
        foreach (var trivia in root.DescendantTrivia(new TextSpan(0, start)))
        {
            if (!trivia.IsKind(SyntaxKind.SingleLineCommentTrivia) || Parse(trivia.ToString()) is not { } prior) continue;
            var line = text.Lines.GetLineFromPosition(trivia.SpanStart);
            if (line.Start != trivia.SpanStart) continue;
            if (prior.Method.StartsWith("hand-", StringComparison.Ordinal)) header = trivia.ToString();
            else foreach (string field in prior.Extra) header += " | " + field;
            if (line.Start == 0 && header == trivia.ToString()) return tree;
            text = text.WithChanges(new TextChange(line.SpanIncludingLineBreak, ""));
            break;
        }
        return tree.WithChangedText(text.WithChanges(new TextChange(new TextSpan(0, 0), header + eol)));
    }
}
