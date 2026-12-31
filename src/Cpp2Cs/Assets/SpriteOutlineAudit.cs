using System.Globalization;
using System.Text.RegularExpressions;

namespace Cpp2Cs.Assets;

sealed partial class UnityAssetAudit
{
    readonly record struct Point(double X, double Y);

    static readonly Regex SpriteRect = new(
        @"(?m)^ +rect:\s*\{?\s*(?:serializedVersion:\s*\d+[,\s]+)?x:\s*([^,}\s]+)[,\s]+y:\s*([^,}\s]+)[,\s]+width:\s*([^,}\s]+)[,\s]+height:\s*([^,}\s]+)");
    static readonly Regex OutlinePoint = new(@"^ *- +(- +)?\{ *x: *([^,]+), *y: *([^}]+)\} *$");

    internal static void CheckSpriteOutlines(string path, string importer, Action<string, string, string> finding)
    {
        if (!importer.Contains("outline:") || Scalar(Field(importer, "spriteMeshType")) == "0") return;
        string mode = Scalar(Field(importer, "spriteMode"));
        string alpha = Scalar(Field(importer, "alphaSource"));
        if (Scalar(Field(importer, "textureType")) is not ("" or "8") || alpha == "2" ||
            mode is "0" or "3" || Blocks(importer, "spriteSheet").FirstOrDefault() is not { } sheet)
            return;

        string png = path[..^5];
        if (!ImageCodecs.TryReadPngBitDepth(png, out int width, out int height, out byte depth, out byte color) ||
            width > ImageCodecs.MaxDimension || height > ImageCodecs.MaxDimension) return;
        var visibility = new Lazy<byte[]?>(() =>
        {
            try { return ImageCodecs.ReadPngVisibility(png, width, height, depth, color); }
            catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException) { return null; }
        });

        if (mode != "2")
            foreach (var (start, body) in Sections(sheet, "outline"))
                if (sheet.AsSpan(start).StartsWith("    outline:"))
                    Check(Path.GetFileNameWithoutExtension(png), body, 0, 0, width, height);

        if (mode == "1") return;
        foreach (string sprites in Blocks(sheet, "sprites"))
        foreach (string sprite in ListItems(sprites))
        {
            if (Blocks(sprite, "outline").FirstOrDefault() is not { } body) continue;
            var rect = SpriteRect.Match(sprite);
            if (!rect.Success || !Coordinate(1, out int x) || !Coordinate(2, out int y) ||
                !Coordinate(3, out int w) || !Coordinate(4, out int h)) continue;
            Check(Scalar(Field(sprite, "name")), body, x, y, w, h);

            bool Coordinate(int i, out int value) =>
                int.TryParse(rect.Groups[i].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        void Check(string name, string body, int x, int y, int w, int h)
        {
            if (w <= 0 || h <= 0 || x < 0 || y < 0 || x > width - w || y > height - h) return;
            List<List<Point>> polygons = [];
            foreach (var line in body.AsSpan().EnumerateLines())
            {
                if (line.IsWhiteSpace()) continue;
                var point = OutlinePoint.Match(line.ToString());
                if (!point.Success || !Number(2, out double px) || !Number(3, out double py)) return;
                if (point.Groups[1].Success) polygons.Add([]);
                if (polygons.Count == 0) return;
                // TextureImporter outlines are relative to the rect center, not the sprite pivot.
                polygons[^1].Add(new(px + w * .5, py + h * .5));

                bool Number(int i, out double value) =>
                    double.TryParse(point.Groups[i].ValueSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
                    double.IsFinite(value);
            }
            if (polygons.Count == 0 || polygons.Any(p => p.Count < 3)) return;

            byte[] covered = new byte[w];
            List<double> crossings = [];
            for (int row = 0; row < h; row++)
            {
                Array.Clear(covered);
                foreach (var polygon in polygons) CoverRow(polygon, row + .5, covered, crossings);
                int gap = covered.AsSpan().IndexOf((byte)0);
                if (gap < 0) continue;
                var mask = alpha == "0" ? null : visibility.Value;
                if (alpha != "0" && mask == null) return;
                int offset = (y + row) * width + x;
                for (int col = gap; col < w; col++)
                {
                    int pixel = offset + col;
                    if (covered[col] != 0 || mask != null && (mask[pixel / 8] & (1 << (pixel % 8))) == 0) continue;
                    finding(path, "SPRITE_OUTLINE_CLIPPED",
                        $"HIGH: Sprite {name} outline excludes visible pixel ({x + col}, {y + row}) from the bottom left.");
                    return;
                }
            }
        }
    }

    static void CoverRow(List<Point> polygon, double y, byte[] covered, List<double> crossings)
    {
        crossings.Clear();
        Point a = polygon[^1];
        foreach (Point b in polygon)
        {
            if ((a.Y > y) != (b.Y > y))
                crossings.Add(a.X + (b.X - a.X) * ((y - a.Y) / (b.Y - a.Y)));
            // Half-open crossings omit horizontal edges and local maxima. Their centers still count.
            if (a.Y == y && b.Y == y) Fill(Math.Min(a.X, b.X), Math.Max(a.X, b.X));
            else if (b.Y == y) Fill(b.X, b.X);
            a = b;
        }
        crossings.Sort();
        for (int i = 1; i < crossings.Count; i += 2) Fill(crossings[i - 1], crossings[i]);

        void Fill(double left, double right)
        {
            const double tolerance = 1e-6;
            int start = (int)Math.Clamp(Math.Ceiling(left - .5 - tolerance), 0, covered.Length);
            int end = (int)Math.Clamp(Math.Floor(right + .5 + tolerance), 0, covered.Length);
            if (end > start) covered.AsSpan(start, end - start).Fill(1);
        }
    }
}
