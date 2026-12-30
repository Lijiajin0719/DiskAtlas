using DiskAtlas.Infra;

namespace DiskAtlas.Core;

internal enum WorkKind { OpeningIndex, FileIndex, TextIndex, Ocr, Search }

internal sealed class ExitWorkRegistry
{
    private readonly object _gate = new();
    private readonly HashSet<WorkLease> _active = [];
    private Drain? _drain;

    internal sealed class Drain
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task Done => _done.Task;
        internal bool HadWork, FileWork, ContentWork, Stopping, Continuing;
        internal string? Failure;
        internal void Add(WorkKind kind)
        {
            HadWork = true;
            FileWork |= kind == WorkKind.FileIndex;
            ContentWork |= kind is WorkKind.TextIndex or WorkKind.Ocr;
        }
        internal void Complete() => _done.TrySetResult();
    }

    internal sealed class WorkLease : IDisposable
    {
        private readonly ExitWorkRegistry _owner;
        private readonly CancellationTokenSource _cancel;
        private readonly object _cancelGate = new();
        private Task? _cancelTask;
        private int _ended;
        private string? _failure;

        internal WorkLease(ExitWorkRegistry owner, WorkKind kind, CancellationToken external)
        {
            _owner = owner;
            Kind = kind;
            _cancel = CancellationTokenSource.CreateLinkedTokenSource(external);
            Token = _cancel.Token;
        }

        internal WorkKind Kind { get; }
        internal CancellationToken Token { get; }

        internal void Cancel()
        {
            lock (_cancelGate)
                if (Volatile.Read(ref _ended) == 0) _cancelTask ??= CancelCallbacksAsync();
        }

        private async Task CancelCallbacksAsync()
        {
            try { await _cancel.CancelAsync().ConfigureAwait(false); }
            catch (AggregateException) { }
        }

        private async Task DisposeTokenAsync(Task callbacks)
        {
            await callbacks.ConfigureAwait(false);
            _cancel.Dispose();
        }

        internal void Fail(string message) => Interlocked.CompareExchange(ref _failure, message, null);
        internal void Dispose() =>
            End(_failure ?? (Token.IsCancellationRequested && Kind != WorkKind.Search ? L10n.T("任务已取消。", "An active task was canceled.") : null));
        void IDisposable.Dispose() => Dispose();

        private void End(string? problem)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0) return;
            _owner.End(this, problem);
            lock (_cancelGate)
            {
                if (_cancelTask is { IsCompleted: false } callbacks) _ = DisposeTokenAsync(callbacks);
                else _cancel.Dispose();
            }
        }
    }

    internal bool IsDraining
    {
        get { lock (_gate) return _drain != null; }
    }

    internal bool FinishCurrent
    {
        get { lock (_gate) return _drain?.Continuing == true; }
    }

    internal bool HasActive
    {
        get { lock (_gate) return _active.Count != 0; }
    }

    internal void Continue(Drain drain)
    {
        lock (_gate)
            if (ReferenceEquals(drain, _drain)) drain.Continuing = true;
    }

    internal WorkLease? TryStart(WorkKind kind, CancellationToken token = default, WorkLease? parent = null)
    {
        lock (_gate)
        {
            // Only a still-running job can admit its own finite continuation during an exit.
            if (_drain is { } drain && (drain.Stopping || parent == null || !_active.Contains(parent)))
                return null;
            var lease = new WorkLease(this, kind, token);
            _active.Add(lease);
            _drain?.Add(kind);
            return lease;
        }
    }

    internal Drain BeginDrain()
    {
        lock (_gate)
        {
            if (_drain != null) return _drain;
            var drain = _drain = new Drain();
            foreach (var work in _active) drain.Add(work.Kind);
            if (_active.Count == 0) drain.Complete();
            return drain;
        }
    }

    internal void Cancel(Drain drain)
    {
        WorkLease[] work;
        lock (_gate)
        {
            if (!ReferenceEquals(drain, _drain)) return;
            drain.Stopping = true;
            work = _active.ToArray();
        }
        foreach (var lease in work) lease.Cancel();
    }

    internal void Reopen(Drain drain)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(drain, _drain)) return;
            _drain = null;
            drain.Complete();
        }
    }

    private void End(WorkLease lease, string? problem)
    {
        lock (_gate)
        {
            _active.Remove(lease);
            if (_drain is not { } drain) return;
            if (problem != null) drain.Failure ??= problem;
            if (_active.Count == 0) drain.Complete();
        }
    }
}

