using System.Text.RegularExpressions;

namespace Cpp2Cs;

static partial class ManagedSelector
{
    [GeneratedRegex(@"\A[\p{L}\p{N}_-]+(?:\.[\p{L}\p{N}_-]+)*\.(?i:dll)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ImageName();

    [GeneratedRegex(@"\G(?:<>c(?:__DisplayClass\d+_\d+)?|<[\p{L}_][\w]*>(?:d__\d+|b__\d+(?:_\d+)?|g__[\p{L}_][\w]*\|\d+_\d+)" +
        @"|(?<=\+)<<[\p{L}_]\w*>g__[\p{L}_]\w*\|[0-9]+(?:_[0-9]+)?>d)", RegexOptions.CultureInvariant)]
    private static partial Regex GeneratedName();

    public static bool Image(string name) => ImageName().IsMatch(name);

    public static bool Method(string value) => Parse(value, typeOnly: false);
    public static bool Type(string value) => Parse(value, typeOnly: true);

    static bool Parse(string value, bool typeOnly)
    {
        int at = value.IndexOf('!');
        if (at < 1 || !Image(value[..at])) return false;
        at++;
        bool Take(string token)
        {
            if (!value.AsSpan(at).StartsWith(token, StringComparison.Ordinal)) return false;
            at += token.Length;
            return true;
        }
        bool Digits()
        {
            int start = at;
            while (at < value.Length && char.IsAsciiDigit(value[at])) at++;
            return at > start && value[start] != '0';
        }
        bool Name(int depth)
        {
            if (depth > 32 || at == value.Length) return false;
            if (value[at] == '<')
            {
                var generated = GeneratedName().Match(value, at);
                if (!generated.Success) return false;
                at += generated.Length;
            }
            else
            {
                if (!(value[at] == '_' || char.IsLetter(value[at]))) return false;
                at++;
                while (at < value.Length && (value[at] == '_' || char.IsLetterOrDigit(value[at]))) at++;
            }
            int arity = 0;
            if (Take("`"))
            {
                Take("`");
                int start = at;
                if (!Digits() || !int.TryParse(value.AsSpan(start, at - start), out arity)) return false;
            }
            if (!Take("<")) return true;
            int arguments = 0;
            do
            {
                if (!Type(depth + 1)) return false;
                arguments++;
            } while (Take(","));
            return Take(">") && (arity == 0 || arity == arguments);
        }
        bool Qualified(int depth)
        {
            do { if (!Name(depth)) return false; } while (Take(".") || Take("+"));
            return true;
        }
        bool Type(int depth, bool result = false)
        {
            int start = at;
            if (Take("!"))
            {
                Take("!");
                if (!Take("0") && !Digits()) return false;
            }
            else if (!Qualified(depth)) return false;
            if (value.AsSpan(start, at - start).SequenceEqual("System.Void") && !value.AsSpan(at).StartsWith("*")) return result && at == value.Length;
            while (true)
            {
                if (Take("*")) continue;
                if (!Take("[")) break;
                if (!Take("*")) while (Take(",")) { }
                if (!Take("]")) return false;
            }
            if (depth == 0) Take("&");
            return true;
        }
        if (!Qualified(0)) return false;
        if (typeOnly) return at == value.Length;
        if (!Take("::")) return false;
        Take("global::");
        if (!(Take(".ctor") || Take(".cctor") || Qualified(0)) || !Take("(")) return false;
        if (!Take(")"))
        {
            do { if (!Type(0)) return false; } while (Take(","));
            if (!Take(")")) return false;
        }
        return Take("->") && Type(0, result: true) && at == value.Length;
    }
}
