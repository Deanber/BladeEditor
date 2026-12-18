using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace BladeEditor.Diagnostics;

public enum EditorLogLevel
{
    Log,
    Warning,
    Error
}

public enum EditorStackTraceMode
{
    None,
    Full
}

/// <summary>A log captured at its originating thread, independent of the lifetime of its Editor module.</summary>
public sealed record EditorLogEntry(long Sequence, DateTimeOffset Timestamp, int ThreadId,
    EditorLogLevel Level, string Message, string StackTrace)
{
    public override string ToString() => $"[{Timestamp:HH:mm:ss.fff}] [{Level}] [Thread {ThreadId}] {Message}";
}

/// <summary>Release-enabled Editor logging shared by the host and all loaded project modules.</summary>
public static class EditorDebug
{
    public const int Capacity = 1000;
    private static readonly object Gate = new();
    private static readonly Queue<EditorLogEntry> Entries = new(Capacity);
    private static readonly Queue<EditorLogEntry> Notifications = new();
    private static readonly EditorStackTraceMode[] StackModes =
        [EditorStackTraceMode.Full, EditorStackTraceMode.Full, EditorStackTraceMode.Full];
    private static long _sequence;
    private static long _version;
    private static long _droppedNotificationCount;
    private static bool _dispatching;
    private static TaskCompletionSource? _idleCompletion;
    private const int DispatchBatchSize = 64;

    /// <summary>
    /// Notifications run outside the buffer lock, in sequence order. A writing thread dispatches at most
    /// 64 entries before handing the remaining work to the thread pool. If observers fall behind by more
    /// than Capacity entries, the oldest pending notifications are dropped; retained history is independent.
    /// A failing observer cannot stop logging or other observers; nested logs are delivered after the current entry.
    /// Subscribers must unsubscribe when their module is unloaded.
    /// </summary>
    public static event Action<EditorLogEntry>? EntryAdded;

    public static long Version { get { lock (Gate) return _version; } }

    /// <summary>Lifetime count of notifications dropped because observers could not keep up.</summary>
    public static long DroppedNotificationCount { get { lock (Gate) return _droppedNotificationCount; } }

    /// <summary>
    /// Completes when the currently active notification dispatcher next becomes idle. It does not wait for
    /// logs written after that idle point. Do not synchronously wait for this task from inside an observer.
    /// </summary>
    public static Task FlushNotificationsAsync()
    {
        lock (Gate) return _idleCompletion?.Task ?? Task.CompletedTask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Log(object? message) => Write(message?.ToString() ?? "null");

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LogWarning(object? message) => Write(message?.ToString() ?? "null", EditorLogLevel.Warning);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LogError(object? message) => Write(message?.ToString() ?? "null", EditorLogLevel.Error);

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void LogException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        // Store text rather than Exception/StackFrame instances: those would pin collectible module assemblies.
        string details = exception + Environment.NewLine + Environment.NewLine + "Logged at:" +
            Environment.NewLine + CaptureStackTrace();
        Write(exception.GetType().FullName + ": " + exception.Message, EditorLogLevel.Error, details);
    }

    /// <summary>Pass null to collect the current caller stack; an explicit string preserves an external stack.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void Write(string message, EditorLogLevel level = EditorLogLevel.Log, string? stackTrace = null)
    {
        ValidateLevel(level);
        stackTrace ??= GetStackTraceMode(level) == EditorStackTraceMode.Full ? CaptureStackTrace() : string.Empty;
        int threadId = Environment.CurrentManagedThreadId;
        DateTimeOffset timestamp = DateTimeOffset.Now;
        bool dispatch;
        lock (Gate)
        {
            var entry = new EditorLogEntry(++_sequence, timestamp, threadId, level, message ?? string.Empty, stackTrace);
            if (Entries.Count == Capacity) Entries.Dequeue();
            Entries.Enqueue(entry);
            ++_version;
            if (Notifications.Count == Capacity)
            {
                Notifications.Dequeue();
                ++_droppedNotificationCount;
            }
            Notifications.Enqueue(entry);
            dispatch = !_dispatching;
            if (dispatch)
            {
                _dispatching = true;
                _idleCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
        if (dispatch) DispatchNotifications();
    }

    public static EditorStackTraceMode GetStackTraceMode(EditorLogLevel level)
    {
        ValidateLevel(level);
        lock (Gate) return StackModes[(int)level];
    }

    public static void SetStackTraceMode(EditorLogLevel level, EditorStackTraceMode mode)
    {
        ValidateLevel(level);
        if (mode is not (EditorStackTraceMode.None or EditorStackTraceMode.Full))
            throw new ArgumentOutOfRangeException(nameof(mode));
        lock (Gate) StackModes[(int)level] = mode;
    }

    /// <summary>Returns an immutable-entry snapshot, oldest first, without exposing the live buffer.</summary>
    public static EditorLogEntry[] GetSnapshot()
    {
        lock (Gate) return Entries.ToArray();
    }

    public static void Clear()
    {
        lock (Gate)
        {
            Entries.Clear();
            ++_version;
        }
    }

    private static void ValidateLevel(EditorLogLevel level)
    {
        if (level is not (EditorLogLevel.Log or EditorLogLevel.Warning or EditorLogLevel.Error))
            throw new ArgumentOutOfRangeException(nameof(level));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string CaptureStackTrace()
    {
        var frames = new StackTrace(1, fNeedFileInfo: true).GetFrames();
        if (frames == null) return string.Empty;
        // Remove this API's implementation frames without keeping reflection objects after the call.
        return string.Concat(frames.Where(frame => frame.GetMethod()?.DeclaringType != typeof(EditorDebug))
            .Select(frame => new StackTrace(frame).ToString()));
    }

    private static void DispatchNotifications()
    {
        for (int dispatched = 0; ; ++dispatched)
        {
            EditorLogEntry? entry = null;
            TaskCompletionSource? completion = null;
            bool handOff = false;
            lock (Gate)
            {
                if (Notifications.Count == 0)
                {
                    _dispatching = false;
                    completion = _idleCompletion;
                    _idleCompletion = null;
                }
                else if (dispatched == DispatchBatchSize) handOff = true;
                else entry = Notifications.Dequeue();
            }
            if (completion != null) { completion.TrySetResult(); return; }
            if (handOff)
            {
                // Do not flow an Editor module's ExecutionContext into background notification work.
                ThreadPool.UnsafeQueueUserWorkItem(static _ => DispatchNotifications(), (object?)null, preferLocal: false);
                return;
            }
            if (entry == null) return;
            var observers = EntryAdded;
            if (observers == null) continue;
            foreach (Action<EditorLogEntry> observer in observers.GetInvocationList())
            {
                try { observer(entry); }
                catch (Exception) { /* Diagnostic observers must never break the operation being logged. */ }
            }
        }
    }
}
