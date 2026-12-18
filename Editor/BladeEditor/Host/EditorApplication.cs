namespace BladeEditor;

/// <summary>Controls project script reloads in the current editor session.</summary>
public static class EditorApplication
{
    private static readonly object Gate = new();
    private static int _locks;
    internal static volatile bool ManualReloadLock;

    public static bool IsReloadAssembliesLocked
    {
        get { lock (Gate) return _locks != 0 || ManualReloadLock; }
    }

    /// <summary>Pair each call with UnlockReloadAssemblies in a finally block.</summary>
    public static void LockReloadAssemblies()
    {
        lock (Gate) checked { _locks++; }
    }

    /// <summary>The editor retries pending compilation after the last lock is released.</summary>
    public static void UnlockReloadAssemblies()
    {
        lock (Gate)
        {
            if (_locks == 0) throw new InvalidOperationException("No matching LockReloadAssemblies call.");
            _locks--;
        }
    }
}
