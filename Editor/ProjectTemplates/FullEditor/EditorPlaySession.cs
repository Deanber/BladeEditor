using BladeEngine;

namespace BladeEditor;

internal enum EditorPlayState
{
    Stopped,
    Starting,
    Playing,
    Paused,
    Stopping
}

/// <summary>Coordinates the selected module on the editor dispatcher.</summary>
internal sealed class EditorPlaySession
{
    private PlayRun? _active;

    internal EditorPlayState State { get; private set; }
    internal event Action? StateChanged;
    internal event Action<string>? Failed;

    internal Task StartAsync(Func<IRuntimeLaunchSession> createSession)
    {
        if (_active != null)
            return _active.Completion.Task;

        var run = new PlayRun();
        _active = run;
        _ = RunAsync(run, createSession);
        return run.Completion.Task;
    }

    internal Task StopAsync()
    {
        if (_active is not { } run)
            return Task.CompletedTask;

        if (!run.Stop.IsCancellationRequested)
        {
            SetState(EditorPlayState.Stopping);
            run.Stop.Cancel();
        }
        return run.Completion.Task;
    }

    internal Task TogglePauseAsync() => SendControlAsync(step: false);
    internal Task StepAsync() => SendControlAsync(step: true);

    private async Task SendControlAsync(bool step)
    {
        if (_active is not { Session: { } session } run)
            return;

        var cancellation = run.Stop.Token;
        try
        {
            await run.Controls.WaitAsync(cancellation);
            try
            {
                RuntimeFrameCommand? command = State switch
                {
                    EditorPlayState.Playing when !step => RuntimeFrameCommand.Pause,
                    EditorPlayState.Paused when step => RuntimeFrameCommand.Step,
                    EditorPlayState.Paused => RuntimeFrameCommand.Resume,
                    _ => null
                };
                if (command is not { } selected || cancellation.IsCancellationRequested)
                    return;

                await session.SendAsync(selected, cancellation);
                if (cancellation.IsCancellationRequested)
                    return;
                if (selected == RuntimeFrameCommand.Pause)
                    SetState(EditorPlayState.Paused);
                else if (selected == RuntimeFrameCommand.Resume)
                    SetState(EditorPlayState.Playing);
            }
            finally
            {
                run.Controls.Release();
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            if (_active == run && !cancellation.IsCancellationRequested)
            {
                run.ControlFailure = $"运行控制失败。{error}";
                _ = StopAsync();
            }
        }
    }

    private async Task RunAsync(PlayRun run, Func<IRuntimeLaunchSession> createSession)
    {
        string? failure = null;
        try
        {
            SetState(EditorPlayState.Starting);
            var session = createSession();
            run.Session = session;
            await session.StartAsync(run.Stop.Token);
            run.Stop.Token.ThrowIfCancellationRequested();
            SetState(EditorPlayState.Playing);
            await session.WaitForExitAsync(run.Stop.Token);
        }
        catch (OperationCanceledException) when (run.Stop.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            failure = error.ToString();
        }
        finally
        {
            run.Stop.Cancel();
            failure ??= run.ControlFailure;
            await run.Controls.WaitAsync();
            try
            {
                if (State is EditorPlayState.Playing or EditorPlayState.Paused)
                    SetState(EditorPlayState.Stopping);
                if (run.Session is { } session)
                    await session.DisposeAsync();
            }
            catch (Exception error)
            {
                string cleanupFailure = $"运行会话关闭失败。{error}";
                failure = failure == null ? cleanupFailure : failure + Environment.NewLine + cleanupFailure;
            }
            finally
            {
                run.Controls.Release();
                run.Stop.Dispose();
                _active = null;
                try
                {
                    SetState(EditorPlayState.Stopped);
                    if (failure != null)
                        Failed?.Invoke(failure);
                }
                finally
                {
                    run.Completion.TrySetResult();
                }
            }
        }
    }

    private void SetState(EditorPlayState state)
    {
        State = state;
        StateChanged?.Invoke();
    }

    private sealed class PlayRun
    {
        internal CancellationTokenSource Stop { get; } = new();
        internal SemaphoreSlim Controls { get; } = new(1, 1);
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal IRuntimeLaunchSession? Session { get; set; }
        internal string? ControlFailure { get; set; }
    }
}
