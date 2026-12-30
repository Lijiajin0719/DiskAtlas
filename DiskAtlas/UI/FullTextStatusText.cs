namespace DiskAtlas.UI;

internal sealed class FullTextStatusText
{
    internal const int SearchNoticeMs = 4000;

    private string _pending = string.Empty;
    private string _notice = string.Empty;
    private long _noticeUntil;

    internal string LastResult { get; private set; } = string.Empty;

    internal void StartQuery(string text)
    {
        ClearNotice();
        _pending = text;
    }

    internal void ShowPending(string text) => _pending = text;

    internal void CancelQuery()
    {
        _pending = string.Empty;
        ClearNotice();
    }

    internal void RestoreResult(string text)
    {
        CancelQuery();
        LastResult = text;
    }

    internal void AcceptResult(string text, bool indexing, long now)
    {
        _pending = string.Empty;
        LastResult = text;
        if (indexing) Flash(text, now);
        else ClearNotice();
    }

    internal void Flash(string text, long now)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _notice = text;
        _noticeUntil = now + SearchNoticeMs;
    }

    internal string VisibleText(bool indexing, string progress, string idle, long now)
    {
        if (now < _noticeUntil) return _notice;
        if (indexing) return progress;
        if (_pending.Length != 0) return _pending;
        return LastResult.Length == 0 ? idle : LastResult;
    }

    internal int RefreshIn(long now) =>
        (int)Math.Clamp(_noticeUntil - now > 0 ? _noticeUntil - now : 1000, 1L, 1000L);

    private void ClearNotice()
    {
        _notice = string.Empty;
        _noticeUntil = 0L;
    }
}
