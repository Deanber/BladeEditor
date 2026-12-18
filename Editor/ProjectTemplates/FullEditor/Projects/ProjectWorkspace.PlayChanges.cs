using BladeEngine;
using BladeProject.Runtime;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    private sealed record AuthoredScene(Scene Scene, GameObject? Selection,
        Guid? AssetSelection, bool BuiltInSelection);
    private AuthoredScene? _authoredScene;
    internal bool IsPlaying => _authoredScene != null;

    internal Func<IRuntimeSessionPolicy> CreatePlayRuntimePolicy()
    {
        var images = new Dictionary<Guid, MaterialTextureData>();
        var tails = new Dictionary<(MaterialTextureSlot, MaterialTextureReference), MaterialTextureData>();
        var virtualSources = new Dictionary<Guid, MaterialVirtualTextureSource>();
        foreach (var material in SceneMaterials(_scene.Scene))
        {
            foreach (var slot in Enum.GetValues<MaterialTextureSlot>())
            {
                var reference = material.GetTexture(slot);
                if (reference.AssetId != Guid.Empty && reference.Sampling == MaterialTextureSampling.Regular &&
                    material.GetTextureData(slot) is { } pixels)
                    images.TryAdd(reference.AssetId, pixels);
                if (material.GetVirtualTextureSource(slot) is { } virtualSource)
                    virtualSources.TryAdd(virtualSource.AssetId, virtualSource);
                else if (material.GetVirtualTextureTail(slot) is { } tail)
                    tails.TryAdd((slot, reference), tail);
            }
            if (material.Shader != null)
                foreach (var property in material.Shader.Properties)
                {
                    if (property.Kind != ShaderPropertyKind.Texture) continue;
                    var reference = material.GetTexture(property.Name);
                    if (reference.AssetId != Guid.Empty && reference.Sampling == MaterialTextureSampling.Regular &&
                        material.GetTextureData(property.Name) is { } pixels)
                        images.TryAdd(reference.AssetId, pixels);
                }
        }

        // GUID-based pixels are kept out of saved scenes. Capture immutable image
        // data here so the runtime can bind it without touching the Editor catalog.
        return () => new PlayMaterialPolicy(images, tails, virtualSources);
    }

    private static IEnumerable<Material> SceneMaterials(Scene scene) => scene.Objects.SelectMany(owner => owner.Components)
        .OfType<MeshRenderer>().Select(renderer => renderer.Material).OfType<Material>().Distinct();

    private sealed class PlayMaterialPolicy(IReadOnlyDictionary<Guid, MaterialTextureData> images,
        IReadOnlyDictionary<(MaterialTextureSlot, MaterialTextureReference), MaterialTextureData> tails,
        IReadOnlyDictionary<Guid, MaterialVirtualTextureSource> virtualSources) : IRuntimeSessionPolicy
    {
        private readonly DefaultRuntimePolicy _policy = new();

        public void Attach(World world) => _policy.Attach(world);
        public IRuntimeLoop CreateLoop(World world, Action<Scene?> publishFrame) => _policy.CreateLoop(world, publishFrame);
        public void Dispose() => _policy.Dispose();

        public void SceneLoaded(Scene scene, RuntimeLaunchRequest request)
        {
            foreach (var material in SceneMaterials(scene))
            {
                foreach (var slot in Enum.GetValues<MaterialTextureSlot>())
                {
                    var reference = material.GetTexture(slot);
                    if (reference.Sampling == MaterialTextureSampling.Regular && images.TryGetValue(reference.AssetId, out var pixels))
                        material.SetTextureData(slot, pixels);
                    else if (virtualSources.TryGetValue(reference.AssetId, out var source) && source.Matches(slot, reference))
                        material.SetVirtualTextureSource(slot, source);
                    else if (tails.TryGetValue((slot, reference), out var tail))
                        material.SetVirtualTextureTail(slot, tail);
                }
                if (material.Shader != null)
                    foreach (var property in material.Shader.Properties)
                    {
                        if (property.Kind != ShaderPropertyKind.Texture) continue;
                        var reference = material.GetTexture(property.Name);
                        if (reference.Sampling == MaterialTextureSampling.Regular && images.TryGetValue(reference.AssetId, out var pixels))
                            material.SetTextureData(property.Name, pixels);
                    }
            }
            _policy.SceneLoaded(scene, request);
        }
    }

    internal void ShowPlayScene(Scene scene, Func<IDisposable> componentScope)
    {
        var authored = _authoredScene ??= new(_scene.Scene, _scene.Selection, _selectedId, _selectedBuiltIn);
        int selected = ReferenceEquals(_scene.Scene, authored.Scene) ? SerializedObjectIndex(authored.Scene, authored.Selection) : -1;
        _scene.ShowScene(scene, ObjectAt(scene, selected), componentScope);
    }

    internal void RestoreAuthoredScene()
    {
        if (_authoredScene is not { } authored) return;
        _authoredScene = null;
        _selectedId = authored.AssetSelection;
        _selectedBuiltIn = authored.BuiltInSelection;
        _scene.ShowScene(authored.Scene, authored.Selection, null);

        if (_refreshAssetsAfterPlay)
        {
            _refreshAssetsAfterPlay = false;
            RefreshAssets();
        }

        // Keep any unsaved authoring work parked during Play. A saved scene is
        // reopened from its asset, with the parked scene available if loading fails.
        if (!HasUnsavedChanges && _sceneId is { } sceneId)
        {
            using var scope = authored.Scene.World!.EnterScope();
            int selected = SerializedObjectIndex(authored.Scene, authored.Selection);
            var saved = RequireProject().Assets.LoadScene(sceneId);
            _scene.ReplaceScene(saved, ObjectAt(saved, selected));
            RefreshMaterialBindings();
        }

        SceneChanged?.Invoke();
        SelectionChanged?.Invoke();
    }

    private static int SerializedObjectIndex(Scene scene, GameObject? selection) =>
        selection == null ? -1 : scene.Objects.Where(owner => !owner.IsTransientInHierarchy).ToList().IndexOf(selection);

    private static GameObject? ObjectAt(Scene scene, int index) =>
        (uint)index < (uint)scene.Objects.Count ? scene.Objects[index] : null;
}
