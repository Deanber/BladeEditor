using System.IO;
using BladeEngine;

namespace BladeEditor.Projects;

internal sealed partial class AssetCatalog
{
    internal const string MaterialExtension = ".bladematerial";
    internal const string ShaderExtension = ".shader";
    internal const string AuthoredShaderExtension = ".shader";
    private sealed record MaterialDocument(int Version, string Name, float[] Color, PrimitiveTopology Topology,
        CullMode CullMode, bool DepthTest, bool DepthWrite, bool BlendEnabled, Guid ShaderAssetId,
        Dictionary<string, float[]>? Properties, string? BuiltinShader = null,
        float Metallic = 0, float Roughness = 0.5f, float Occlusion = 1, float[]? Emission = null,
        bool AlphaClip = false, float AlphaCutoff = 0.5f, float NormalScale = 1, float DielectricF0 = 0.04f,
        Dictionary<MaterialTextureSlot, MaterialTextureReference>? Textures = null,
        Dictionary<string, MaterialTextureReference>? TextureProperties = null,
        MaterialShadingModel ShadingModel = MaterialShadingModel.DefaultLit,
        float EmissiveIntensity = 1f,
        float Anisotropy = 0f,
        float ClearCoat = 0f,
        float ClearCoatRoughness = 0.1f,
        float Subsurface = 0f,
        float[]? UVTilingOffset = null,
        float DetailScale = 1f,
        float DetailStrength = 0f,
        float Weathering = 0f,
        float Oxidation = 0f,
        float Wetness = 0f,
        float PuddleAmount = 0f,
        float RippleStrength = 0f,
        bool StaticBatching = false);

    internal Shader LoadShader(Guid id)
    {
        var asset = Require(id, indexedRead: true);
        if (asset.Kind != AssetKind.Shader) throw new InvalidOperationException("Select a shader asset.");
        return Shader.Load(asset.FullPath);
    }

    internal Guid CreateShader(Guid parent, string name, Shader template)
    {
        RequireWritable(); ProjectFiles.ValidateName(name);
        string path = ProjectFiles.CreateUnique(RequireFolder(parent), name, AuthoredShaderExtension, Exists,
            candidate => ProjectFiles.Write(candidate, stream =>
            {
                using var writer = new StreamWriter(stream);
                writer.Write(template.ToShaderLab());
            }));
        return RegisterNew(path, false);
    }

    internal Guid CreateMaterial(Guid parent, string name)
    {
        RequireWritable(); ProjectFiles.ValidateName(name);
        string path = ProjectFiles.CreateUnique(RequireFolder(parent), name, MaterialExtension, Exists,
            candidate =>
            {
                var material = Material.CreatePbr();
                material.Name = Path.GetFileNameWithoutExtension(candidate);
                ProjectFiles.WriteJson(candidate, Describe(material));
            });
        return RegisterNew(path, false);
    }

    internal Material LoadMaterial(Guid id)
    {
        var asset = Require(id, indexedRead: true);
        if (asset.Kind != AssetKind.Material) throw new InvalidOperationException("Select a material asset.");
        var data = ProjectFiles.ReadJson<MaterialDocument>(asset.FullPath) ?? throw new InvalidDataException("Material is empty.");
        if (data.Version is not (1 or 2) || data.Color is not { Length: 4 } || !data.Color.All(float.IsFinite) ||
            !Enum.IsDefined(data.Topology) || !Enum.IsDefined(data.CullMode) ||
            data.BuiltinShader is not (null or "builtin.pbr") ||
            !float.IsFinite(data.Metallic) || data.Metallic < 0 || data.Metallic > 1 ||
            !float.IsFinite(data.Roughness) || data.Roughness < 0 || data.Roughness > 1 ||
            !float.IsFinite(data.Occlusion) || data.Occlusion < 0 || data.Occlusion > 1 ||
            data.Emission != null && (data.Emission.Length != 4 || data.Emission.Any(value => !float.IsFinite(value) || value < 0)))
            throw new InvalidDataException("Invalid material definition.");
        if (data.Version == 2 && (!InRange(data.AlphaCutoff, 1) || !InRange(data.NormalScale, 4) ||
            !InRange(data.DielectricF0, 0.16f) ||
            !Enum.IsDefined(data.ShadingModel) || !InRange(data.EmissiveIntensity, 1000f) ||
            !float.IsFinite(data.Anisotropy) || data.Anisotropy is < -1f or > 1f ||
            !InRange(data.ClearCoat, 1) || !InRange(data.ClearCoatRoughness, 1) || !InRange(data.Subsurface, 1) ||
            !InRange(data.DetailScale, 1000f) ||
            !InRange(data.DetailStrength, 1) ||
            !InRange(data.Weathering, 1) ||
            !InRange(data.Oxidation, 1) ||
            !InRange(data.Wetness, 1) ||
            !InRange(data.PuddleAmount, 1) ||
            !InRange(data.RippleStrength, 1) ||
            (data.UVTilingOffset != null && (data.UVTilingOffset.Length != 4 || !data.UVTilingOffset.All(float.IsFinite))) ||
            data.Textures != null && data.Textures.Any(entry =>
                !Enum.IsDefined(entry.Key) || !Enum.IsDefined(entry.Value.ColorSpace) || !Enum.IsDefined(entry.Value.Sampling)) ||
            data.TextureProperties != null && data.TextureProperties.Any(entry =>
                string.IsNullOrWhiteSpace(entry.Key) || !Enum.IsDefined(entry.Value.ColorSpace) || !Enum.IsDefined(entry.Value.Sampling))))
            throw new InvalidDataException("Invalid PBR material factors or texture references.");
        var material = new Material { AssetId = id, Name = data.Name, Color = data.Color,
            Topology = data.Topology, CullMode = data.CullMode, DepthTest = data.DepthTest,
            DepthWrite = data.DepthWrite, BlendEnabled = data.BlendEnabled, ShaderAssetId = data.ShaderAssetId,
            Metallic = data.Metallic, Roughness = data.Roughness, Occlusion = data.Occlusion, Emission = data.Emission ?? [0, 0, 0, 1] };
        if (data.BuiltinShader == "builtin.pbr") material.SetShader(Shader.Pbr, false);
        else if (Find(data.ShaderAssetId) is { Kind: AssetKind.Shader }) material.SetShader(LoadShader(data.ShaderAssetId), false);
        if (data.Version == 2)
        {
            material.AlphaClip = data.AlphaClip;
            material.AlphaCutoff = data.AlphaCutoff;
            material.NormalScale = data.NormalScale;
            material.DielectricF0 = data.DielectricF0;
            material.ShadingModel = data.ShadingModel;
            material.EmissiveIntensity = data.EmissiveIntensity;
            material.Anisotropy = data.Anisotropy;
            material.ClearCoat = data.ClearCoat;
            material.ClearCoatRoughness = data.ClearCoatRoughness;
            material.Subsurface = data.Subsurface;
            material.DetailScale = data.DetailScale;
            material.DetailStrength = data.DetailStrength;
            material.Weathering = data.Weathering;
            material.Oxidation = data.Oxidation;
            material.Wetness = data.Wetness;
            material.PuddleAmount = data.PuddleAmount;
            material.RippleStrength = data.RippleStrength;
            material.StaticBatching = data.StaticBatching;
            if (data.UVTilingOffset != null) material.UVTilingOffset = data.UVTilingOffset;
            if (data.Textures != null)
                foreach (var (slot, reference) in data.Textures) material.SetTexture(slot, reference);
        }
        if (material.Shader != null)
        {
            foreach (var property in material.Shader.Properties)
            {
                if (property.Kind == ShaderPropertyKind.Texture)
                {
                    if (data.TextureProperties != null && data.TextureProperties.TryGetValue(property.Name, out var texRef))
                        material.SetTexture(property.Name, texRef);
                    continue;
                }
                if (data.Properties != null && data.Properties.TryGetValue(property.Name, out var value))
                {
                    if (value.Length != 4 || !value.All(float.IsFinite)) throw new InvalidDataException("Invalid material property.");
                    material.SetProperty(property.Name, new(value[0], value[1], value[2], value[3]));
                }
            }
        }
        return material;
    }

    internal void SaveMaterial(Guid id, Material material)
    {
        RequireWritable(); var asset = Require(id);
        if (asset.Kind != AssetKind.Material) throw new InvalidOperationException("Select a material asset.");
        ProjectFiles.WriteJson(asset.FullPath, Describe(material), overwrite: true);
    }

    internal ProjectAsset RequireMaterialImage(Guid id)
    {
        var asset = Require(id, indexedRead: true);
        if (!AssetImages.IsMaterialImage(asset)) throw new InvalidDataException("The asset is not a supported material image.");
        return asset;
    }

    private static IEnumerable<Guid> ReadMaterialAssetImageReferences(ProjectAsset asset)
    {
        var material = ProjectFiles.ReadJson<MaterialDocument>(asset.FullPath);
        if (material is not { Version: 2 }) return [];
        return (material.Textures?.Values.AsEnumerable() ?? [])
            .Concat(material.TextureProperties?.Values.AsEnumerable() ?? [])
            .Where(reference => reference.Sampling == MaterialTextureSampling.Regular && reference.AssetId != Guid.Empty)
            .Select(reference => reference.AssetId);
    }

    private static bool InRange(float value, float maximum) => float.IsFinite(value) && value >= 0 && value <= maximum;

    private static MaterialDocument Describe(Material material)
    {
        var properties = material.Shader?.Properties
            .Where(property => property.Kind != ShaderPropertyKind.Texture)
            .ToDictionary(property => property.Name, property => material.GetProperty(property.Name).ToArray());
        if (properties is { Count: 0 }) properties = null;
        var textureProperties = material.Shader?.Properties
            .Where(property => property.Kind == ShaderPropertyKind.Texture)
            .ToDictionary(property => property.Name, property => material.GetTexture(property.Name));
        if (textureProperties is { Count: 0 }) textureProperties = null;
        return new(2, material.Name, material.Color,
            material.Topology, material.CullMode, material.DepthTest, material.DepthWrite, material.BlendEnabled,
            ReferenceEquals(material.Shader, Shader.Pbr) ? Guid.Empty : material.ShaderAssetId,
            properties,
            ReferenceEquals(material.Shader, Shader.Pbr) ? "builtin.pbr" : null,
            material.Metallic, material.Roughness, material.Occlusion, material.Emission,
            material.AlphaClip, material.AlphaCutoff, material.NormalScale, material.DielectricF0,
            Enum.GetValues<MaterialTextureSlot>().ToDictionary(slot => slot, material.GetTexture),
            textureProperties,
            material.ShadingModel,
            material.EmissiveIntensity,
            material.Anisotropy,
            material.ClearCoat,
            material.ClearCoatRoughness,
            material.Subsurface,
            material.UVTilingOffset,
            material.DetailScale, material.DetailStrength, material.Weathering, material.Oxidation,
            material.Wetness, material.PuddleAmount, material.RippleStrength, material.StaticBatching);
    }
}
