using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using BladeEditor.Projects;

namespace BladeEditor;

internal sealed partial class ProjectManagerWindow
{
    private enum Glyph { Logo, Landscape, Library, Star, Favorite, Folder, File, Edit, Search, Plus, Down, More, Open, Close, Check, Remove, Cube }
    private readonly Dictionary<(Glyph, uint), (ulong Id, VirtualTextureImageSource Image)> _art = [];
    private ulong _imageId;

    private void Icon(Glyph glyph, float x, float y, float size, uint color = Ink)
    {
        if (!_art.TryGetValue((glyph, color), out var cached))
        {
            var image = glyph switch
            {
                Glyph.Logo => AssetImages.Decode(Path.Combine(AppContext.BaseDirectory, "Resources", "BladeEditor.png"), 128, 128 * 128 * 4, false),
                Glyph.Landscape => Rasterize(480, DrawTerrain),
                _ => Rasterize(72, g => DrawGlyph(g, glyph, Color.FromArgb((int)color)))
            };
            _art[(glyph, color)] = cached = (++_imageId, image);
        }
        _window.PaintImage(cached.Id, x, y, size, size, cached.Image);
    }

    // Render the vectors once at high resolution. The native compositor takes straight-alpha RGBA.
    private static VirtualTextureImageSource Rasterize(int side, Action<Graphics> draw)
    {
        using var bitmap = new Bitmap(side, side, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.ScaleTransform(side / 24f, side / 24f);
            draw(g);
        }
        var bytes = new byte[side * side * 4];
        var data = bitmap.LockBits(new Rectangle(0, 0, side, side), ImageLockMode.ReadOnly, bitmap.PixelFormat);
        try { Marshal.Copy(data.Scan0, bytes, 0, bytes.Length); }
        finally { bitmap.UnlockBits(data); }
        for (int i = 0; i < bytes.Length; i += 4) (bytes[i], bytes[i + 2]) = (bytes[i + 2], bytes[i]);
        return new(side, side, bytes);
    }

    private static void DrawGlyph(Graphics g, Glyph shape, Color color)
    {
        using var pen = new Pen(color, 1.8f) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var fill = new SolidBrush(color);
        void Line(params PointF[] points) => g.DrawLines(pen, points);
        switch (shape)
        {
            case Glyph.Library:
                foreach (int x in new[] { 3, 14 })
                    foreach (int y in new[] { 3, 14 }) g.DrawRectangle(pen, x, y, 7, 7);
                break;
            case Glyph.Favorite:
            case Glyph.Star:
                var star = Enumerable.Range(0, 10).Select(i =>
                {
                    float a = i * MathF.PI / 5, r = i % 2 == 0 ? 10 : 5.25f;
                    return new PointF(12 + r * MathF.Sin(a), 12.4f - r * MathF.Cos(a));
                }).ToArray();
                if (shape == Glyph.Favorite) g.FillPolygon(fill, star);
                g.DrawPolygon(pen, star);
                break;
            case Glyph.Folder:
                Line(new(2, 6), new(3, 5), new(9, 5), new(11.5f, 8), new(21, 8), new(22, 9),
                    new(22, 18), new(21, 19), new(3, 19), new(2, 18), new(2, 6));
                break;
            case Glyph.File:
                Line(new(5, 3), new(14, 3), new(19, 8), new(19, 21), new(5, 21), new(5, 3));
                Line(new(14, 3), new(14, 8), new(19, 8));
                g.DrawLine(pen, 9, 13, 15, 13);
                g.DrawLine(pen, 9, 17, 13, 17);
                break;
            case Glyph.Edit:
                Line(new(3, 21), new(4, 16), new(17, 3), new(21, 7), new(8, 20), new(3, 21));
                g.DrawLine(pen, 14, 6, 18, 10);
                break;
            case Glyph.Search:
                g.DrawEllipse(pen, 3, 3, 13.5f, 13.5f);
                g.DrawLine(pen, 15, 15, 21, 21);
                break;
            case Glyph.Plus:
                g.DrawLine(pen, 12, 4, 12, 20);
                g.DrawLine(pen, 4, 12, 20, 12);
                break;
            case Glyph.Down: Line(new(5, 9), new(12, 16), new(19, 9)); break;
            case Glyph.More:
                foreach (int x in new[] { 5, 12, 19 }) g.FillEllipse(fill, x - 1.65f, 10.35f, 3.3f, 3.3f);
                break;
            case Glyph.Open:
                g.DrawLine(pen, 3, 12, 21, 12);
                Line(new(14, 5), new(21, 12), new(14, 19));
                break;
            case Glyph.Close:
                g.DrawLine(pen, 6, 6, 18, 18);
                g.DrawLine(pen, 18, 6, 6, 18);
                break;
            case Glyph.Check: Line(new(4, 12), new(10, 18), new(20, 6)); break;
            case Glyph.Remove:
                g.DrawEllipse(pen, 3, 3, 18, 18);
                g.DrawLine(pen, 8, 12, 16, 12);
                break;
            case Glyph.Cube:
                g.FillPolygon(fill, new PointF[] { new(12, 1), new(22, 6.5f), new(12, 12), new(2, 6.5f) });
                fill.Color = Color.FromArgb(184, color);
                g.FillPolygon(fill, new PointF[] { new(2, 8), new(11.3f, 13.2f), new(11.3f, 23), new(2, 17.8f) });
                fill.Color = Color.FromArgb(112, color);
                g.FillPolygon(fill, new PointF[] { new(22, 8), new(12.7f, 13.2f), new(12.7f, 23), new(22, 17.8f) });
                break;
        }
    }

    // A quiet wireframe landscape for the library rail, built from successive depth slices.
    private static void DrawTerrain(Graphics g)
    {
        g.ResetTransform();
        const int size = 480;
        using var sky = new LinearGradientBrush(new Point(0, 0), new Point(0, 420),
            Color.FromArgb(0, 38, 115, 234), Color.FromArgb(175, 29, 91, 209));
        g.FillRectangle(sky, 0, 0, size, 420);
        var random = new Random(16);
        using var dot = new SolidBrush(Color.White);
        for (int i = 0; i < 86; i++)
        {
            dot.Color = Color.FromArgb(random.Next(30, 156), 158, 206, 255);
            int r = random.Next(1, 4);
            g.FillEllipse(dot, random.Next(size), random.Next(45, 265), r, r);
        }
        using var moon = new LinearGradientBrush(new Point(0, 118), new Point(0, 240),
            Color.FromArgb(224, 151, 226, 255), Color.FromArgb(0, 72, 134, 246));
        g.FillEllipse(moon, 280, 118, 116, 116);
        using var face = new SolidBrush(Color.Black);
        using var edge = new Pen(Color.White, 1.25f);
        var previous = new PointF[31];
        var line = new PointF[31];
        for (int row = 0; row < 33; row++)
        {
            for (int i = 0; i < line.Length; i++)
            {
                float x = i * 18 - 30 + row % 2 * 9;
                float t = x / size;
                float y = 250 + row * 8 + 40 * MathF.Sin(7 * t - .23f * row) + 14 * MathF.Sin(15 * t + row * .17f)
                    - 103 * MathF.Exp(-MathF.Pow((t - .28f - row * .005f) * 6, 2) - row * .065f)
                    + random.Next(-6, 7);
                line[i] = new(x, y);
            }
            face.Color = Color.FromArgb(16, 29 + Math.Max(0, 26 - row), 54 + Math.Max(0, 63 - 3 * row));
            g.FillPolygon(face, (PointF[])[.. line, new(size + 30, size + 80), new(-30, size + 80)]);
            edge.Color = Color.FromArgb(Math.Max(10, 186 - row * 6), 74, 166, 255);
            g.DrawLines(edge, line);
            edge.Color = Color.FromArgb(Math.Max(0, 86 - row * 3), 72, 148, 255);
            if (row > 0)
                for (int i = 1; i < line.Length - 1; ++i)
                {
                    g.DrawLine(edge, previous[i], line[i]);
                    g.DrawLine(edge, previous[i], line[i + (row % 2 == 0 ? 1 : -1)]);
                }
            (line, previous) = (previous, line);
        }
        Color rail = Color.FromArgb(unchecked((int)Rail));
        using var fade = new LinearGradientBrush(new Point(0, 288), new Point(0, size),
            Color.FromArgb(0, rail), rail);
        g.FillRectangle(fade, 0, 288, size, size - 288);
    }
}
