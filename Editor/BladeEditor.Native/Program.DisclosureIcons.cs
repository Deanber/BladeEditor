namespace BladeEditor;

internal sealed partial class Program
{
    private enum ArrowShape { Triangle, Chevron, Play }
    private enum ArrowDirection { Down, Right, Left }
    private readonly record struct ArrowKey(ArrowShape Shape, ArrowDirection Direction, int Pixels, uint Color);
    private readonly HashSet<ArrowKey> _arrows = []; // Distinct shapes observed by the workspace smoke test.

    private void DrawChevron(DockRect slot, bool down, uint color, float size = 9) =>
        DrawArrow(slot, ArrowShape.Chevron, down ? ArrowDirection.Down : ArrowDirection.Right, size, color);

    private void DrawDisclosureTriangle(DockRect slot, bool down, uint color) =>
        DrawArrow(slot, ArrowShape.Triangle, down ? ArrowDirection.Down : ArrowDirection.Right, 9, color);

    private void BackButton(float x, float y, float width, string text, Action click)
    {
        if (!ClipRow(x, y, ref width, 26)) return;
        Button(x, y, width, "", click);
        DrawArrow(new(x + 3, y, 16, 26), ArrowShape.Chevron, ArrowDirection.Left, 9, Ink);
        Text(x + 22, y, width - 26, 26, text, Ink, EditorUI.Theme.Font);
    }

    private void DrawArrow(DockRect slot, ArrowShape shape, ArrowDirection direction, float size, uint color)
    {
        // The window applies UI scaling and the compositor applies monitor DPI.
        // Snap once in their combined physical space, with exactly one texel per pixel.
        float scale = _bounds.Scale;
        int pixels = (int)MathF.Round(Math.Min(size, Math.Min(slot.W, slot.H)) * scale);
        if (pixels < 3) return;
        _arrows.Add(new(shape, direction, pixels, color));
        int depth = (int)MathF.Round(pixels * (shape switch
        {
            ArrowShape.Chevron => .66f, ArrowShape.Play => .8f, _ => .56f
        }));
        bool down = direction == ArrowDirection.Down;
        int width = down ? pixels : depth, height = down ? depth : pixels;
        float x = MathF.Round((slot.X + slot.W / 2) * scale - width / 2f);
        float y = MathF.Round((slot.Y + slot.H / 2) * scale - height / 2f);
        // Shape2D values in RenderCore/Drawing/DrawList2D.h.
        int kind = shape != ArrowShape.Chevron ? (down ? 2 : 3) :
            down ? 4 : direction == ArrowDirection.Right ? 5 : 6;
        _window.PaintArrow(x / scale, y / scale, width / scale, height / scale, color, kind);
    }
}
