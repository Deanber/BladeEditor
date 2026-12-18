using BladeEngine;

namespace BladeEditor.Panels;

/// <summary>The sky is authored on its scene component, through the regular Inspector.</summary>
internal static class RenderEnvironmentInspector
{
    internal static void Draw(RenderEnvironment environment, IComponentInspectorFields fields)
    {
        fields.Toggle("Enabled", () => environment.enabled, value => environment.enabled = value);
        fields.Message("Infinite sky · shared by Scene, Game and environment lighting", multiline: true);
        var environmentFields = SceneField.Discover(typeof(RenderEnvironment))
            .Where(field => field.Id is not "SkyShader" and not "SkyParameters" and not "SkyMaterialName").ToArray();
        SerializedInspectorFields.Draw(fields.Serialized, environment, environmentFields);

        SkyMaterial? observedMaterial = null;
        Shader? observedShader = null;
        var materialFields = fields.Subsection();
        Rebuild();
        fields.OnRefresh(() =>
        {
            if (!ReferenceEquals(observedMaterial, environment.SkyMaterial) ||
                !ReferenceEquals(observedShader, environment.SkyShader)) Rebuild();
        });

        void Rebuild()
        {
            materialFields.Clear();
            var material = environment.SkyMaterial;
            observedMaterial = material;
            observedShader = environment.SkyShader;
            materialFields.Observe(material);
            materialFields.ReadOnlyText("Sky Material", () => material.Name);
            materialFields.Button("Sky Material", "Use Built-in Default Sky", () =>
            {
                environment.SkyMaterial = SkyMaterial.CreateDefault();
                Rebuild();
            });
            if (environment.SkyShader == null)
                SerializedInspectorFields.Draw(materialFields.Serialized, material, SceneField.Discover(typeof(SkyMaterial))
                    .Where(field => field.Id is not "Name" and not "Shader" and not "Parameters").ToArray());
            materialFields.Text("Sky Shader Source", () => environment.SkyShader?.SourceDefinition ?? "", input =>
            {
                environment.SkyShader = string.IsNullOrWhiteSpace(input) ? null : Shader.ParseSky(input);
                return true;
            }, "Provide a Sky shader with float3 EvaluateSky(float3 direction). Leave empty for the built-in sky.", multiline: true);
            if (environment.SkyShader != null)
                SerializedInspectorFields.Draw(materialFields.Serialized, environment,
                    SceneField.Discover(typeof(RenderEnvironment)).Where(field => field.Id == "SkyParameters").ToArray());
        }
    }
}
