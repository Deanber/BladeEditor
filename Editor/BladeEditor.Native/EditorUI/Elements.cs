using BladeEngine;

namespace BladeEditor.EditorUI;

public enum Direction { Vertical, Horizontal }
public enum LabelStyle { Normal, Heading, Secondary, Error }
public enum ButtonIcon { None, Play, Pause, Stop, Step }

/// <summary>A retained control owned by the Editor UI thread.</summary>
public abstract class Element
{
    private string _text = "";
    private string _tooltip = "";
    private bool _visible = true, _enabled = true;
    private CursorStyle? _cursor;

    public string Text { get => _text; set => Set(ref _text, value ?? ""); }
    public bool Visible { get => _visible; set => Set(ref _visible, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Tooltip { get => _tooltip; set => Set(ref _tooltip, value ?? ""); }
    /// <summary>Cursor for this control and its children. Null inherits from the parent.</summary>
    public CursorStyle? Cursor { get => _cursor; set => Set(ref _cursor, value); }
    public float? Width { get; init; }
    public float? Height { get; init; }
    internal Stack? Parent { get; set; }
    internal bool Mounted { get; set; }
    internal event Action? Invalidated;

    protected void Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Invalidate();
    }

    internal void Invalidate()
    {
        Invalidated?.Invoke();
        Parent?.Invalidate();
    }
}

public sealed class Stack(Direction direction = Direction.Vertical) : Element
{
    private readonly List<Element> _children = [];
    internal IReadOnlyList<Element> Children => _children;
    public Direction Direction { get; } = direction;
    public float Gap { get; init; } = 4;
    public float Padding { get; init; }
    public uint? Background { get; init; }

    public void Add(Element child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (child.Parent != null || child.Mounted) throw new ArgumentException("The control is already attached.", nameof(child));
        for (Stack? ancestor = this; ancestor != null; ancestor = ancestor.Parent)
            if (ReferenceEquals(ancestor, child)) throw new ArgumentException("A control cannot contain itself.", nameof(child));
        _children.Add(child);
        child.Parent = this;
        Invalidate();
    }

    public bool Remove(Element child)
    {
        if (!_children.Remove(child)) return false;
        child.Parent = null;
        Invalidate();
        return true;
    }

    public void Clear()
    {
        foreach (var child in _children) child.Parent = null;
        _children.Clear();
        Invalidate();
    }
}

public sealed class Label : Element
{
    public Label(string text) => Text = text;
    public LabelStyle Style { get; init; }
}

public sealed class Divider : Element;

public sealed class Button : Element
{
    private ButtonIcon _icon;

    public Button(string text, Action clicked)
    {
        ArgumentNullException.ThrowIfNull(clicked);
        Text = text;
        Clicked = clicked;
    }

    internal Action Clicked { get; }
    public ButtonIcon Icon { get => _icon; set => Set(ref _icon, value); }
    internal bool? Disclosure { get; set; }
}

public sealed class Toggle : Element
{
    private bool _value;

    public Toggle(string text, Action<bool> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        Text = text;
        Changed = changed;
    }

    public bool Value { get => _value; set => Set(ref _value, value); }
    internal Action<bool> Changed { get; }
}

public sealed class TextField : Element
{
    private string _value = "";
    private bool _readOnly;

    public TextField(string label, Action<string> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        Text = label;
        Changed = changed;
    }

    public string Value { get => _value; set => Set(ref _value, value ?? ""); }
    public bool ReadOnly { get => _readOnly; set => Set(ref _readOnly, value); }
    internal Action<string> Changed { get; }
}

internal static class Theme
{
    internal const uint Surface = 0xff1e2227, Control = 0xff272d35, Input = 0xff222831;
    internal const uint Ink = 0xffe1e6ee, Secondary = 0xff9caabd, Divider = 0xff39424d;
    internal const uint Hover = 0xff2d3640, Pressed = 0xff284967, Selected = 0xff32597d;
    internal const uint Focus = 0xff74a8d6, Disabled = 0xff778393, Error = 0xffff9785;
    internal const uint Menu = 0xff232931, Splitter = 0xff161a20;
    internal const uint TabStrip = 0xff252a30, TabSelected = 0xff323a42, TabAccent = 0xff64c5ae;
    // Typography is in points. Control geometry stays in 96-DPI logical units.
    internal const float Font = 10.0f, Body = 11.5f, Heading = 12.3f, Title = 13.8f;
    internal const float ControlHeight = 24;
}
