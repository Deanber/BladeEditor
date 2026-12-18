using BladeEditor.Panels;
using BladeEditor.Projects;
using BladeEngine;

namespace BladeEditor;

internal sealed partial class Program
{
    private (Guid Id, string Path, DateTime Stamp, Material Material)? _materialCache;
    private readonly PbrMaterialPreviewRaster _materialPreview = new();
    private (byte[] Pixels, ulong Id)? _materialPreviewImage;
    private sealed record AssetChoice(Guid Id, string Label)
    {
        public override string ToString() => Label;
    }

    private void DrawMaterialAsset(ProjectAsset asset, AssetCatalog catalog, float x, float y, float width)
    {
        var workspace = _document.Workspace;
        Material material;
        DateTime stamp = File.GetLastWriteTimeUtc(asset.FullPath);
        if (_materialCache is { } cached && cached.Id == asset.Id && cached.Path == asset.FullPath && cached.Stamp == stamp)
            material = cached.Material;
        else
        {
            material = catalog.LoadMaterial(asset.Id);
            workspace.ResolveMaterialTextures(material);
            _materialCache = (asset.Id, asset.FullPath, stamp, material);
        }
        var fields = new InspectorFields(this);
        fields.Header("Material");
        if (ReferenceEquals(material.Shader, Shader.Pbr))
        {
            byte[] preview = _materialPreview.Render(material);
            if (_materialPreviewImage == null || !ReferenceEquals(_materialPreviewImage.Value.Pixels, preview))
                _materialPreviewImage = (preview, ++_thumbnailId);
            const int size = PbrMaterialPreviewRaster.Size;
            fields.ImagePreview(new(size, size, preview), _materialPreviewImage.Value.Id, size);
        }
        fields.Button("Material", "Reload from Disk", () =>
        {
            workspace.ClearMaterialImageCache();
            workspace.RefreshMaterialBindings();
            _materialCache = null;
        });
        var builtin = new AssetChoice(Guid.Empty, "Standard PBR");
        var unlit = new AssetChoice(Guid.Empty, "Unlit");
        AssetChoice[] shaders = [builtin, unlit, .. AssetChoices(item => item.Kind == AssetKind.Shader).Skip(1)];
        AssetChoice CurrentShader() => material.ShaderAssetId != Guid.Empty
            ? ChoiceFor(shaders, material.ShaderAssetId) : ReferenceEquals(material.Shader, Shader.Pbr) ? builtin : unlit;
        fields.ResourceChoice("Shader", shaders, CurrentShader, value =>
        {
            if (value == CurrentShader()) return;
            var original = catalog.LoadMaterial(asset.Id);
            var next = catalog.LoadMaterial(asset.Id);
            next.SetShader(value == builtin ? Shader.Pbr : value == unlit ? null :
                (catalog.Find(value.Id) != null ? catalog : workspace.Packages).LoadShader(value.Id));
            next.ShaderAssetId = value.Id;
            SaveMaterial(next);
            workspace.RecordSceneAssetEdit(redo => SaveMaterial(redo ? next : original));
        });
        Number("Metallic", item => item.Metallic, (item, value) => item.Metallic = value);
        Number("Roughness", item => item.Roughness, (item, value) => item.Roughness = value);
        Number("Occlusion", item => item.Occlusion, (item, value) => item.Occlusion = value);
        Number("Normal Scale", item => item.NormalScale, (item, value) => item.NormalScale = value);
        Number("Dielectric F0", item => item.DielectricF0, (item, value) => item.DielectricF0 = value);
        Number("Emission Intensity", item => item.EmissiveIntensity, (item, value) => item.EmissiveIntensity = value);
        Number("Anisotropy", item => item.Anisotropy, (item, value) => item.Anisotropy = value);
        Number("Clear Coat", item => item.ClearCoat, (item, value) => item.ClearCoat = value);
        Number("Clear Coat Roughness", item => item.ClearCoatRoughness, (item, value) => item.ClearCoatRoughness = value);
        Number("Subsurface", item => item.Subsurface, (item, value) => item.Subsurface = value);
        if (ReferenceEquals(material.Shader, Shader.Pbr))
        {
            Number("Detail Scale", item => item.DetailScale, (item, value) => item.DetailScale = value);
            Number("Detail Strength", item => item.DetailStrength, (item, value) => item.DetailStrength = value);
            Number("Weathering", item => item.Weathering, (item, value) => item.Weathering = value);
            Number("Oxidation", item => item.Oxidation, (item, value) => item.Oxidation = value);
            Number("Wetness", item => item.Wetness, (item, value) => item.Wetness = value);
            Number("Puddle Amount", item => item.PuddleAmount, (item, value) => item.PuddleAmount = value);
            Number("Ripple Strength", item => item.RippleStrength, (item, value) => item.RippleStrength = value);
            Toggle("Static Batching", item => item.StaticBatching, (item, value) => item.StaticBatching = value);
        }
        Number("Alpha Cutoff", item => item.AlphaCutoff, (item, value) => item.AlphaCutoff = value);
        Toggle("Alpha Clip", item => item.AlphaClip, (item, value) => item.AlphaClip = value);
        Toggle("Blend", item => item.BlendEnabled, (item, value) => item.BlendEnabled = value);
        Toggle("Depth Test", item => item.DepthTest, (item, value) => item.DepthTest = value);
        Toggle("Depth Write", item => item.DepthWrite, (item, value) => item.DepthWrite = value);
        fields.Choice("Shading", Enum.GetValues<MaterialShadingModel>(), () => material.ShadingModel,
            value => Save(item => item.ShadingModel, (item, mode) => item.ShadingModel = mode, value));
        fields.Choice("Cull", Enum.GetValues<CullMode>(), () => material.CullMode,
            value => Save(item => item.CullMode, (item, mode) => item.CullMode = mode, value));
        fields.Choice("Topology", Enum.GetValues<PrimitiveTopology>(), () => material.Topology,
            value => Save(item => item.Topology, (item, topology) => item.Topology = topology, value));
        Color("Base Color", item => item.Color, (item, value) => item.Color = value);
        Color("Emission Color", item => item.Emission, (item, value) => item.Emission = value);
        Channels("UV Tiling and Offset", item => item.UVTilingOffset, (item, value) => item.UVTilingOffset = value);

        var textures = AssetChoices(workspace.MaterialImages.Concat(workspace.MaterialVirtualTextures));
        foreach (var slot in Enum.GetValues<MaterialTextureSlot>())
        {
            var current = material.GetTexture(slot);
            fields.ResourceChoice(slot + " Texture", textures, () => ChoiceFor(textures, current.AssetId), value =>
            {
                var sampledAsset = catalog.Find(value.Id) ?? workspace.Packages.Find(value.Id);
                bool virtualTexture = sampledAsset != null && Path.GetExtension(sampledAsset.RelativePath)
                    .Equals(VirtualTextureImporter.Extension, StringComparison.OrdinalIgnoreCase);
                var colorSpace = slot is MaterialTextureSlot.BaseColor or MaterialTextureSlot.Emission ? TextureColorSpace.SRgb : TextureColorSpace.Linear;
                Save(item => item.GetTexture(slot), (item, reference) => item.SetTexture(slot, reference),
                    new MaterialTextureReference(value.Id, colorSpace, virtualTexture ? MaterialTextureSampling.Virtual : MaterialTextureSampling.Regular));
            });
            if (current.AssetId != Guid.Empty)
            {
                fields.Choice(slot + " Color Space", Enum.GetValues<TextureColorSpace>(), () => current.ColorSpace,
                    value => Save(item => item.GetTexture(slot), (item, reference) => item.SetTexture(slot, reference),
                        current with { ColorSpace = value }));
                if (current.Sampling == MaterialTextureSampling.Virtual)
                    fields.Message(material.GetVirtualTextureTail(slot) is { } tail
                        ? $"{slot} virtual texture. Fallback mip {tail.Width} × {tail.Height}."
                        : $"{slot} virtual texture unavailable. Check the asset and its color space.");
            }
        }

        DrawFieldRows(fields, x, y, width, 0);

        void Number(string label, Func<Material, float> read, Action<Material, float> write) =>
            fields.FloatNumber(label, () => read(material), value =>
            {
                if (!float.IsFinite((float)value)) return false;
                Save(read, write, (float)value);
                return true;
            });
        void Toggle(string label, Func<Material, bool> read, Action<Material, bool> write) =>
            fields.Toggle(label, () => read(material), value => Save(read, write, value));
        void Channels(string label, Func<Material, float[]> read, Action<Material, float[]> write) =>
            fields.Vector4(label, () => read(material), value => Save(read, write, value));
        void Color(string label, Func<Material, float[]> read, Action<Material, float[]> write) =>
            fields.ColorField(label, () =>
            {
                var channels = read(material);
                return new(channels[0], channels[1], channels[2], channels[3]);
            }, value => Save(read, write, [value.R, value.G, value.B, value.A]));
        void Save<T>(Func<Material, T> read, Action<Material, T> write, T value)
        {
            var original = catalog.LoadMaterial(asset.Id);
            T previous = read(original);
            if (EqualityComparer<T>.Default.Equals(previous, value)) return;
            Apply(original, value);
            workspace.RecordSceneAssetEdit(redo => Apply(catalog.LoadMaterial(asset.Id), redo ? value : previous));

            void Apply(Material next, T data)
            {
                write(next, data);
                SaveMaterial(next);
            }
        }
        void SaveMaterial(Material next)
        {
            catalog.SaveMaterial(asset.Id, next);
            _materialCache = null;
            workspace.ResolveMaterialTextures(next);
            workspace.ApplyMaterialToRenderers(next);
            _dirty = true;
        }
    }

    private AssetChoice[] AssetChoices(Func<ProjectAsset, bool> filter)
    {
        var workspace = _document.Workspace;
        return AssetChoices((workspace.Project?.Assets.Items ?? []).Concat(workspace.Packages.Items).Where(filter));
    }

    private static AssetChoice[] AssetChoices(IEnumerable<ProjectAsset> assets) =>
        [new(Guid.Empty, "None"), .. assets.Where(asset => !ProjectAssetRules.IsStreamingAsset(asset.RelativePath))
            .Select(asset => new AssetChoice(asset.Id, asset.RelativePath))];

    private static AssetChoice ChoiceFor(AssetChoice[] choices, Guid id) =>
        choices.FirstOrDefault(choice => choice.Id == id) ?? new(id, "Missing Asset");
}
