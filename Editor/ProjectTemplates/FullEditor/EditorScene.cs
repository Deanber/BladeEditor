using System.IO;
using BladeEngine;
using BladeEngine.UI;
using BladeEditor.Projects;
using BladeProject.Runtime;

namespace BladeEditor;

internal enum HierarchyDropPosition
{
    Into,
    Before,
    After
}

internal sealed class EditorScene : IDisposable
{
    internal const string ObjectDragFormat = "BladeEditor.Hierarchy.Object";
    private readonly World _contentWorld = new(WorldKind.Editor);
    private readonly World _viewportWorld = new(WorldKind.Tools);
    private uint _visibleLayers = uint.MaxValue;
    private (string Token, GameObject Source)? _objectDrag;
    private int _sceneClipGameWidth = 1920, _sceneClipGameHeight = 1080;

    internal IReadOnlyList<string> LayerNames { get; private set; } = ProjectSettings.DefaultLayerNames;

    internal Scene Scene { get; private set; }
    internal bool EditingPrefab { get; set; }
    internal GameObject? PrefabStageRoot => EditingPrefab ? Scene.RootObjects.FirstOrDefault() : null;
    internal Func<IDisposable>? PlayComponentScope { get; private set; }
    internal Camera SceneCamera { get; }
    internal bool IsDisposed { get; private set; }
    internal SceneCameraState SceneCameraData { get; } = new();
    internal GameObject? Selection { get; private set; }
    internal int SelectionVersion { get; private set; }
    internal event Action? HierarchyChanged;
    internal event Action<GameObject, GameObject?>? ObjectMoved;
    internal event Action? SelectionChanged;
    internal event Action? InspectorChanged;
    internal event Action? VisibleLayersChanged;
    internal event Action<GameObject>? NameChanged;
    internal event Action? RenderChanged;
    internal event Action<bool>? TransformPreviewChanged;
    internal event Action? SceneCameraChanged;
    internal event Action? ContentChanged;

    internal EditorScene()
    {
        _contentWorld.SceneAdded += EnsureEditorLifecycle;
        _viewportWorld.SceneAdded += EnsureEditorLifecycle;
        Scene = CreateDefaultScene("Scene");
        _contentWorld.AddScene(Scene);
        SceneCamera = _viewportWorld.CreateScene("Editor Viewports").CreateGameObject("Scene View Camera").AddComponent<Camera>();
        SceneCamera.FieldOfView = SceneCameraData.Settings.FieldOfViewDegrees;
        SceneCamera.NearClip = SceneCameraData.Settings.NearClipDistance;
        SceneCamera.FarClip = SceneCameraData.Settings.FarClipDistance;
        SceneCamera.ClearColor = [0.16f, 0.18f, 0.22f, 1f];
        ApplySceneCameraPose();
        SceneCameraData.Changed += ApplySceneCameraPose;
    }

    internal static Scene CreateDefaultScene(string name, TransformPrecision precision = TransformPrecision.Double)
    {
        var scene = new Scene(precision) { Name = name, Lifecycle = DefaultRuntimePolicy.CreateEditorLifecycle() };
        var camera = scene.CreateGameObject("Main Camera").AddComponent<Camera>();
        camera.gameObject!.Tag = "MainCamera";
        camera.transform!.LocalPosition = new Vector3d(0, 0, -4);
        camera.ClearFlags = CameraClearFlags.Skybox;
        var light = scene.CreateGameObject("Directional Light").AddComponent<DirectionalLight>();
        light.Color = [1, 0.95f, 0.85f, 1];
        light.Intensity = 3;
        light.transform!.LocalRotation = Quaterniond.FromEulerDegrees(45, -30, 0);
        var sky = scene.CreateGameObject("Sky Sphere").AddComponent<SkySphere>();
        sky.SunDirection = -light.transform.Forward;
        return scene;
    }

    private static void EnsureEditorLifecycle(Scene scene)
    {
        if (scene.Lifecycle == null) scene.Lifecycle = DefaultRuntimePolicy.CreateEditorLifecycle();
    }

    internal void AdvanceFrame(float deltaTime)
    {
        if (PlayComponentScope == null)
        {
            using var scope = _contentWorld.EnterScope();
            Scene.Tick(deltaTime, 0, 0);
        }
        using (var scope = _viewportWorld.EnterScope())
            SceneCamera.gameObject!.Scene!.Tick(deltaTime, 0, 0);
    }

    internal void ReplaceScene(Scene scene, GameObject? restoredSelection = null, bool preserveSelectionVersion = false)
    {
        _contentWorld.AddScene(scene);
        var previous = Scene;
        Scene = scene;
        scene.SetTerrainPreviewCamera(SceneCamera, 0, 0);
        _contentWorld.ActiveScene = scene;
        try
        {
            _contentWorld.UnloadScene(previous);
        }
        finally
        {
            bool selectionChanged = Selection != restoredSelection;
            Selection = restoredSelection;
            RefreshSceneCameraClipRange();
            // Script reloads can replace the selected instance without changing the editor's target.
            if (selectionChanged && (!preserveSelectionVersion || restoredSelection == null))
                SelectionVersion++;
            HierarchyChanged?.Invoke();
            if (selectionChanged)
                SelectionChanged?.Invoke();
            RenderChanged?.Invoke();
        }
    }

    // The launch session owns the Play world. Switching the editor's view does
    // not transfer ownership or unload the authored scene.
    internal void ShowScene(Scene scene, GameObject? selection, Func<IDisposable>? playComponentScope)
    {
        Scene = scene;
        PlayComponentScope = playComponentScope;
        _objectDrag = null;
        Selection = selection;
        SelectionVersion++;
        RefreshSceneCameraClipRange();
        HierarchyChanged?.Invoke();
        SelectionChanged?.Invoke();
        RenderChanged?.Invoke();
    }

    internal void RefreshPlayHierarchy()
    {
        if (Selection is { IsDestroyed: true }) Select(null);
        HierarchyChanged?.Invoke();
        InspectorChanged?.Invoke();
    }

    private void ApplySceneCameraPose()
    {
        var pose = SceneCameraData.Pose;
        var transform = SceneCamera.transform!;
        transform.LocalPosition = pose.Position;
        transform.LocalRotation = pose.Rotation;
        SceneCamera.FieldOfView = SceneCameraData.Settings.FieldOfViewDegrees;
        SceneCamera.NearClip = SceneCameraData.Settings.NearClipDistance;
        SceneCamera.IsOrthographic = SceneCameraData.IsOrthographic;
        SceneCamera.OrthographicSize = SceneCameraData.OrthographicHalfHeight;
        RefreshSceneCameraClipRange(notify: false);
        SceneCameraChanged?.Invoke();
    }

    // The Scene camera has an independent viewing range. A selected Camera's
    // authored far rectangle can extend beyond the default Scene far plane,
    // especially when the Scene view looks at it from an oblique direction.
    // Keep its complete bounds inside a stable power-of-two range without
    // changing the selected component's lens or the Scene navigation pose.
    internal bool RefreshSceneCameraClipRange(int gameWidth = 0, int gameHeight = 0, bool notify = true)
    {
        if (IsDisposed || SceneCamera.transform is null) return false;
        if (gameWidth > 0 && gameHeight > 0)
            (_sceneClipGameWidth, _sceneClipGameHeight) = (gameWidth, gameHeight);
        var selected = Selection is { IsDestroyed: false, ActiveInHierarchy: true } owner &&
            ReferenceEquals(owner.Scene, Scene) && IsLayerVisible(owner.Layer) ? owner.GetComponent<Camera>() : null;
        var settings = SceneCameraData.Settings;
        float far = settings.AutoExtendSelectedCamera
            ? SceneCameraClipRange.Resolve(selected, SceneCamera.Position, _sceneClipGameWidth, _sceneClipGameHeight, settings.FarClipDistance)
            : settings.FarClipDistance;
        if (SceneCamera.FarClip == far) return false;
        SceneCamera.FarClip = far;
        if (notify) SceneCameraChanged?.Invoke();
        return true;
    }

    internal void FrameSceneSelection(double aspect)
    {
        if (Selection is not { IsDestroyed: false } selection)
            return;

        var min = new Vector3d(double.PositiveInfinity);
        var max = new Vector3d(double.NegativeInfinity);
        var pending = new Stack<GameObject>();
        pending.Push(selection);
        while (pending.TryPop(out var item))
        {
            foreach (var child in item.Children)
                pending.Push(child);

            if (item.Transform is not { } transform)
                continue;
            foreach (var terrain in item.Components.OfType<TerrainRenderer>())
            {
                if (!terrain.TryGetLocalBounds(SceneCamera.Position, out var low, out var high)) continue;
                for (int corner = 0; corner < 8; corner++)
                    Include(transform.TransformPoint(new Vector3d((corner & 1) == 0 ? low.X : high.X,
                        (corner & 2) == 0 ? low.Y : high.Y, (corner & 4) == 0 ? low.Z : high.Z)));
            }
            foreach (var mesh in item.Components.OfType<MeshRenderer>())
            {
                var vertices = mesh.Vertices;
                var position = transform.Position;
                var rotation = transform.Rotation;
                var scale = transform.Scale;
                for (int offset = 0; offset + 4 < vertices.Length; offset += 5)
                {
                    var point = new Vector3d(vertices[offset] * scale.X, vertices[offset + 1] * scale.Y, vertices[offset + 2] * scale.Z);
                    Include(position + rotation.RotateVector(point));
                }
            }
            Include(transform.Position);
        }
        if (SceneCameraState.IsFinite(min) && SceneCameraState.IsFinite(max))
            SceneCameraData.Frame(min * 0.5 + max * 0.5, (max * 0.5 - min * 0.5).Magnitude, aspect);

        void Include(Vector3d point)
        {
            if (!SceneCameraState.IsFinite(point))
                return;
            min = new Vector3d(Math.Min(min.X, point.X), Math.Min(min.Y, point.Y), Math.Min(min.Z, point.Z));
            max = new Vector3d(Math.Max(max.X, point.X), Math.Max(max.Y, point.Y), Math.Max(max.Z, point.Z));
        }
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        SceneCameraData.Changed -= ApplySceneCameraPose;
        Selection = null;
        try
        {
            _contentWorld.Dispose();
        }
        finally
        {
            _viewportWorld.Dispose();
        }
    }

    internal void Select(GameObject? gameObject)
    {
        if (gameObject == Selection || (gameObject != null && !Owns(gameObject)))
            return;

        Selection = gameObject;
        RefreshSceneCameraClipRange();
        SelectionVersion++;
        SelectionChanged?.Invoke();
    }

    internal string GetLayerName(int layer) => (uint)layer < ProjectSettings.LayerCount ? LayerNames[layer] : "";

    internal void SetLayerNames(IReadOnlyList<string> names)
    {
        if (LayerNames.SequenceEqual(names))
            return;
        LayerNames = names;
        InspectorChanged?.Invoke();
    }

    internal uint VisibleLayers => _visibleLayers;

    internal bool IsLayerVisible(int layer) =>
        (uint)layer < ProjectSettings.LayerCount && (_visibleLayers & (1u << layer)) != 0;

    internal void SetLayerVisible(int layer, bool visible)
    {
        if ((uint)layer >= ProjectSettings.LayerCount)
            return;

        uint bit = 1u << layer;
        SetVisibleLayers(visible ? _visibleLayers | bit : _visibleLayers & ~bit);
    }

    internal void SetAllLayersVisible(bool visible) =>
        SetVisibleLayers(visible ? uint.MaxValue : 0);

    internal void SetObjectLayer(GameObject gameObject, int layer)
    {
        if (!Owns(gameObject) || GetLayerName(layer).Length == 0 || gameObject.Layer == layer)
            return;

        gameObject.Layer = layer;
        NotifyComponentChanged();
    }

    private void SetVisibleLayers(uint visibleLayers)
    {
        if (_visibleLayers == visibleLayers)
            return;

        _visibleLayers = visibleLayers;
        VisibleLayersChanged?.Invoke();
        RenderChanged?.Invoke();
    }

    internal GameObject CreateObject(GameObject? parent = null) =>
        CreateObject("GameObject", parent, initialize: null);

    internal GameObject CreateMeshObject(GameObject? parent = null) =>
        CreateMeshObject("Mesh Object", parent, null);

    /// <summary>Creates an object referencing the supplied shared mesh asset without cloning its geometry.</summary>
    internal GameObject CreatePrimitive(Mesh mesh)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        return CreateMeshObject(mesh.Name, null, mesh);
    }

    private GameObject CreateMeshObject(string name, GameObject? parent, Mesh? mesh) =>
        CreateObject(name, parent, gameObject =>
        {
            gameObject.AddComponent<MeshFilter>().SharedMesh = mesh;
            gameObject.AddComponent<MeshRenderer>();
        });

    internal GameObject CreateModelHierarchy(string name, GameObject? parent, ModelHierarchy hierarchy)
    {
        if (parent != null && !Owns(parent))
            throw new ArgumentException("The parent must belong to the editor scene.", nameof(parent));
        return CreateHierarchy(() =>
        {
            var root = Scene.CreateGameObject(UniqueObjectName(name, parent));
            if (parent != null) root.SetParent(parent, worldPositionStays: false);
            var objects = new Dictionary<ulong, GameObject>();
            foreach (var node in hierarchy.Nodes)
            {
                var owner = Scene.CreateGameObject(node.Name);
                var identity = node.Identity;
                owner.SetParent(identity.ParentLocalId == 0 ? root : objects[identity.ParentLocalId], worldPositionStays: false);
                owner.Transform!.LocalPosition = node.Position;
                owner.Transform.LocalRotation = node.Rotation;
                owner.Transform.LocalScale = node.Scale;
                if (hierarchy.Animation != null) owner.AddComponent<ModelNodeBinding>().LocalId = identity.LocalId;
                objects.Add(identity.LocalId, owner);
                foreach (ulong meshId in identity.MeshLocalIds)
                {
                    var mesh = hierarchy.Meshes[meshId];
                    var target = owner;
                    if (identity.MeshLocalIds.Length > 1)
                    {
                        target = Scene.CreateGameObject(mesh.Name);
                        target.SetParent(owner, worldPositionStays: false);
                    }
                    target.AddComponent<MeshFilter>().SharedMesh = mesh;
                    target.AddComponent<MeshRenderer>();
                }
            }
            if (hierarchy.Animation is { } animation) root.AddComponent<ModelAnimation>().Configure(animation);
            return root;
        });
    }

    internal GameObject CreateCamera() => CreateObject("Camera", null, gameObject =>
    {
        bool isFirstCamera = Scene.MainCamera == null;
        var camera = gameObject.AddComponent<Camera>();
        camera.IsMainCamera = isFirstCamera;
        camera.transform!.LocalPosition = new Vector3d(0, 0, -4);
    });

    internal GameObject CreateAppCamera() => CreateObject("App Camera", null, gameObject =>
    {
        bool isFirstCamera = Scene.MainAppCamera == null;
        var camera = gameObject.AddComponent<AppCamera>();
        camera.IsMainCamera = isFirstCamera;
        camera.transform!.LocalPosition = new Vector3d(0, 0, -4);
    });

    internal GameObject CreateSkySphere() => CreateObject("Sky Sphere", null, gameObject =>
    {
        var sky = gameObject.AddComponent<SkySphere>();
        var sun = Scene.Objects.SelectMany(owner => owner.Components).OfType<Light>()
            .FirstOrDefault(light => light.isActiveAndEnabled && light.Type == LightType.Directional);
        if (sun?.transform is { } transform) sky.SunDirection = -transform.Forward;
        if (Scene.MainCamera is { } camera) camera.ClearFlags = CameraClearFlags.Skybox;
    });

    internal GameObject CreateDirectionalLight() => CreateObject("Directional Light", null, gameObject =>
    {
        var light = gameObject.AddComponent<DirectionalLight>();
        light.transform!.LocalRotation = Quaterniond.FromEulerDegrees(45, -30, 0);
        light.Color = [1, 0.95f, 0.85f, 1];
        light.Intensity = 3;
    });

    internal GameObject CreateTerrain(string name, string assetFile, TerrainSettings settings) =>
        CreateObject(name, null, gameObject =>
        {
            var terrain = gameObject.AddComponent<TerrainRenderer>();
            terrain.SourceFile = assetFile;
            terrain.transform!.LocalPosition = new Vector3d(-0.5 * (settings.SamplesX - 1) * settings.SampleSpacing,
                0, -0.5 * (settings.SamplesZ - 1) * settings.SampleSpacing);
        });

    internal GameObject CreateCanvas() => CreateHierarchy(() =>
        UiFactory.CreateCanvas(Scene, UniqueObjectName("Canvas", null)));

    internal GameObject CreateWorldText() => CreateHierarchy(() =>
        UiFactory.CreateWorldText(Scene, UniqueObjectName("TextMeshPro", null)));

    internal GameObject CreateEventSystem() => CreateHierarchy(() =>
        UiFactory.CreateEventSystem(Scene, UniqueObjectName("EventSystem", null)));

    internal GameObject CreateUiElement(UiElement element) => CreateHierarchy(() =>
    {
        if (!Enum.IsDefined(element)) throw new ArgumentOutOfRangeException(nameof(element));
        GameObject? parent = null;
        if (Selection is { IsDestroyed: false, ActiveInHierarchy: true } selection && Owns(selection) &&
            selection.GetComponent<RectTransform>() is { isActiveAndEnabled: true })
        {
            for (var owner = selection; owner != null; owner = owner.Parent)
            {
                if (owner.GetComponent<Canvas>() is not { isActiveAndEnabled: true }) continue;
                parent = selection;
                break;
            }
        }
        parent ??= Scene.Objects.FirstOrDefault(owner => owner.GetComponent<Canvas>() is { isActiveAndEnabled: true });
        parent ??= UiFactory.CreateCanvas(Scene, UniqueObjectName("Canvas", null));
        if (EventSystem.Find(Scene) is null) UiFactory.CreateEventSystem(Scene);

        return UiFactory.CreateElement(Scene, parent, element, UniqueObjectName(UiElementName(element), parent));
    });

    internal static string UiElementName(UiElement element) => element switch
    {
        UiElement.RawImage => "Raw Image",
        UiElement.ScrollView => "Scroll View",
        UiElement.InputField => "Input Field",
        _ => element.ToString()
    };

    internal GameObject InstantiatePrefab(Stream source, GameObject? parent, Guid asset)
    {
        using var registryScope = PlayComponentScope?.Invoke();
        using var assetScope = Scene.World!.EnterScope();
        var instance = SceneTransfer.ReadPrefab(source, Scene, asset, parent ?? PrefabStageRoot);
        PublishHierarchyChange(instance);
        return instance;
    }

    internal void Duplicate(GameObject source)
    {
        if (!Owns(source) || source == PrefabStageRoot)
            return;

        using var registryScope = PlayComponentScope?.Invoke();
        using var assetScope = Scene.World!.EnterScope();
        var parent = source.Parent;
        var name = UniqueObjectName(source.Name, parent);
        using var snapshot = new MemoryStream();
        SceneTransfer.WriteHierarchy(snapshot, source);
        snapshot.Position = 0;
        var copy = SceneTransfer.ReadHierarchy(snapshot, Scene, parent);
        if (SceneTransfer.PrefabAsset(copy) == Guid.Empty) SceneTransfer.UnpackPrefab(copy);
        RestoreHierarchyReferences(source, copy);
        copy.Name = name;
        copy.SetSiblingIndex(source.GetSiblingIndex() + 1);
        PublishHierarchyChange(copy);
    }

    private static void RestoreHierarchyReferences(GameObject source, GameObject copy)
    {
        var pairs = new List<(GameObject Source, GameObject Copy)> { (source, copy) };
        var objects = new Dictionary<GameObject, GameObject>();
        var cameras = new Dictionary<Camera, Camera>();
        for (int index = 0; index < pairs.Count; index++)
        {
            var (original, duplicate) = pairs[index];
            objects.Add(original, duplicate);
            pairs.AddRange(original.Children.Zip(duplicate.Children));

            foreach (var (from, to) in original.Components.OfType<MeshFilter>().Zip(duplicate.Components.OfType<MeshFilter>()))
                to.SharedMesh = from.SharedMesh;
            foreach (var (from, to) in original.Components.OfType<MeshRenderer>().Zip(duplicate.Components.OfType<MeshRenderer>()))
                if (from.Material is { AssetId: var id } material && id != Guid.Empty)
                    to.Material = material;

            foreach (var (from, to) in OrderedCameras(original).Zip(OrderedCameras(duplicate)))
                cameras.Add(from, to);
        }

        foreach (var (original, duplicate) in cameras)
        {
            duplicate.VolumeTrigger = original.VolumeTrigger is { gameObject: { } owner } &&
                objects.TryGetValue(owner, out var copiedOwner) ? copiedOwner.Transform : original.VolumeTrigger;
            duplicate.CameraStack.Clear();
            foreach (var overlay in original.CameraStack)
                if (overlay is { gameObject: not null })
                    duplicate.CameraStack.Add(cameras.GetValueOrDefault(overlay, overlay));
        }

        static IEnumerable<Camera> OrderedCameras(GameObject owner) =>
            owner.Components.OfType<Camera>().OrderBy(camera => camera.GetType() != typeof(Camera));
    }

    internal string BeginObjectDrag(GameObject source)
    {
        string token = Guid.NewGuid().ToString("D");
        _objectDrag = (token, source);
        return token;
    }

    internal GameObject? ResolveObjectDrag(string? token) =>
        _objectDrag is { } active && active.Token == token && Owns(active.Source) ? active.Source : null;

    internal void EndObjectDrag() => _objectDrag = null;

    internal bool CanMoveObject(GameObject source, GameObject? target, HierarchyDropPosition position) =>
        TryGetMoveDestination(source, target, position, out _, out _);

    internal bool MoveObject(GameObject source, GameObject? target, HierarchyDropPosition position)
    {
        if (!TryGetMoveDestination(source, target, position, out var parent, out int siblingIndex))
            return false;

        var previousParent = source.Parent;
        bool reparented = previousParent != parent;
        if (reparented)
            source.SetParent(parent);
        source.SetSiblingIndex(siblingIndex);

        ObjectMoved?.Invoke(source, previousParent);
        if (Selection != source)
            Select(source);
        if (reparented)
            RenderChanged?.Invoke();
        ContentChanged?.Invoke();
        return true;
    }

    private bool TryGetMoveDestination(GameObject source, GameObject? target, HierarchyDropPosition position,
        out GameObject? parent, out int siblingIndex)
    {
        parent = null;
        siblingIndex = 0;
        if (!Owns(source) || source == PrefabStageRoot || target == source || (target != null && !Owns(target)))
            return false;

        switch (position)
        {
            case HierarchyDropPosition.Into:
                parent = target;
                siblingIndex = parent?.Children.Count ?? Scene.RootObjects.Count;
                break;
            case HierarchyDropPosition.Before when target != null:
            case HierarchyDropPosition.After when target != null:
                parent = target.Parent;
                siblingIndex = target.GetSiblingIndex();
                if (position == HierarchyDropPosition.After)
                    siblingIndex++;
                break;
            default:
                return false;
        }

        if (EditingPrefab && parent == null) return false;
        if (!EditingPrefab && SceneTransfer.PrefabLocalId(source) != Guid.Empty &&
            SceneTransfer.PrefabAsset(source) == Guid.Empty && parent != source.Parent) return false;
        if (parent == source.Parent)
        {
            // The drop index describes a gap before the source is removed from its current list.
            int previousIndex = source.GetSiblingIndex();
            if (previousIndex < siblingIndex)
                siblingIndex--;
            return previousIndex != siblingIndex;
        }

        return source.CanSetParent(parent);
    }

    private GameObject CreateObject(string baseName, GameObject? parent, Action<GameObject>? initialize)
    {
        parent ??= PrefabStageRoot;
        if (parent != null && !Owns(parent))
            throw new ArgumentException("The parent must belong to the editor scene.", nameof(parent));

        return CreateHierarchy(() =>
        {
            var created = Scene.CreateGameObject(UniqueObjectName(baseName, parent));
            if (parent != null)
                created.SetParent(parent, worldPositionStays: false);
            initialize?.Invoke(created);
            return created;
        });
    }

    // A creation can add a complete hierarchy and support objects. Commit one authored snapshot only
    // after all initialization succeeds, and remove the entire addition if a factory or callback fails.
    private GameObject CreateHierarchy(Func<GameObject> create)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        using var assetScope = Scene.World!.EnterScope();
        var existing = Scene.Objects.ToHashSet();
        var previousSelection = Selection;
        int previousSelectionVersion = SelectionVersion;
        GameObject created;
        try
        {
            created = create();
            if (!Owns(created) || existing.Contains(created))
                throw new InvalidOperationException("An object factory must return a new object in the editor scene.");
            if (PrefabStageRoot is { } root)
                foreach (var addition in Scene.RootObjects.Where(owner => !existing.Contains(owner)).ToArray())
                    addition.SetParent(root, worldPositionStays: false);
        }
        catch (Exception error)
        {
            List<Exception>? cleanupErrors = null;
            foreach (var addition in Scene.Objects.Where(owner => !existing.Contains(owner)).Reverse().ToArray())
            {
                if (addition.IsDestroyed) continue;
                try { Scene.DestroyImmediate(addition); }
                catch (Exception cleanupError) { (cleanupErrors ??= []).Add(cleanupError); }
            }
            Selection = previousSelection;
            SelectionVersion = previousSelectionVersion;
            if (cleanupErrors is not null)
                throw new AggregateException("Object creation failed while cleaning up its new objects.", new[] { error }.Concat(cleanupErrors));
            throw;
        }
        PublishHierarchyChange(created);
        return created;
    }

    private string UniqueObjectName(string baseName, GameObject? parent)
    {
        var siblings = parent?.Children ?? Scene.RootObjects;
        var names = new HashSet<string>(siblings.Select(sibling => sibling.Name), StringComparer.Ordinal);
        string name = baseName;
        for (int suffix = 1; names.Contains(name); suffix++)
            name = $"{baseName} ({suffix})";
        return name;
    }

    internal void Delete(GameObject gameObject)
    {
        if (!Owns(gameObject) || gameObject == PrefabStageRoot)
            return;

        using var registryScope = PlayComponentScope?.Invoke();
        using var worldScope = Scene.World!.EnterScope();
        var parent = gameObject.Parent;
        try
        {
            Scene.DestroyImmediate(gameObject);
        }
        finally
        {
            PublishHierarchyChange(Selection?.IsDestroyed == true ? parent : Selection);
        }
    }

    internal bool Rename(GameObject gameObject, string name)
    {
        name = name.Trim();
        if (!Owns(gameObject) || name.Length == 0)
            return false;

        if (gameObject.Name != name)
        {
            gameObject.Name = name;
            NameChanged?.Invoke(gameObject);
            ContentChanged?.Invoke();
        }

        return true;
    }

    private bool Owns(GameObject gameObject) => gameObject.Scene == Scene && !gameObject.IsDestroyed;

    private bool CanAddComponent(GameObject gameObject, Type type) =>
        Owns(gameObject) && !gameObject.Components.Any(component => component.GetType() == type);

    internal void AddComponent<T>(GameObject gameObject) where T : Component, new() =>
        AddMenuComponent(gameObject, typeof(T));

    internal void AddMenuComponent(GameObject gameObject, Type componentType)
    {
        if (!CanAddComponent(gameObject, componentType))
            return;

        using var assetScope = Scene.World!.EnterScope();
        gameObject.AddComponent(componentType);
        PublishComponentChange(gameObject);
    }

    internal void RemoveComponent(GameObject gameObject, Component component)
    {
        using var registryScope = PlayComponentScope?.Invoke();
        using var worldScope = Scene.World!.EnterScope();
        if (Owns(gameObject) && gameObject.RemoveComponent(component))
            PublishComponentChange(gameObject);
    }

    internal void AddComponent(GameObject gameObject, SceneComponentRegistration registration)
    {
        using var registryScope = PlayComponentScope?.Invoke();
        if (!CanAddComponent(gameObject, registration.ComponentType) || SceneComponentRegistry.Find(registration.ComponentType) != registration)
            return;

        using var assetScope = Scene.World!.EnterScope();
        registration.Add(gameObject);
        PublishComponentChange(gameObject);
    }

    private void PublishComponentChange(GameObject gameObject)
    {
        if (gameObject == Selection)
            InspectorChanged?.Invoke();
        NotifyComponentChanged();
    }

    internal void NotifyComponentChanged()
    {
        RefreshSceneCameraClipRange();
        RenderChanged?.Invoke();
        ContentChanged?.Invoke();
    }

    internal void InvalidateRender() => RenderChanged?.Invoke();

    internal void InvalidateTransformPreview(bool affectsUi) => TransformPreviewChanged?.Invoke(affectsUi);

    internal void CommitViewportEdit(GameObject owner)
    {
        if (Owns(owner)) NotifyComponentChanged();
    }

    internal void SetTransformPrecision(TransformPrecision precision)
    {
        if (Scene.TransformPrecision == precision)
            return;
        Scene.TransformPrecision = precision;
        NotifyComponentChanged();
    }

    private void PublishHierarchyChange(GameObject? selection)
    {
        bool selectionChanged = selection != Selection;
        Selection = selection;
        RefreshSceneCameraClipRange();
        if (selectionChanged)
            SelectionVersion++;
        HierarchyChanged?.Invoke();
        if (selectionChanged)
            SelectionChanged?.Invoke();
        NotifyComponentChanged();
    }
}
