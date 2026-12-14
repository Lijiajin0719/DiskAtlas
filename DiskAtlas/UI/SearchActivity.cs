namespace DiskAtlas.UI;

/// <summary>Tracks only user-facing searches in this shell, never warm-up, maintenance or sorting.
/// Work can overlap and finish on any thread. Each lease ends exactly once, even on failure.</summary>
internal sealed class SearchActivity
{
    private int _active;
    public bool IsActive => Volatile.Read(ref _active) != 0;
    public event Action? Changed;

    public IDisposable Begin()
    {
        var lease = new Lease(this);
        if (Interlocked.Increment(ref _active) == 1)
            PublishChange();
        return lease;
    }

    private void End()
    {
        if (Interlocked.Decrement(ref _active) == 0)
            PublishChange();
    }

    private void PublishChange()
    {
        if (Changed is not { } listeners) return;
        foreach (Action listener in listeners.GetInvocationList())
        {
            try { listener(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }

    private sealed class Lease(SearchActivity owner) : IDisposable
    {
        private SearchActivity? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.End();
    }
}
