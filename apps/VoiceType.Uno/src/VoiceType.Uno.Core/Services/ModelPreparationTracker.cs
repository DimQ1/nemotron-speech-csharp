namespace VoiceType.Uno.Services;

/// <summary>
/// Which jobs are preparing the speech model right now (the first load, a reload after a settings change, a download
/// started by Record). The main screen shows "Loading model" and refuses to start a recording while any is active, so
/// an entry that is never closed leaves Record dead until the app restarts.
/// </summary>
/// <remarks>
/// Every job is a <see cref="Begin"/> scope that is closed by <c>using</c>: a job that ends early (a newer settings
/// change superseded it, the load threw, the model path vanished) closes its scope like one that finished. The flag is
/// derived from the open scopes plus the recognizer's own lifecycle, never stored, so no code path can forget to clear it.
/// </remarks>
public sealed class ModelPreparationTracker
{
    private int _active;

    /// <summary>True while at least one preparation scope is open.</summary>
    public bool IsActive => Volatile.Read(ref _active) > 0;

    /// <summary>The number of open scopes.</summary>
    public int ActiveCount => Volatile.Read(ref _active);

    /// <summary>Raised (on the thread that opened or closed a scope) whenever <see cref="IsActive"/> may have changed.</summary>
    public event Action? Changed;

    /// <summary>Opens a scope; dispose it when the job ends, whatever the outcome. Disposing twice closes it once.</summary>
    public IDisposable Begin()
    {
        Interlocked.Increment(ref _active);
        Changed?.Invoke();
        return new Scope(this);
    }

    private void End()
    {
        Interlocked.Decrement(ref _active);
        Changed?.Invoke();
    }

    private sealed class Scope(ModelPreparationTracker owner) : IDisposable
    {
        private int _closed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
                owner.End();
        }
    }

    /// <summary>
    /// What the main screen shows for the model: loading while a job is active or the recognizer itself is loading,
    /// ready only when the recognizer is loaded and no job is active.
    /// </summary>
    public static (bool IsLoading, bool IsReady) Flags(bool jobActive, bool recognizerLoading, bool recognizerLoaded) =>
        (jobActive || recognizerLoading, recognizerLoaded && !jobActive && !recognizerLoading);
}
