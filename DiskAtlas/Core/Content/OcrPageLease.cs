namespace DiskAtlas.Core.Content;

internal enum OcrPageLeaseAction { NotControl, Handled, Invalid }

internal sealed class OcrPageLease(bool enabled, int offerLimit, Func<bool> tryAcquire, Action release) : IDisposable
{
    internal const string Ask = "@@PAIR?@@", Return = "@@PAIR-DONE@@";
    internal const string Grant = "@@PAIR-GRANT@@", Deny = "@@PAIR-DENY@@";
    private int _offers;
    private bool _held, _disposed;
    internal bool Held => _held;

    internal OcrPageLeaseAction Receive(string line, out string? reply)
    {
        reply=null;
        if (line == Ask)
        {
            if (_disposed || !enabled || _held || ++_offers>offerLimit) return OcrPageLeaseAction.Invalid;
            _held=tryAcquire();
            reply=_held ? Grant : Deny;
            return OcrPageLeaseAction.Handled;
        }
        if (line != Return) return OcrPageLeaseAction.NotControl;
        if (_disposed || !_held) return OcrPageLeaseAction.Invalid;
        GiveBack();
        return OcrPageLeaseAction.Handled;
    }

    private void GiveBack()
    {
        if (!_held) return;
        _held=false;
        release();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed=true;
        GiveBack();
    }
}
