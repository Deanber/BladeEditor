using BladeEngine;

namespace BladeEditor.Panels;

internal static class DirectionalLightInspector
{
    internal static void Draw(DirectionalLight light, IComponentInspectorFields fields)
    {
        fields.Toggle("Enabled", () => light.enabled, value => light.enabled = value);
        fields.ReadOnlyText("Type", "Directional · parallel rays");
        SerializedInspectorFields.Draw(fields.Serialized, light, SceneField.Discover(typeof(Light))
            .Where(field => field.Id is "Color" or "Intensity" or "CastShadows" or "LayerMask" or "IsStatic").ToArray());
        fields.Message("Rotate this object's Transform to aim the sun. Sky Sphere can follow the first active directional light.", multiline: true);
    }
}
