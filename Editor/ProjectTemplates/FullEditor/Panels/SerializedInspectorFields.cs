using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using BladeEngine;
using BladeEngine.UI;
using BladeEditor.Extensibility;

namespace BladeEditor.Panels;

internal interface IComponentInspectorFields : IInspectorFields
{
    ISerializedInspectorFields Serialized { get; }
    IComponentInspectorFields Foldout(string title, bool expanded = false);
    IComponentInspectorFields Subsection(Func<bool>? visible = null);
    void ColorField(string label, Func<Color> read, Action<Color> write);
    void Mask(string label, Func<IReadOnlyList<string>> names, Func<uint> read, Action<uint> write);
    void OnRefresh(Action refresh);
    void Observe(INotifyPropertyChanged source);
}

internal interface ISerializedInspectorFields
{
    void ReadOnlyText(string label, Func<string> read);
    void ColorField(string label, Func<Color> read, Action<Color> write);
    void Toggle(string label, Func<bool> read, Action<bool> write);
    void Text(string label, Func<string> read, Func<string, bool> write, string hint, bool multiline = false);
    void Number(string label, Func<double> read, Func<double, bool> write);
    void FloatNumber(string label, Func<float> read, Func<double, bool> write, string? hint = null);
    void Vector(string label, Func<Vector3d> read, Action<Vector3d> write);
    void Quaternion(string label, Func<Quaterniond> read, Action<Quaterniond> write);
    void Vector2(string label, Func<UiVector2> read, Action<UiVector2> write);
    void Choice<T>(string label, IReadOnlyList<T> options, Func<T> read, Action<T> write);
}

/// <summary>Edits the same registered members used by scene serialization.</summary>
internal static class SerializedInspectorFields
{
    internal static void Draw(ISerializedInspectorFields fields, object target, IReadOnlyList<SceneField> members)
    {
        foreach (var member in members) DrawMember(fields, target, member);
    }

    private static void DrawMember(ISerializedInspectorFields fields, object target, SceneField member)
    {
        string label = member.Label;
        Type type = member.ValueType;
        object? Read() => member.GetValue(target);
        void Write(object? value)
        {
            try { member.SetValue(target, value); }
            catch (TargetInvocationException error)
            {
                throw new InvalidOperationException(error.InnerException?.Message ?? error.Message, error);
            }
        }

        if (member.IsReadOnly)
        {
            fields.ReadOnlyText(label, () => Convert.ToString(Read(), CultureInfo.CurrentCulture) ?? "null");
            return;
        }
        if (member.Color is { } color)
        {
            fields.ColorField(label, () => color.ToColor(Read()!), value => Write(color.FromColor(value)));
        }
        else if (type == typeof(bool))
            fields.Toggle(label, () => (bool)(Read() ?? false), value => Write(value));
        else if (type == typeof(string))
            fields.Text(label, () => (string?)Read() ?? "", input => { Write(input); return true; }, "Enter text.", member.Multiline);
        else if (type == typeof(float))
            fields.FloatNumber(label, () => (float)Read()!, input =>
            {
                if (!float.IsFinite((float)input)) return false;
                Write((float)input);
                return true;
            });
        else if (type == typeof(double))
            fields.Number(label, () => Convert.ToDouble(Read(), CultureInfo.InvariantCulture), input =>
            {
                Write(input);
                return true;
            });
        else if (type == typeof(Vector3d))
            fields.Vector(label, () => (Vector3d)Read()!, value => Write(value));
        else if (type == typeof(Vector3f))
            fields.Vector(label, () => { var value = (Vector3f)Read()!; return new Vector3d(value.X, value.Y, value.Z); },
                value =>
                {
                    if (!float.IsFinite((float)value.X) || !float.IsFinite((float)value.Y) || !float.IsFinite((float)value.Z))
                        throw new ArgumentOutOfRangeException(nameof(value), "Vector channels must be finite single-precision values.");
                    Write(new Vector3f((float)value.X, (float)value.Y, (float)value.Z));
                });
        else if (type == typeof(Quaterniond))
            fields.Quaternion(label, () => (Quaterniond)Read()!, value => Write(value));
        else if (type == typeof(UiVector2))
            fields.Vector2(label, () => (UiVector2)Read()!, value => Write(value));
        else if (type.IsEnum)
            fields.Choice(label, Enum.GetValues(type).Cast<object>().ToArray(), () => Read()!, Write);
        else if (IsIntegral(type))
            fields.Text(label, () => Convert.ToString(Read(), CultureInfo.CurrentCulture) ?? "0", input =>
            {
                try { Write(Convert.ChangeType(input, type, CultureInfo.CurrentCulture)); return true; }
                catch (Exception error) when (error is FormatException or OverflowException) { return false; }
            }, "Enter a whole number in the field's supported range.");
        else
        {
            // Collections and nested registered objects use the production
            // member codec, preserving its validation and color adapters.
            fields.Text(label + " (JSON)", () => member.Encode(Read()).GetRawText(), input =>
            {
                try
                {
                    using var document = JsonDocument.Parse(input);
                    Write(member.Decode(document.RootElement));
                    return true;
                }
                catch (Exception error) when (error is JsonException or FormatException or OverflowException)
                {
                    throw new InvalidOperationException(error.Message, error);
                }
            }, "Enter JSON compatible with this serialized field.", multiline: true);
        }
    }

    private static bool IsIntegral(Type type) => type == typeof(byte) || type == typeof(sbyte) ||
        type == typeof(short) || type == typeof(ushort) || type == typeof(int) || type == typeof(uint) ||
        type == typeof(long) || type == typeof(ulong) || type == typeof(decimal);
}
