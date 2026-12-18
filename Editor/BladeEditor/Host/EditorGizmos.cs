using System.Collections.ObjectModel;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using BladeEditor.Extensibility;

namespace BladeEditor;

[Flags]
public enum GizmoType
{
    Pickable = 1,
    NotInSelectionHierarchy = 2,
    Selected = 4,
    Active = 8,
    InSelectionHierarchy = 16,
    NonSelected = 32
}

[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class DrawGizmoAttribute(GizmoType gizmoType, Type? drawnType = null) : Attribute
{
    public GizmoType GizmoType { get; } = gizmoType;
    public Type? DrawnType { get; } = drawnType;
}

/// <summary>Local endpoints after the drawer's Matrix; the scene applies the component transform in double precision.</summary>
public readonly record struct EditorGizmoLine(Vector3 From, Vector3 To, uint Color, float WidthPixels, bool DepthTest, bool UseTransformScale);

/// <summary>Reusable CPU command buffer. Widths are logical pixels; color is RGBA and commands pack it as ABGR.</summary>
public sealed class EditorGizmoContext
{
    private readonly List<EditorGizmoLine> _lines = [];
    private readonly ReadOnlyCollection<EditorGizmoLine> _view;
    private readonly int _maxLines;
    private int _budgetStart, _drawing;
    private Matrix4x4 _matrix = Matrix4x4.Identity;
    private Vector4 _color = Vector4.One;
    private float _width = 1.5f;
    public IReadOnlyList<EditorGizmoLine> Lines => _view;
    public bool IsSelected { get; private set; }
    public bool IsInSelectionHierarchy { get; private set; }
    public bool IsActive { get; private set; }
    public int GameViewportWidth { get; private set; }
    public int GameViewportHeight { get; private set; }
    public bool DepthTest { get; set; } = true;
    public bool UseTransformScale { get; set; } = true;
    public float WidthPixels
    {
        get => _width;
        set { if (!float.IsFinite(value) || value <= 0) throw new ArgumentOutOfRangeException(nameof(value)); _width = value; }
    }
    public Vector4 Color
    {
        get => _color;
        set
        {
            if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z) || !float.IsFinite(value.W) ||
                Vector4.Min(value, Vector4.Zero) != Vector4.Zero || Vector4.Max(value, Vector4.One) != Vector4.One)
                throw new ArgumentOutOfRangeException(nameof(value), "Gizmo colors must contain finite RGBA values in [0, 1].");
            _color = value;
        }
    }
    public uint PackedColor
    {
        get => Pack(_color);
        set => _color = new Vector4(value & 255, value >> 8 & 255, value >> 16 & 255, value >> 24 & 255) / 255f;
    }
    public Matrix4x4 Matrix
    {
        get => _matrix;
        set
        {
            if (!Finite(value)) throw new ArgumentException("Gizmo matrices must be finite.", nameof(value));
            _matrix = value;
        }
    }
    public EditorGizmoContext(bool isSelected = false, int maxLines = 8192)
    {
        if (maxLines <= 0) throw new ArgumentOutOfRangeException(nameof(maxLines));
        _maxLines = maxLines; _view = _lines.AsReadOnly(); Reset(isSelected);
    }
    public void Reset(bool isSelected, int gameViewportWidth = 1920, int gameViewportHeight = 1080,
        bool isInSelectionHierarchy = false, bool isActive = false)
    {
        if (_drawing != 0) throw new InvalidOperationException("A drawer cannot reset the scene's command buffer.");
        if (gameViewportWidth <= 0 || gameViewportHeight <= 0) throw new ArgumentOutOfRangeException(nameof(gameViewportWidth));
        _lines.Clear(); _budgetStart = 0; IsSelected = isSelected; IsInSelectionHierarchy = isSelected || isInSelectionHierarchy; IsActive = isActive;
        GameViewportWidth = gameViewportWidth; GameViewportHeight = gameViewportHeight;
        _color = Vector4.One; _matrix = Matrix4x4.Identity; _width = 1.5f; DepthTest = true; UseTransformScale = true;
    }
    public void DrawLine(Vector3 from, Vector3 to)
    {
        ValidatePoint(from); ValidatePoint(to);
        from = Vector3.Transform(from, _matrix); to = Vector3.Transform(to, _matrix);
        ValidatePoint(from); ValidatePoint(to);
        if (from == to) return;
        Budget(1); _lines.Add(new(from, to, Pack(_color), _width, DepthTest, UseTransformScale));
    }
    public void DrawRay(Vector3 origin, Vector3 direction) { ValidatePoint(direction); DrawLine(origin, origin + direction); }
    public void DrawWireCube(Vector3 center, Vector3 size)
    {
        ValidatePoint(center); ValidatePoint(size); Budget(12);
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < 8; ++i) corners[i] = center + new Vector3((i & 1) == 0 ? -size.X : size.X,
            (i & 2) == 0 ? -size.Y : size.Y, (i & 4) == 0 ? -size.Z : size.Z) * .5f;
        for (int i = 0; i < 8; ++i) for (int bit = 1; bit <= 4; bit <<= 1) if ((i & bit) == 0) DrawLine(corners[i], corners[i | bit]);
    }
    public void DrawCircle(Vector3 center, Vector3 normal, float radius, int segments = 32)
    {
        ValidatePoint(center); ValidatePoint(normal); ValidateRadius(radius);
        if (segments < 3 || segments > 512) throw new ArgumentOutOfRangeException(nameof(segments));
        float length = normal.Length(); if (!float.IsFinite(length) || length <= 1e-10f) throw new ArgumentException("A circle needs a nonzero normal.", nameof(normal));
        normal /= length; Budget(segments);
        Vector3 x = Vector3.Normalize(Vector3.Cross(normal, MathF.Abs(normal.Y) < .9f ? Vector3.UnitY : Vector3.UnitX));
        Vector3 y = Vector3.Cross(normal, x), previous = center + x * radius;
        for (int i = 1; i <= segments; ++i)
        {
            float angle = MathF.Tau * i / segments;
            Vector3 next = center + (MathF.Cos(angle) * x + MathF.Sin(angle) * y) * radius;
            DrawLine(previous, next); previous = next;
        }
    }
    public void DrawWireSphere(Vector3 center, float radius, int segments = 32)
    {
        if (segments < 3 || segments > 512) throw new ArgumentOutOfRangeException(nameof(segments)); Budget(segments * 3);
        DrawCircle(center, Vector3.UnitX, radius, segments); DrawCircle(center, Vector3.UnitY, radius, segments); DrawCircle(center, Vector3.UnitZ, radius, segments);
    }
    /// <summary>Perspective frustum looking along local +Z. Distances and center use component-local units.</summary>
    public void DrawFrustum(Vector3 center, float fieldOfView, float maxRange, float minRange, float aspect)
    {
        ValidatePoint(center);
        if (!float.IsFinite(fieldOfView) || fieldOfView <= 0 || fieldOfView >= 180 || !float.IsFinite(aspect) || aspect <= 0 ||
            !float.IsFinite(minRange) || minRange < 0 || !float.IsFinite(maxRange) || maxRange <= minRange)
            throw new ArgumentOutOfRangeException(nameof(fieldOfView), "Frustum angles, aspect and near/far distances must form a finite perspective frustum.");
        Budget(12); float tangent = MathF.Tan(fieldOfView * MathF.PI / 360f);
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < 8; ++i)
        {
            float distance = i < 4 ? minRange : maxRange, halfHeight = tangent * distance;
            corners[i] = center + new Vector3((i & 1) == 0 ? -halfHeight * aspect : halfHeight * aspect,
                (i & 2) == 0 ? -halfHeight : halfHeight, distance);
        }
        for (int face = 0; face < 8; face += 4)
        { DrawLine(corners[face], corners[face + 1]); DrawLine(corners[face + 1], corners[face + 3]); DrawLine(corners[face + 3], corners[face + 2]); DrawLine(corners[face + 2], corners[face]); }
        for (int i = 0; i < 4; ++i) DrawLine(corners[i], corners[i + 4]);
    }
    public GizmoType SelectionFlags => (IsSelected ? GizmoType.Selected : GizmoType.NonSelected) |
        (IsInSelectionHierarchy ? GizmoType.InSelectionHierarchy : GizmoType.NotInSelectionHierarchy) | (IsActive ? GizmoType.Active : 0);
    private void Budget(int count) { if (count > _maxLines - (_lines.Count - _budgetStart)) throw new InvalidOperationException($"Gizmo drawer exceeded its {_maxLines}-line budget."); }
    private static void ValidateRadius(float radius) { if (!float.IsFinite(radius) || radius < 0) throw new ArgumentOutOfRangeException(nameof(radius)); }
    private static void ValidatePoint(Vector3 value) { if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z)) throw new ArgumentException("Gizmo endpoints must be finite."); }
    private static uint Pack(Vector4 value) => (uint)MathF.Round(value.X * 255) | (uint)MathF.Round(value.Y * 255) << 8 | (uint)MathF.Round(value.Z * 255) << 16 | (uint)MathF.Round(value.W * 255) << 24;
    private static bool Finite(Matrix4x4 m) => float.IsFinite(m.M11) && float.IsFinite(m.M12) && float.IsFinite(m.M13) && float.IsFinite(m.M14) &&
        float.IsFinite(m.M21) && float.IsFinite(m.M22) && float.IsFinite(m.M23) && float.IsFinite(m.M24) && float.IsFinite(m.M31) && float.IsFinite(m.M32) &&
        float.IsFinite(m.M33) && float.IsFinite(m.M34) && float.IsFinite(m.M41) && float.IsFinite(m.M42) && float.IsFinite(m.M43) && float.IsFinite(m.M44);
    internal readonly record struct State(Matrix4x4 Matrix, Vector4 Color, float Width, bool Depth, bool Scale, int Count, int BudgetStart);
    internal State Begin()
    {
        var state = new State(_matrix, _color, _width, DepthTest, UseTransformScale, _lines.Count, _budgetStart);
        ++_drawing; _budgetStart = _lines.Count; return state;
    }
    internal void End(State state, bool success)
    {
        if (!success) _lines.RemoveRange(state.Count, _lines.Count - state.Count);
        _matrix = state.Matrix; _color = state.Color; _width = state.Width; DepthTest = state.Depth; UseTransformScale = state.Scale;
        _budgetStart = state.BudgetStart; --_drawing;
    }
}

/// <summary>A compiled callback; release makes even old cached layer snapshots safe after script unload.</summary>
public sealed class EditorGizmoDrawer
{
    private Action<object, EditorGizmoContext>? _callback;
    private IEditorHost? _host;
    private Type? _type;
    private object? _identity;
    public Type? ComponentType => _type;
    public GizmoType GizmoType { get; }
    internal EditorGizmoDrawer(Type type, Action<object, EditorGizmoContext> callback, GizmoType flags, object identity)
    {
        ArgumentNullException.ThrowIfNull(callback); ValidateFlags(flags);
        if ((identity is Delegate original ? original.Method : identity as MethodInfo ?? callback.Method).IsDefined(typeof(AsyncStateMachineAttribute), false))
            throw new NotSupportedException("Gizmo drawers must finish synchronously.");
        _type = type; _callback = callback; GizmoType = flags; _identity = identity; _host = EditorContext.CurrentHost;
    }
    internal static void ValidateFlags(GizmoType flags)
    {
        if ((flags & GizmoType.Pickable) != 0) throw new NotSupportedException("Pickable wire gizmos are not supported; component icons have a separate picking path.");
        const GizmoType allowed = GizmoType.Selected | GizmoType.NonSelected | GizmoType.Active | GizmoType.InSelectionHierarchy | GizmoType.NotInSelectionHierarchy;
        if ((flags & ~allowed) != 0) throw new ArgumentOutOfRangeException(nameof(flags));
    }
    internal bool SameRegistration(EditorGizmoDrawer other) => Equals(_identity, other._identity);
    internal void Release() { _callback = null; _host = null; _type = null; _identity = null; }
    public bool TryDraw(object component, EditorGizmoContext context, out Exception? error)
    {
        ArgumentNullException.ThrowIfNull(context); error = null;
        if (_callback is not { } callback || (GizmoType & context.SelectionFlags) == 0) return false;
        var state = context.Begin(); bool success = false;
        try
        {
            ArgumentNullException.ThrowIfNull(component);
            using var host = _host == null || ReferenceEquals(EditorContext.CurrentHost, _host) ? null : EditorContext.Use(_host);
            using var current = Gizmos.Use(context);
            callback(component, context); success = true; return true;
        }
        catch (Exception failure) { error = failure; return false; }
        finally { context.End(state, success); }
    }
}

/// <summary>Unity-style static drawing facade, available only during a synchronous registered drawer.</summary>
public static class Gizmos
{
    [ThreadStatic] private static EditorGizmoContext? _current;
    private static EditorGizmoContext Current => _current ?? throw new InvalidOperationException("Gizmos commands require an active Editor gizmo drawer.");
    public static Vector4 color { get => Current.Color; set => Current.Color = value; }
    public static Matrix4x4 matrix { get => Current.Matrix; set => Current.Matrix = value; }
    public static float widthPixels { get => Current.WidthPixels; set => Current.WidthPixels = value; }
    public static bool depthTest { get => Current.DepthTest; set => Current.DepthTest = value; }
    public static bool useTransformScale { get => Current.UseTransformScale; set => Current.UseTransformScale = value; }
    public static void DrawLine(Vector3 from, Vector3 to) => Current.DrawLine(from, to);
    public static void DrawRay(Vector3 origin, Vector3 direction) => Current.DrawRay(origin, direction);
    public static void DrawWireCube(Vector3 center, Vector3 size) => Current.DrawWireCube(center, size);
    public static void DrawWireSphere(Vector3 center, float radius) => Current.DrawWireSphere(center, radius);
    public static void DrawCircle(Vector3 center, Vector3 normal, float radius, int segments = 32) => Current.DrawCircle(center, normal, radius, segments);
    public static void DrawFrustum(Vector3 center, float fieldOfView, float maxRange, float minRange, float aspect) => Current.DrawFrustum(center, fieldOfView, maxRange, minRange, aspect);
    internal static Scope Use(EditorGizmoContext context) { var previous = _current; _current = context; return new Scope(previous); }
    internal readonly struct Scope(EditorGizmoContext? previous) : IDisposable
    { public void Dispose() { _current = previous; } }
}
