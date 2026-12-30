using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace DiskAtlas.Core.Content;

internal enum IndexingOcrKind : byte
{
    None = 0,
    NeedOcr = 1,
    ScaleOcr = 2,
}

internal sealed class IndexingDetailItem
{
    public long Id { get; init; }
    public long DocId { get; init; }
    public string Key { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Dir { get; init; } = string.Empty;
    public string FullPath { get; init; } = string.Empty;
    public string Ext { get; init; } = string.Empty;
    public long Size { get; init; }
    public IndexingOcrKind Ocr { get; init; }
    public string Note { get; init; } = string.Empty;
    public bool IsProcessing { get; init; }
    public bool IsFailed { get; init; }
    public string FailReason { get; init; } = string.Empty;
}

internal sealed class IndexingDetailSnapshot
{
    public long ActiveVersion { get; init; }
    public long DoneVersion { get; init; }
    public long DoneOcrVersion { get; init; }
    public long PendingVersion { get; init; }
    public int ActiveCount { get; init; }
    public long DoneTotal { get; init; }
    public long PendingQueuedCount { get; init; }
    public long InvalidCount { get; init; }
    public long PendingTotal { get; init; }
    public bool DoneHasMore { get; init; }
    public bool DoneOcrHasMore { get; init; }
    public double ItemsPerSecond { get; init; }
    public bool IsRunning { get; init; }
    public bool IsPaused { get; init; }
    public List<IndexingDetailItem> ActiveAndRecent { get; init; } = [];
    public List<IndexingDetailItem> Done { get; init; } = [];
    public List<IndexingDetailItem> DoneOcr { get; init; } = [];
    public List<IndexingDetailItem> Pending { get; init; } = [];
}

/// <summary>
/// Thread-safe real-time tracker for the Indexing Details floating window.
/// Enforces the exact UI stability contract:
/// - Active tab: active items always pinned at index 0..k-1; when ActiveCount == 0, list is strictly empty (never stale completed items).
/// - Done tab: newly completed items strictly append to the bottom (Count - 1), and explicit scroll-bottom "Load more" appends older pages smoothly from SQLite without shifting earlier rows.
/// - Pending tab: unifies queued pending items + unreadable ocr_failed items (matching Main UI count 1:1); live consumed items disappear strictly from the bottom (Count - 1).
/// </summary>
internal sealed class IndexingDetailTracker
{
    private const int MaxLiveDoneRows = 10_000;
    private const int MaxManualDoneRows = 250_000;
    private const int MaxPendingRows = 10_000;
    private const int MaxFailedRows = 2_000;
    private const int MaxActiveQueuePreview = 200;
    private const int MaxRecentInActiveTab = 6;
    private const int InitialDonePageSize = 500;
    private const int InitialOcrDonePageSize = 500;

    private readonly object _gate = new();
    private long _nextId = 1;
    private long _activeVersion = 1;
    private long _doneVersion = 1;
    private long _doneOcrVersion = 1;
    private long _pendingVersion = 1;

    private bool _doneSeeded;
    private bool _doneHasMore;
    private long _doneMinDocId = long.MaxValue;

    private bool _doneOcrSeeded;
    private bool _doneOcrHasMore;
    private long _doneOcrMinDocId = long.MaxValue;

    private bool _failedSeeded;
    private long _failedSeededInvalidCount = -1;

    private readonly List<IndexingDetailItem> _active = new(32);
    private readonly List<IndexingDetailItem> _recentDone = new(MaxRecentInActiveTab + 2);
    private readonly List<IndexingDetailItem> _done = new(512);
    private readonly HashSet<string> _doneKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IndexingDetailItem> _doneOcr = new(256);
    private readonly HashSet<string> _doneOcrKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IndexingDetailItem> _pending = new(512);
    private readonly Dictionary<string, int> _pendingIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<IndexingDetailItem> _failed = new(256);
    private readonly ConcurrentQueue<string> _priorityQueue = new();

    internal static IndexingOcrKind ClassifyOcr(string ext, long size, bool ocrEnabled)
    {
        if (!ocrEnabled) return IndexingOcrKind.None;
        string clean = ext.TrimStart('.');
        if (ContentFormats.ImageExts.Contains(clean))
            return size > ContentFormats.LargeImageScaleThreshold ? IndexingOcrKind.ScaleOcr : IndexingOcrKind.NeedOcr;
        if (clean.Equals("pdf", StringComparison.OrdinalIgnoreCase) || ContentFormats.OcrOfficeContainer(clean))
            return IndexingOcrKind.NeedOcr;
        return IndexingOcrKind.None;
    }

    internal static string DescribeOcr(string ext, long size, IndexingOcrKind ocr, bool completed = false)
    {
        string clean = ext.TrimStart('.').ToLowerInvariant();
        if (ocr == IndexingOcrKind.ScaleOcr)
        {
            string baseDesc = clean == "gif" ? "大动图关键帧去重 OCR" : "大图像无损缩放/分块 OCR";
            return completed ? $"{baseDesc}（已完成识别）" : baseDesc;
        }
        if (ocr == IndexingOcrKind.NeedOcr)
        {
            string baseDesc = clean == "pdf" ? "PDF 文字层 + 扫描页 OCR" :
                ContentFormats.OcrOfficeContainer(clean) ? "文档文字 + 嵌入图 OCR" : "标准图像 OCR";
            return completed ? $"{baseDesc}（已完成识别）" : baseDesc;
        }
        return completed ? "文本直接提取（已完成）" : "文本直接提取";
    }

    internal static (string Tag, string Detail) DiagnoseUnreadableFile(string path, long size, int issue)
    {
        if (issue == 3)
            return ("超大图片", "文件大小超过 256 MB 限制，暂未执行 OCR。");
        if (size <= 0)
            return ("0 字节", "文件为 0 字节空文件，内部不含任何图像数据。");
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64);
            long actualLen = fs.Length;
            if (actualLen == 0)
                return ("0 字节", "文件为 0 字节空文件，内部不含任何图像数据。");
            Span<byte> buf = stackalloc byte[32];
            int n = fs.Read(buf);
            if (n <= 1)
                return ("空文件", "文件仅包含 1 字节无效数据，不含图像内容。");
            if (n >= 3 && buf[0] == 0xEF && buf[1] == 0xBF && buf[2] == 0xBD)
                return ("编码损坏", "文件头已被第三方安装包按 UTF-8 替换破坏（EF BF BD），标准看图软件与 OCR 均无法解码。");
            if (n >= 12 && buf[0] == (byte)'G' && buf[1] == (byte)'I' && buf[2] == (byte)'F' && buf[3] == (byte)'8')
            {
                for (int i = 6; i + 2 < n; i++)
                    if (buf[i] == 0xEF && buf[i + 1] == 0xBF && buf[i + 2] == 0xBD)
                        return ("编码损坏", "GIF 图像头已被第三方安装包按 UTF-8 破坏，无法解码。");
            }
            if (n >= 4 && buf[0] == 0x21 && buf[1] == 0x05 && buf[2] == 0x21 && buf[3] == 0x20)
                return ("加密资源", "第三方软件（LogiOptionsPlus）私有加密资源容器，非标准图片。");
            if (n >= 4 && buf[0] == (byte)'E' && buf[1] == (byte)'N' && buf[2] == (byte)'C' && buf[3] == (byte)'R')
                return ("加密资源", "第三方软件（腾讯会议）私有加密滤镜文件（ENCR），非标准图片。");
            if (n >= 6 && buf[0] == (byte)'S' && buf[1] == (byte)'H' && buf[2] == (byte)'A' && buf[3] == (byte)'R' && buf[4] == (byte)'P' && buf[5] == (byte)'P')
                return ("专有格式", "QQ 专有 SharpP/加密表情缓存文件，非标准图片格式。");
            if (n >= 5 && buf[0] == 0x89 && buf[1] == 0x50 && buf[2] == 0x4E && buf[3] == 0x47 && buf[4] == 0x0A)
                return ("文件损坏", "PNG 文件头换行符被破坏（缺少 0x0D 字节），数据流已损毁无法解码。");
            if (n >= 6 && (StartsAscii(buf, n, "module") || StartsAscii(buf, n, "_mz_") || StartsAscii(buf, n, "<html") || StartsAscii(buf, n, "<svg") || StartsAscii(buf, n, "<?xml")))
                return ("非图片", "文件实际内容为脚本文本，仅扩展名伪装为图片。");
            bool allZero = true;
            for (int i = 0; i < n; i++) if (buf[i] != 0) { allZero = false; break; }
            if (allZero)
                return ("全零损坏", "文件头部全为 0x00 填充字节，不含有效图像数据。");
        }
        catch { }
        return ("无法解码", "图像数据已截断、损坏、为测试用畸形样本或第三方私有加密格式，Windows 解码器无法读取。");
    }

    private static bool StartsAscii(ReadOnlySpan<byte> buf, int len, string prefix)
    {
        if (len < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
            if (char.ToLowerInvariant((char)buf[i]) != char.ToLowerInvariant(prefix[i])) return false;
        return true;
    }

    private IndexingDetailItem MakeItem(string fullPath, string? name, string ext, long size, IndexingOcrKind ocr,
        bool processing, bool completed = false, bool failed = false, string? failReason = null, string? customNote = null, long docId = 0)
    {
        string safePath = fullPath ?? string.Empty;
        string safeName = !string.IsNullOrEmpty(name) ? name : (safePath.Length > 0 ? Path.GetFileName(safePath) : string.Empty);
        string dir = safePath.Length > 0 ? (Path.GetDirectoryName(safePath) ?? string.Empty) : string.Empty;
        string cleanExt = ext.TrimStart('.').ToUpperInvariant();
        if (cleanExt.Length == 0 && safeName.Length > 0)
            cleanExt = Path.GetExtension(safeName).TrimStart('.').ToUpperInvariant();
        return new IndexingDetailItem
        {
            Id = Interlocked.Increment(ref _nextId),
            DocId = docId,
            Key = safePath,
            Name = safeName,
            Dir = dir,
            FullPath = safePath,
            Ext = cleanExt,
            Size = Math.Max(0, size),
            Ocr = ocr,
            Note = customNote ?? DescribeOcr(cleanExt, size, ocr, completed),
            IsProcessing = processing,
            IsFailed = failed,
            FailReason = failReason ?? string.Empty,
        };
    }

    /// <summary>
    /// Seeds the pending list from discovered unindexed files + pending OCR queue.
    /// Callers pass items in forward execution order; we store them reversed so the next item
    /// consumed by workers sits at the LAST index (Count - 1) and disappears cleanly from the bottom.
    /// </summary>
    internal void SetPendingItems(IReadOnlyList<(string Path, string Name, string Ext, long Size, IndexingOcrKind Ocr)> forwardOrderItems)
    {
        lock (_gate)
        {
            _pending.Clear();
            _pendingIndex.Clear();
            int take = Math.Min(forwardOrderItems.Count, MaxPendingRows);
            for (int i = take - 1; i >= 0; i--)
            {
                var x = forwardOrderItems[i];
                if (string.IsNullOrEmpty(x.Path) || _pendingIndex.ContainsKey(x.Path)) continue;
                var item = MakeItem(x.Path, x.Name, x.Ext, x.Size, x.Ocr, processing: false);
                _pendingIndex[item.Key] = _pending.Count;
                _pending.Add(item);
            }
            _pendingVersion++;
            _activeVersion++;
        }
    }

    internal void AppendPendingItem(string path, string name, string ext, long size, IndexingOcrKind ocr)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            if (_pendingIndex.ContainsKey(path)) return;
            if (_pending.Count >= MaxPendingRows) return;
            var item = MakeItem(path, name, ext, size, ocr, processing: false);
            _pendingIndex[item.Key] = _pending.Count;
            _pending.Add(item);
            _pendingVersion++;
            _activeVersion++;
        }
    }

    internal void BeginItem(string path, string name, string ext, long size, IndexingOcrKind ocr)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            RemovePendingLocked(path);
            for (int i = 0; i < _active.Count; i++)
            {
                if (string.Equals(_active[i].Key, path, StringComparison.OrdinalIgnoreCase))
                {
                    var existing = _active[i];
                    if (i != 0)
                    {
                        _active.RemoveAt(i);
                        _active.Insert(0, existing);
                        _activeVersion++;
                    }
                    return;
                }
            }
            var item = MakeItem(path, name, ext, size, ocr, processing: true);
            _active.Insert(0, item);
            if (_active.Count > 64) _active.RemoveAt(_active.Count - 1);
            _activeVersion++;
        }
    }

    internal void CompleteItem(string path, string name, string ext, long size, IndexingOcrKind ocr, bool succeeded)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            bool removedActive = false;
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_active[i].Key, path, StringComparison.OrdinalIgnoreCase))
                {
                    _active.RemoveAt(i);
                    removedActive = true;
                }
            }
            RemovePendingLocked(path);

            if (succeeded)
            {
                var finished = MakeItem(path, name, ext, size, ocr, processing: false, completed: true);
                // Keep top 6 recent completions while indexing is running so Tab 1 never flashes empty
                // in the 1-2 ms gap between workers; ClearActive() clears _recentDone cleanly once idle.
                for (int i = _recentDone.Count - 1; i >= 0; i--)
                    if (string.Equals(_recentDone[i].Key, path, StringComparison.OrdinalIgnoreCase))
                        _recentDone.RemoveAt(i);
                _recentDone.Insert(0, finished);
                if (_recentDone.Count > MaxRecentInActiveTab)
                    _recentDone.RemoveAt(_recentDone.Count - 1);

                // Done tab: strictly append to the bottom so earlier visible rows NEVER shift.
                if (_doneKeys.Add(finished.Key) && _done.Count < MaxLiveDoneRows)
                {
                    _done.Add(finished);
                    _doneVersion++;
                }
                if (ocr != IndexingOcrKind.None && _doneOcrKeys.Add(finished.Key) && _doneOcr.Count < MaxLiveDoneRows)
                {
                    _doneOcr.Add(finished);
                    _doneOcrVersion++;
                }
            }

            if (removedActive || succeeded) _activeVersion++;
        }
    }

    internal void ClearActive()
    {
        lock (_gate)
        {
            if (_active.Count == 0 && _recentDone.Count == 0) return;
            _active.Clear();
            _recentDone.Clear();
            _activeVersion++;
        }
    }

    internal void ClearPending()
    {
        lock (_gate)
        {
            if (_pending.Count == 0) return;
            _pending.Clear();
            _pendingIndex.Clear();
            _pendingVersion++;
            _activeVersion++;
        }
    }

    internal void InvalidateFailedCache()
    {
        lock (_gate)
        {
            _failedSeeded = false;
            _failedSeededInvalidCount = -1;
        }
    }

    internal void RemoveFailedAndQueuePending(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            IndexingDetailItem? removed = null;
            for (int i = _failed.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_failed[i].Key, path, StringComparison.OrdinalIgnoreCase))
                {
                    removed = _failed[i];
                    _failed.RemoveAt(i);
                    break;
                }
            }
            if (removed != null && !_pendingIndex.ContainsKey(path))
            {
                var ocr = ClassifyOcr(removed.Ext, removed.Size, true);
                var queued = MakeItem(removed.FullPath, removed.Name, removed.Ext, removed.Size, ocr, processing: false, docId: removed.DocId);
                _pendingIndex[queued.Key] = _pending.Count;
                _pending.Add(queued);
            }
            _failedSeeded = false;
            _pendingVersion++;
        }
    }

    internal void PromotePending(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        lock (_gate)
        {
            if (_pendingIndex.TryGetValue(path, out int idx) && idx >= 0 && idx < _pending.Count)
            {
                var item = _pending[idx];
                if (idx != _pending.Count - 1)
                {
                    _pending.RemoveAt(idx);
                    _pending.Add(item);
                    RebuildPendingIndexLocked(idx);
                    _pendingVersion++;
                }
            }
        }
        _priorityQueue.Enqueue(path);
    }

    internal bool TryDequeuePriority(out string path) => _priorityQueue.TryDequeue(out path!);

    private void RemovePendingLocked(string key)
    {
        if (!_pendingIndex.TryGetValue(key, out int idx)) return;
        _pendingIndex.Remove(key);
        int last = _pending.Count - 1;
        if (idx == last)
        {
            _pending.RemoveAt(last);
        }
        else if (idx >= 0 && idx < last)
        {
            _pending.RemoveAt(idx);
            RebuildPendingIndexLocked(idx);
        }
        _pendingVersion++;
        _activeVersion++;
    }

    private void RebuildPendingIndexLocked(int from)
    {
        for (int i = from; i < _pending.Count; i++)
            _pendingIndex[_pending[i].Key] = i;
    }

    /// <summary>
    /// Lazily seeds Done (initial page), Pending (ocr_pending), and Unreadable Failed (ocr_failed)
    /// from SQLite so the floating details window always reflects real persisted counts and items.
    /// </summary>
    internal void EnsureSeeded(ContentIndexService content, IndexEngine engine)
    {
        bool needDone, needPending, needFailed;
        long invalidNow = content.InvalidOcr;
        lock (_gate)
        {
            needDone = !_doneSeeded && _done.Count == 0;
            needPending = _pending.Count == 0 && content.PendingOcr > 0;
            needFailed = !_failedSeeded || _failedSeededInvalidCount != invalidNow;
        }
        if (!needDone && !needPending && !needFailed) return;
        if (!content.HasIndex) return;

        try
        {
            using var cn = new SqliteConnection($"Data Source={content.DbPath};Mode=ReadOnly;Pooling=False");
            cn.Open();

            if (needDone)
            {
                var (rows, minId, hasMore) = ReadDonePage(cn, engine, long.MaxValue, InitialDonePageSize, ocrOnly: false);
                lock (_gate)
                {
                    if (!_doneSeeded)
                    {
                        _doneSeeded = true;
                        _doneMinDocId = minId;
                        _doneHasMore = hasMore;
                        var existingLive = _done.ToList();
                        _done.Clear();
                        _doneKeys.Clear();
                        foreach (var item in rows)
                            if (_doneKeys.Add(item.Key)) _done.Add(item);
                        foreach (var item in existingLive)
                            if (_doneKeys.Add(item.Key) && _done.Count < MaxManualDoneRows) _done.Add(item);
                        _doneVersion++;
                    }
                }
            }

            if (needPending)
            {
                var ocrItems = new List<(string Path, string Name, string Ext, long Size, IndexingOcrKind Ocr)>();
                using var cmd = cn.CreateCommand();
                cmd.CommandText = "SELECT p.vol, p.frn, p.path, d.ext, d.size FROM ocr_pending p " +
                    "LEFT JOIN docs d ON d.vol=p.vol AND d.frn=p.frn " +
                    $"ORDER BY p.retry_after, p.vol, p.frn LIMIT {MaxPendingRows}";
                using var rd = cmd.ExecuteReader();
                while (rd.Read())
                {
                    string volStr = rd.GetString(0);
                    long frn = rd.GetInt64(1);
                    string path = rd.IsDBNull(2) ? "" : rd.GetString(2);
                    string ext = rd.IsDBNull(3) ? "" : rd.GetString(3);
                    long size = rd.IsDBNull(4) ? 0 : rd.GetInt64(4);
                    string name = "";
                    if (volStr.Length > 0 && engine.GetVolume(volStr[0]) is { } vol)
                    {
                        lock (vol)
                        {
                            if (vol.TryGetIndex(frn, out int idx) && (uint)idx < (uint)vol.Count)
                            {
                                path = vol.GetPath(idx);
                                name = vol.GetName(idx);
                                if (size <= 0) size = vol.Nodes[idx].Size;
                            }
                        }
                    }
                    if (string.IsNullOrEmpty(path)) continue;
                    if (size <= 0) { try { size = new FileInfo(path).Length; } catch { } }
                    if (string.IsNullOrEmpty(name)) name = Path.GetFileName(path);
                    if (string.IsNullOrEmpty(ext)) ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
                    ocrItems.Add((path, name, ext, size, ClassifyOcr(ext, size, true)));
                }
                if (ocrItems.Count > 0)
                {
                    lock (_gate)
                    {
                        if (_pending.Count == 0)
                        {
                            for (int i = ocrItems.Count - 1; i >= 0; i--)
                            {
                                var x = ocrItems[i];
                                if (_pendingIndex.ContainsKey(x.Path)) continue;
                                var item = MakeItem(x.Path, x.Name, x.Ext, x.Size, x.Ocr, processing: false);
                                _pendingIndex[item.Key] = _pending.Count;
                                _pending.Add(item);
                            }
                            _pendingVersion++;
                        }
                    }
                }
            }

            if (needFailed)
            {
                var failedRows = new List<IndexingDetailItem>();
                if (invalidNow > 0)
                {
                    using var cmd = cn.CreateCommand();
                    cmd.CommandText = "SELECT d.id, d.vol, d.frn, d.ext, d.size, f.issue FROM ocr_failed f " +
                        "INNER JOIN docs d ON d.id=f.doc WHERE f.issue IN (1, 3) " +
                        $"ORDER BY f.issue DESC, d.size DESC LIMIT {MaxFailedRows}";
                    using var rd = cmd.ExecuteReader();
                    while (rd.Read())
                    {
                        long docId = rd.GetInt64(0);
                        string volStr = rd.GetString(1);
                        long frn = rd.GetInt64(2);
                        string ext = rd.GetString(3);
                        long size = rd.GetInt64(4);
                        int issue = rd.GetInt32(5);
                        if (volStr.Length == 0 || engine.GetVolume(volStr[0]) is not { } vol) continue;
                        string path, name;
                        lock (vol)
                        {
                            if (!vol.TryGetIndex(frn, out int idx) || (uint)idx >= (uint)vol.Count) continue;
                            path = vol.GetPath(idx);
                            name = vol.GetName(idx);
                            if (size <= 0) size = vol.Nodes[idx].Size;
                        }
                        if (string.IsNullOrEmpty(path)) continue;
                        var (tag, detail) = DiagnoseUnreadableFile(path, size, issue);
                        var ocr = ClassifyOcr(ext, size, true);
                        failedRows.Add(MakeItem(path, name, ext, size, ocr,
                            processing: false, completed: false, failed: true,
                            failReason: tag, customNote: detail, docId: docId));
                    }
                }
                lock (_gate)
                {
                    _failed.Clear();
                    _failed.AddRange(failedRows);
                    _failedSeeded = true;
                    _failedSeededInvalidCount = invalidNow;
                    _pendingVersion++;
                }
            }
        }
        catch { }
    }

    internal int LoadMoreDone(ContentIndexService content, IndexEngine engine, int batchSize, bool ocrOnly)
    {
        if (!content.HasIndex) return 0;
        long cursor;
        lock (_gate)
        {
            if (ocrOnly)
            {
                if (_doneOcrSeeded && (!_doneOcrHasMore || _doneOcr.Count >= MaxManualDoneRows)) return 0;
                cursor = _doneOcrSeeded ? _doneOcrMinDocId : long.MaxValue;
            }
            else
            {
                if (_doneSeeded && (!_doneHasMore || _done.Count >= MaxManualDoneRows)) return 0;
                cursor = _doneSeeded ? _doneMinDocId : long.MaxValue;
            }
        }

        try
        {
            using var cn = new SqliteConnection($"Data Source={content.DbPath};Mode=ReadOnly;Pooling=False");
            cn.Open();
            int take = Math.Clamp(batchSize, 100, 10_000);
            var (rows, minId, hasMore) = ReadDonePage(cn, engine, cursor, take, ocrOnly);
            int added = 0;
            lock (_gate)
            {
                if (ocrOnly)
                {
                    _doneOcrSeeded = true;
                    _doneOcrMinDocId = Math.Min(_doneOcrMinDocId, minId);
                    _doneOcrHasMore = hasMore && _doneOcr.Count + rows.Count < MaxManualDoneRows;
                    foreach (var item in rows)
                    {
                        if (_doneOcrKeys.Add(item.Key) && _doneOcr.Count < MaxManualDoneRows)
                        {
                            _doneOcr.Add(item);
                            added++;
                        }
                    }
                    _doneOcrVersion++;
                }
                else
                {
                    _doneSeeded = true;
                    _doneMinDocId = Math.Min(_doneMinDocId, minId);
                    _doneHasMore = hasMore && _done.Count + rows.Count < MaxManualDoneRows;
                    foreach (var item in rows)
                    {
                        if (_doneKeys.Add(item.Key) && _done.Count < MaxManualDoneRows)
                        {
                            _done.Add(item);
                            added++;
                        }
                    }
                    _doneVersion++;
                }
            }
            return added;
        }
        catch { return 0; }
    }

    private (List<IndexingDetailItem> Rows, long MinId, bool HasMore) ReadDonePage(
        SqliteConnection cn, IndexEngine engine, long beforeDocId, int limit, bool ocrOnly)
    {
        var rows = new List<IndexingDetailItem>(limit);
        long minId = beforeDocId;
        int fetched = 0;
        using var cmd = cn.CreateCommand();
        string where = ocrOnly
            ? (beforeDocId < long.MaxValue ? "WHERE ocr_rev > 0 AND id < @before" : "WHERE ocr_rev > 0")
            : (beforeDocId < long.MaxValue ? "WHERE id < @before" : "");
        cmd.CommandText = $"SELECT id, vol, frn, ext, size, ocr_rev FROM docs {where} ORDER BY id DESC LIMIT {limit + 1}";
        if (beforeDocId < long.MaxValue) cmd.Parameters.AddWithValue("@before", beforeDocId);
        using var rd = cmd.ExecuteReader();
        while (rd.Read())
        {
            fetched++;
            if (fetched > limit) break;
            long id = rd.GetInt64(0);
            if (id < minId) minId = id;
            string volStr = rd.GetString(1);
            long frn = rd.GetInt64(2);
            string ext = rd.GetString(3);
            long size = rd.GetInt64(4);
            int ocrRev = rd.GetInt32(5);
            if (volStr.Length == 0 || engine.GetVolume(volStr[0]) is not { } vol) continue;
            string path, name;
            lock (vol)
            {
                if (!vol.TryGetIndex(frn, out int idx) || (uint)idx >= (uint)vol.Count) continue;
                path = vol.GetPath(idx);
                name = vol.GetName(idx);
                if (size <= 0) size = vol.Nodes[idx].Size;
            }
            if (string.IsNullOrEmpty(path)) continue;
            var ocr = ocrRev > 0 ? ClassifyOcr(ext, size, true) : IndexingOcrKind.None;
            rows.Add(MakeItem(path, name, ext, size, ocr, processing: false, completed: true, docId: id));
        }
        return (rows, minId, fetched > limit);
    }

    internal IndexingDetailSnapshot Capture(ContentIndexService content, IndexService service,
        long lastActiveVer, long lastDoneVer, long lastPendingVer, long lastDoneOcrVer = -1)
    {
        bool running = content.IsIndexingActive(service);
        bool paused = content.ProgressEstimate?.Paused == true;
        double rate = content.ProgressEstimate?.ItemsPerSecond ?? 0;
        long doneTotal = content.IndexedDocs;
        long queuedPending = content.PendingTotal;
        long invalidCount = content.InvalidOcr;

        lock (_gate)
        {
            List<IndexingDetailItem> activeAndRecent = [];
            int displayActiveCount = _active.Count;
            if (_activeVersion != lastActiveVer)
            {
                if (_active.Count > 0 || running)
                {
                    int upcomingCap = Math.Min(_pending.Count, MaxActiveQueuePreview);
                    activeAndRecent = new List<IndexingDetailItem>(_active.Count + upcomingCap);
                    var seenActive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var a in _active)
                    {
                        seenActive.Add(a.Key);
                        activeAndRecent.Add(a);
                    }
                    // List upcoming items in execution order (_pending tail to head) right below active rows.
                    int syntheticLead = (running && _active.Count == 0) ? Math.Min(3, upcomingCap) : 0;
                    int addedUpcoming = 0;
                    for (int i = _pending.Count - 1; i >= 0 && addedUpcoming < upcomingCap; i--)
                    {
                        var p = _pending[i];
                        if (!seenActive.Add(p.Key)) continue;
                        if (addedUpcoming < syntheticLead)
                        {
                            activeAndRecent.Add(new IndexingDetailItem
                            {
                                Id = p.Id, DocId = p.DocId, Key = p.Key, Name = p.Name, Dir = p.Dir,
                                FullPath = p.FullPath, Ext = p.Ext, Size = p.Size, Ocr = p.Ocr,
                                Note = p.Note, IsProcessing = true, IsFailed = false, FailReason = string.Empty,
                            });
                            displayActiveCount++;
                        }
                        else
                        {
                            activeAndRecent.Add(p);
                        }
                        addedUpcoming++;
                    }
                }
            }
            else if (running && _active.Count == 0 && _pending.Count > 0)
            {
                displayActiveCount = Math.Min(3, _pending.Count);
            }
            List<IndexingDetailItem> doneList = _doneVersion != lastDoneVer ? new List<IndexingDetailItem>(_done) : [];
            List<IndexingDetailItem> doneOcrList = _doneOcrVersion != lastDoneOcrVer ? new List<IndexingDetailItem>(_doneOcr) : [];
            List<IndexingDetailItem> pendingList = [];
            if (_pendingVersion != lastPendingVer)
            {
                // Real pending items waiting to be indexed ALWAYS appear FIRST (top),
                // disappearing strictly from the tail of _pending without shifting earlier rows.
                // Already-known unreadable/corrupt/encrypted items (_failed) ALWAYS sit at the VERY END!
                pendingList = new List<IndexingDetailItem>(_pending.Count + _failed.Count);
                pendingList.AddRange(_pending);
                pendingList.AddRange(_failed);
            }

            long combinedPending = Math.Max(queuedPending + invalidCount, _pending.Count + _failed.Count);

            return new IndexingDetailSnapshot
            {
                ActiveVersion = _activeVersion,
                DoneVersion = _doneVersion,
                DoneOcrVersion = _doneOcrVersion,
                PendingVersion = _pendingVersion,
                ActiveCount = displayActiveCount,
                DoneTotal = doneTotal,
                PendingQueuedCount = queuedPending,
                InvalidCount = invalidCount,
                PendingTotal = combinedPending,
                DoneHasMore = _doneHasMore,
                DoneOcrHasMore = !_doneOcrSeeded || _doneOcrHasMore,
                ItemsPerSecond = running && !paused ? rate : 0,
                IsRunning = running,
                IsPaused = paused,
                ActiveAndRecent = activeAndRecent,
                Done = doneList,
                DoneOcr = doneOcrList,
                Pending = pendingList,
            };
        }
    }
}
