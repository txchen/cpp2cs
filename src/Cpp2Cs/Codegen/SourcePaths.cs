namespace Cpp2Cs;

static class SourcePaths
{
    public static string Escape(string name)
    {
        if (name.Length == 0) throw new InvalidDataException("Empty file name.");
        string text = string.Concat(name.Select((c, i) => c < 32 || "%~<>:\"/\\|?*".Contains(c) || i == name.Length - 1 && c is '.' or ' ' ? "%" + ((int)c).ToString("X4") : c.ToString()));
        string device = text.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        bool reserved = device is "CON" or "PRN" or "AUX" or "NUL" || device.Length == 4 && device[3] is >= '1' and <= '9' && device[..3] is "LPT" or "COM";
        return reserved ? "%" + ((int)text[0]).ToString("X4") + text[1..] : text;
    }
}
