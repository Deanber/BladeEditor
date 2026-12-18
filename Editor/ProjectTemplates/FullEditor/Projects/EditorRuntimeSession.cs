using System.Diagnostics;
using System.IO;
using BladeEngine;

namespace BladeEditor.Projects;

/// <summary>Runs the Play world on the editor dispatcher so tools and simulation can share its live objects.</summary>
internal sealed class EditorRuntimeSession(EditorScene editor, ProjectWorkspace workspace, RuntimeLaunchRequest request,
    Func<DesktopWindow>? gameWindow = null)
    : IRuntimeLaunchSession, IRuntimeSessionPolicy
{
    private static readonly long HierarchyRefreshPeriod = Math.Max(1, Stopwatch.Frequency / 60);
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RuntimeHost? _host;
    private World? _emptyView;
    private ProjectScriptAssembly? _scripts;
    private IRuntimeSessionPolicy? _policy;
    private Func<IDisposable>? _enterRegistry;
    private Action<Scene?>? _publish;
    private bool _needsPublish;
    private long _lastFrame;
    private long _nextFrame;
    private long _nextHierarchyRefresh;
    private readonly List<(GameObject Object, GameObject? Parent, int Sibling, string Name, bool Active, int Layer)> _hierarchy = [];

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        using var snapshot = new MemoryStream();
        using (request.Scene.World!.EnterScope()) SceneTransfer.Write(snapshot, request.Scene);
        snapshot.Position = 0;
        using var registry = SceneComponentRegistry.BeginIsolatedScope();
        _enterRegistry = SceneComponentRegistry.CaptureScope();
        using var sourceAssets = request.Scene.World.EnterScope();
        if (request.ScriptAssemblyPath is { } path)
        {
            _scripts = ProjectScriptAssembly.Load(path);
            _scripts.Register();
        }
        _policy = request.SessionPolicyFactory!();
        var host = _host = new RuntimeHost(this);
        host.World.AssetFiles = request.Scene.World.AssetFiles;
        host.World.GameWindow = gameWindow?.Invoke() ?? default;
        using var worldScope = host.World.EnterScope();
        var scene = host.ActiveScene!;
        scene.Name = request.Scene.Name;
        SceneTransfer.Read(snapshot, scene);
        _policy.SceneLoaded(scene, request);
        cancellationToken.ThrowIfCancellationRequested();
        var renderer = request.Renderer!;
        if (!host.Initialize(renderer))
            throw new IOException("Could not attach the Play world to the renderer.");
        if (request.RenderPipeline is { } pipeline && !pipeline.Apply(renderer))
            throw new IOException("Could not configure the Play render pipeline.");
        host.Bridge.PublishTemporalIdentities = request.RenderPipeline?.Settings.HighQualityGame == true;
        var loop = host.FrameLoop!;
        loop.TargetFrameRate = request.TargetFrameRate;
        workspace.ShowPlayScene(scene, _enterRegistry);
        editor.RenderChanged += Invalidate;
        editor.TransformPreviewChanged += InvalidatePreview;
        loop.Start();
        _needsPublish = true;
        return Task.CompletedTask;
    }

    // Drop startup latency without resetting world state, elapsed game time,
    // or fixed-step accumulators. Resume uses the same loop clock contract.
    internal void RestartFrameClock()
    {
        if (_host?.FrameLoop is not { IsRunning: true } loop || _exit.Task.IsCompleted) return;
        using var registry = _enterRegistry?.Invoke();
        using var world = _host.World.EnterScope();
        loop.Stop();
        _lastFrame = _nextFrame = 0;
        loop.Start();
    }

    internal void AdvanceFrame()
    {
        if (_host is not { FrameLoop: { } loop } host || _exit.Task.IsCompleted) return;
        try
        {
            if (!host.IsConnected) throw new IOException("The renderer disconnected during Play.");
            if (gameWindow != null) host.World.GameWindow = gameWindow();
            using var registry = _enterRegistry?.Invoke();
            using var world = host.World.EnterScope();
            long now = Stopwatch.GetTimestamp();
            if (loop.IsRunning && now >= _nextFrame)
            {
                long previous = _lastFrame;
                long bytes = GC.GetAllocatedBytesForCurrentThread();
                _lastFrame = now;
                host.TickOnce();
                long period = loop.TargetFrameRate == 0 ? 0 : Stopwatch.Frequency / loop.TargetFrameRate;
                _nextFrame = period == 0 ? 0 : Math.Max(now, _nextFrame == 0 ? now + period : _nextFrame + period);
                _needsPublish = false;
                SyncScene(host);
                (request.Renderer as IRenderFrameSynchronization)?.ReportFrameMetrics(new(
                    Stopwatch.GetElapsedTime(now).TotalMilliseconds,
                    previous == 0 ? 0 : Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds,
                    0, loop.TargetFrameRate, GC.GetAllocatedBytesForCurrentThread() - bytes));
            }
            else if (_needsPublish)
            {
                _publish?.Invoke(host.ActiveScene);
                _needsPublish = false;
            }
        }
        catch (Exception error) { _exit.TrySetException(error); }
    }

    public Task SendAsync(RuntimeFrameCommand command, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var host = _host ?? throw new InvalidOperationException("Play has not started.");
        var loop = host.FrameLoop!;
        using var registry = _enterRegistry?.Invoke();
        using var world = host.World.EnterScope();
        switch (command)
        {
            case RuntimeFrameCommand.Pause:
                loop.Stop();
                SyncScene(host, forceHierarchy: true);
                break;
            case RuntimeFrameCommand.Resume:
                _lastFrame = _nextFrame = 0;
                loop.Start();
                break;
            case RuntimeFrameCommand.Step when !loop.IsRunning:
                host.Bridge.CaptureInput(host.World);
                loop.Step(loop.TargetFrameRate > 0 ? 1f / loop.TargetFrameRate : loop.FixedDeltaTime);
                _needsPublish = false;
                SyncScene(host, forceHierarchy: true);
                break;
            default: throw new InvalidOperationException("Pause Play before stepping.");
        }
        return Task.CompletedTask;
    }

    private void SyncScene(RuntimeHost host, bool forceHierarchy = false)
    {
        var scene = host.ActiveScene;
        if (scene == null)
        {
            _emptyView ??= new World(WorldKind.Tools) { AssetFiles = host.World.AssetFiles };
            scene = _emptyView.ActiveScene ?? _emptyView.CreateScene("No active scene");
        }
        bool sceneChanged = !ReferenceEquals(editor.Scene, scene);
        if (sceneChanged)
            workspace.ShowPlayScene(scene, _enterRegistry!);

        // Refresh Inspector and Hierarchy metadata at UI cadence while Game
        // publishes at the full simulation rate.
        long now = Stopwatch.GetTimestamp();
        if (!forceHierarchy && !sceneChanged && now < _nextHierarchyRefresh) return;
        _nextHierarchyRefresh = now + HierarchyRefreshPeriod;

        var objects = scene.Objects;
        bool changed = objects.Count != _hierarchy.Count;
        // The sibling collections are already ordered. Searching each one
        // from its beginning for every object made a flat hierarchy quadratic.
        int index = 0;
        CompareSiblings(scene.RootObjects);
        for (int i = 0; i < objects.Count; ++i)
            CompareSiblings(objects[i].Children);
        if (_hierarchy.Count > index)
            _hierarchy.RemoveRange(index, _hierarchy.Count - index);

        void CompareSiblings(IReadOnlyList<GameObject> siblings)
        {
            for (int i = 0; i < siblings.Count; ++i)
            {
                var owner = siblings[i];
                var entry = (owner, owner.Parent, i, owner.Name, owner.ActiveInHierarchy, owner.Layer);
                if (index == _hierarchy.Count) _hierarchy.Add(entry);
                else if (_hierarchy[index] != entry) { _hierarchy[index] = entry; changed = true; }
                ++index;
            }
        }

        if (changed) editor.RefreshPlayHierarchy();
    }

    private void Invalidate() => _needsPublish = true;
    private void InvalidatePreview(bool _) => Invalidate();

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) => _exit.Task.WaitAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        _exit.TrySetResult();
        editor.RenderChanged -= Invalidate;
        editor.TransformPreviewChanged -= InvalidatePreview;
        try { workspace.RestoreAuthoredScene(); }
        finally
        {
            using var registry = _enterRegistry?.Invoke();
            try { _host?.Dispose(); }
            finally
            {
                _host = null;
                try { _emptyView?.Dispose(); }
                finally { _scripts?.Dispose(); }
            }
        }
        return ValueTask.CompletedTask;
    }

    void IRuntimeSessionPolicy.Attach(World world) => _policy!.Attach(world);

    IRuntimeLoop IRuntimeSessionPolicy.CreateLoop(World world, Action<Scene?> publishFrame)
    {
        _publish = publishFrame;
        return _policy!.CreateLoop(world, publishFrame);
    }

    void IDisposable.Dispose() => _policy?.Dispose();
}
