using System.Text;
using System.Text.Json;
using DiskAtlas.Core.Search;
using DiskAtlas.Core.Volume;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>Event kinds to watch; combinable.</summary>
[Flags]
public enum WatchKinds
{
    None = 0,

    Created = 1,

    Deleted = 2,

    Renamed = 4,

    Modified = 8,

    All = Created | Deleted | Renamed | Modified,
}

/// <summary>One watched directory, persisted in data/watches.json.</summary>
public sealed class WatchSubscription
{
    public string Path { get; set; } = string.Empty;

    public WatchKinds Kinds { get; set; } = WatchKinds.All;

    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;

    public int Hits { get; set; }
}

/// <summary>
/// Watches directories through the USN bypass stream, so events appear only when a sync batch arrives.
/// Deletions under a removed parent cannot be resolved and are skipped; Hit fires outside all locks.
/// </summary>
public sealed class WatchService
{
    /// <summary>Subscription cap; more watchers would slow every USN batch.</summary>
    public const int MaxSubscriptions = 100;

    /// <summary>Hit-count persist throttle; subscription edits write immediately.</summary>
    private const int PersistIntervalSeconds = 20;

    private static readonly Lazy<WatchService> Lazy = new(() => new WatchService());

    public static WatchService Current => Lazy.Value;

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly List<WatchSubscription> _subscriptions = new();

    /// <summary>Lower bound used by CatchUp after a restart.</summary>
    private DateTime _lastProcessedUtc = DateTime.MinValue;

    private DateTime _lastPersistUtc = DateTime.MinValue;
    private bool _loaded;
    private volatile IndexEngine? _engine;

    private WatchService()
        : this(Path.Combine(Paths.DataDir, "watches.json"))
    {
    }

    internal WatchService(string filePath)
    {
        _filePath = filePath;
    }

    internal static WatchService CreateIsolated(string filePath) => new(filePath);

    /// <summary>Fires outside the service lock and the log lock.</summary>
    public event Action<WatchSubscription, ChangeEvent>? Hit;

    /// <summary>Required by CatchUp to resolve live paths.</summary>
    public void Attach(IndexEngine engine) => _engine = engine;

    public int Count
    {
        get
        {
            EnsureLoaded();
            lock (_gate)
            {
                return _subscriptions.Count;
            }
        }
    }

    public List<WatchSubscription> List()
    {
        EnsureLoaded();
        lock (_gate)
        {
            return new List<WatchSubscription>(_subscriptions);
        }
    }

    /// <summary>Merges kinds for an existing path; returns null on invalid path or at the cap.</summary>
    public WatchSubscription? Add(string path, WatchKinds kinds = WatchKinds.All)
    {
        string normalized = NormalizePath(path);
        if (normalized.Length == 0)
        {
            return null;
        }

        if (kinds == WatchKinds.None)
        {
            kinds = WatchKinds.All;   // None would never match
        }

        EnsureLoaded();

        lock (_gate)
        {
            foreach (var existing in _subscriptions)
            {
                if (!string.Equals(existing.Path, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if ((existing.Kinds & kinds) != kinds)
                {
                    existing.Kinds |= kinds;
                    PersistLocked();
                }

                return existing;
            }

            if (_subscriptions.Count >= MaxSubscriptions)
            {
                return null;
            }

            var subscription = new WatchSubscription
            {
                Path = normalized,
                Kinds = kinds,
                AddedUtc = DateTime.UtcNow,
            };
            _subscriptions.Add(subscription);
            PersistLocked();
            return subscription;
        }
    }

    public bool Remove(string path)
    {
        string normalized = NormalizePath(path);
        if (normalized.Length == 0)
        {
            return false;
        }

        EnsureLoaded();

        lock (_gate)
        {
            int removed = _subscriptions.RemoveAll(
                s => string.Equals(s.Path, normalized, StringComparison.OrdinalIgnoreCase));
            if (removed == 0)
            {
                return false;
            }

            PersistLocked();
            return true;
        }
    }

    /// <summary>Changes kinds; None keeps the subscription but stops events.</summary>
    public bool SetKinds(string path, WatchKinds kinds)
    {
        string normalized = NormalizePath(path);
        if (normalized.Length == 0)
        {
            return false;
        }

        EnsureLoaded();

        lock (_gate)
        {
            foreach (var subscription in _subscriptions)
            {
                if (!string.Equals(subscription.Path, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (subscription.Kinds == kinds)
                {
                    return true;
                }

                subscription.Kinds = kinds;
                PersistLocked();
                return true;
            }

            return false;
        }
    }

    /// <summary>True when the path is at or under a watched folder, on separator boundaries.</summary>
    public bool IsWatched(string path)
    {
        string normalized = NormalizePath(path);
        if (normalized.Length == 0)
        {
            return false;
        }

        EnsureLoaded();

        List<WatchSubscription> snapshot;
        lock (_gate)
        {
            snapshot = new List<WatchSubscription>(_subscriptions);
        }

        foreach (var subscription in snapshot)
        {
            if (SearchEngine.IsInsideFolder(normalized, subscription.Path))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Called by VolumeManager before ApplyUsnBatch, while parents still resolve.</summary>
    public void OnUsnBatch(VolumeIndex volume, IReadOnlyList<UsnRecord> records)
    {
        if (volume is null || records is null || records.Count == 0)
        {
            return;
        }

        EnsureLoaded();

        List<WatchSubscription> subscriptions;
        lock (_gate)
        {
            subscriptions = _subscriptions.Count == 0
                ? EmptySubscriptions
                : new List<WatchSubscription>(_subscriptions);
        }

        // Advance the timestamp even with no subscriptions, or a later CatchUp replays everything.
        if (subscriptions.Count == 0)
        {
            TouchProcessed();
            return;
        }

        // Directories created in this batch are not indexed yet; map them for child lookups.
        var batchDirs = BuildBatchDirectoryMap(volume, records);

        var hits = new List<PendingHit>(8);
        foreach (var record in records)
        {
            ChangeKind? kind = Classify(record.Reason);
            if (kind is null)
            {
                continue;
            }

            WatchKinds watchKind = ToWatchKinds(kind.Value);
            if (!AnySubscriptionWants(subscriptions, watchKind))
            {
                continue;
            }

            string? itemPath = ResolveItemPath(volume, record.ParentFrn, record.Name, batchDirs);
            if (itemPath is null)
            {
                continue;
            }

            foreach (var subscription in subscriptions)
            {
                if ((subscription.Kinds & watchKind) == 0)
                {
                    continue;
                }

                if (!SearchEngine.IsInsideFolder(itemPath, subscription.Path))
                {
                    continue;
                }

                hits.Add(new PendingHit(subscription, new ChangeEvent(
                    TimeOf(record),
                    volume.Letter,
                    record.Frn,
                    record.ParentFrn,
                    record.Name ?? string.Empty,
                    kind.Value,
                    // Same 16-bit attribute field as the change log.
                    (ushort)record.Attributes)));
            }
        }

        TouchProcessed();

        if (hits.Count == 0)
        {
            return;
        }

        // Count under the lock, then invoke handlers outside it.
        lock (_gate)
        {
            foreach (var hit in hits)
            {
                hit.Subscription.Hits++;
            }
        }

        PersistThrottled();

        var handler = Hit;
        if (handler is null)
        {
            return;
        }

        foreach (var hit in hits)
        {
            try
            {
                // Never hold either lock while invoking handlers.
                handler(hit.Subscription, hit.Event);
            }
            catch (Exception ex)
            {
                Log.Current.Warn(L10n.T("目录监控命中回调失败：", "Watch notification failed: ") + ex.Message);
            }
        }
    }

    /// <summary>Counts hits missed while offline; returns only a total, no Hit callbacks.</summary>
    public int CatchUp(CancellationToken ct = default)
    {
        EnsureLoaded();

        var engine = _engine;
        List<WatchSubscription> subscriptions;
        DateTime sinceUtc;
        DateTime nowUtc = DateTime.UtcNow;

        lock (_gate)
        {
            subscriptions = new List<WatchSubscription>(_subscriptions);
            sinceUtc = _lastProcessedUtc;
        }

        if (subscriptions.Count == 0 || engine is null)
        {
            AdvanceProcessed(nowUtc);
            return 0;
        }

        if (sinceUtc == DateTime.MinValue || sinceUtc > nowUtc.AddMinutes(5))
        {
            // No baseline or the clock went backwards: start from now.
            AdvanceProcessed(nowUtc);
            return 0;
        }

        DateTime sinceLocal = sinceUtc.ToLocalTime();
        DateTime retentionFloor = DateTime.Now - ActivityHeatmap.MaxWindow;
        if (sinceLocal < retentionFloor)
        {
            sinceLocal = retentionFloor;   // the log only goes back 7 days
        }

        var perSubscription = new Dictionary<WatchSubscription, int>();
        int total = 0;
        int inspections = 0;

        TimeTravelLog.Current.StreamRecords(sinceLocal, raw =>
        {
            if ((++inspections & 0x7FF) == 0)
            {
                if (ct.IsCancellationRequested)
                {
                    return false;
                }
            }

            WatchKinds watchKind = ToWatchKinds(raw.Kind);
            bool wanted = false;
            foreach (var subscription in subscriptions)
            {
                if ((subscription.Kinds & watchKind) != 0 &&
                    VolumeMatches(subscription.Path, raw.Volume))
                {
                    wanted = true;
                    break;
                }
            }

            if (!wanted)
            {
                return true;
            }

            string? itemPath = ResolveItemPath(engine, raw.Volume, raw.ParentFrn, raw.Name);
            if (itemPath is null)
            {
                return true;
            }

            foreach (var subscription in subscriptions)
            {
                if ((subscription.Kinds & watchKind) == 0 ||
                    !VolumeMatches(subscription.Path, raw.Volume))
                {
                    continue;
                }

                if (!SearchEngine.IsInsideFolder(itemPath, subscription.Path))
                {
                    continue;
                }

                perSubscription[subscription] =
                    perSubscription.TryGetValue(subscription, out int count) ? count + 1 : 1;
                total++;
            }

            return true;
        }, provideNames: true);

        ct.ThrowIfCancellationRequested();

        if (perSubscription.Count > 0)
        {
            lock (_gate)
            {
                foreach (var (subscription, count) in perSubscription)
                {
                    subscription.Hits += count;
                }
            }
        }

        AdvanceProcessed(nowUtc);
        return total;
    }

    /// <summary>Expands variables, strips quotes and normalizes separators via PathUtil.</summary>
    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        string value = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        value = PathUtil.Normalize(value);

        // A trailing separator would defeat IsInsideFolder's boundary check.
        return value;
    }

    private void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        lock (_gate)
        {
            if (_loaded)
            {
                return;
            }

            LoadLocked();
        }
    }

    private void LoadLocked()
    {
        _loaded = true;

        try
        {
            if (!File.Exists(_filePath))
            {
                return;
            }

            var file = JsonSerializer.Deserialize<WatchFile>(
                File.ReadAllText(_filePath, Encoding.UTF8));
            if (file is null)
            {
                return;
            }

            _lastProcessedUtc = file.LastProcessedUtc.Kind == DateTimeKind.Local
                ? file.LastProcessedUtc.ToUniversalTime()
                : file.LastProcessedUtc;

            foreach (var subscription in file.Subscriptions ?? new List<WatchSubscription>())
            {
                string normalized = NormalizePath(subscription.Path);
                if (normalized.Length == 0)
                {
                    continue;
                }

                if (_subscriptions.Exists(s =>
                        string.Equals(s.Path, normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                subscription.Path = normalized;
                if (subscription.Kinds == WatchKinds.None)
                {
                    subscription.Kinds = WatchKinds.All;
                }

                if (subscription.AddedUtc == default)
                {
                    subscription.AddedUtc = DateTime.UtcNow;
                }

                _subscriptions.Add(subscription);
                if (_subscriptions.Count >= MaxSubscriptions)
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("读取目录监控配置失败：", "Could not load folder watches: ") + ex.Message);
        }
    }

    /// <summary>Caller holds _gate; write failures only log.</summary>
    private void PersistLocked()
    {
        try
        {
            string? directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var file = new WatchFile
            {
                LastProcessedUtc = _lastProcessedUtc,
                Subscriptions = _subscriptions,
            };

            File.WriteAllText(
                _filePath,
                JsonSerializer.Serialize(file, new JsonSerializerOptions { WriteIndented = true }),
                Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("保存目录监控配置失败：", "Could not save folder watches: ") + ex.Message);
        }
        finally
        {
            _lastPersistUtc = DateTime.UtcNow;
        }
    }

    private void PersistThrottled()
    {
        lock (_gate)
        {
            if ((DateTime.UtcNow - _lastPersistUtc).TotalSeconds < PersistIntervalSeconds)
            {
                return;
            }

            PersistLocked();
        }
    }

    private void AdvanceProcessed(DateTime utcNow)
    {
        lock (_gate)
        {
            _lastProcessedUtc = utcNow;
            PersistLocked();
        }
    }

    private void TouchProcessed()
    {
        lock (_gate)
        {
            _lastProcessedUtc = DateTime.UtcNow;
        }

        PersistThrottled();
    }

    private static readonly List<WatchSubscription> EmptySubscriptions = new();

    private static bool AnySubscriptionWants(List<WatchSubscription> subscriptions, WatchKinds kind)
    {
        foreach (var subscription in subscriptions)
        {
            if ((subscription.Kinds & kind) != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Non-drive-letter subscriptions skip the volume prefilter.</summary>
    private static bool VolumeMatches(string subscriptionPath, char volumeLetter) =>
        subscriptionPath.Length < 2 ||
        subscriptionPath[1] != ':' ||
        char.ToUpperInvariant(subscriptionPath[0]) == char.ToUpperInvariant(volumeLetter);

    private static string Combine(string directory, string name) =>
        directory.EndsWith('\\') ? directory + name : directory + "\\" + name;

    private static DateTime TimeOf(UsnRecord record) =>
        record.Timestamp > 0
            ? DateTime.FromFileTimeUtc(record.Timestamp).ToLocalTime()
            : DateTime.Now;

    /// <summary>Same reason mapping as TimeTravelLog.Record.</summary>
    private static ChangeKind? Classify(uint reason)
    {
        if ((reason & 0x00000200u) != 0) return ChangeKind.Deleted;           // FILE_DELETE
        if ((reason & 0x00001000u) != 0) return ChangeKind.Renamed;           // RENAME_OLD_NAME
        if ((reason & 0x00002000u) != 0) return ChangeKind.Renamed;           // RENAME_NEW_NAME
        if ((reason & 0x00000100u) != 0) return ChangeKind.Created;           // FILE_CREATE
        if ((reason & (0x00000001u | 0x00000002u | 0x00000004u)) != 0) return ChangeKind.Modified;
        return null;
    }

    private static WatchKinds ToWatchKinds(ChangeKind kind) => kind switch
    {
        ChangeKind.Created => WatchKinds.Created,
        ChangeKind.Deleted => WatchKinds.Deleted,
        ChangeKind.Renamed => WatchKinds.Renamed,
        ChangeKind.Modified => WatchKinds.Modified,
        _ => WatchKinds.None,
    };

    /// <summary>FRN to full path for directories created or renamed in this batch.</summary>
    private static Dictionary<long, string>? BuildBatchDirectoryMap(
        VolumeIndex volume, IReadOnlyList<UsnRecord> records)
    {
        Dictionary<long, string>? map = null;

        foreach (var record in records)
        {
            if ((record.Attributes & 0x0010) == 0 || string.IsNullOrEmpty(record.Name))
            {
                continue;
            }

            ChangeKind? kind = Classify(record.Reason);
            if (kind is not ChangeKind.Created and not ChangeKind.Renamed)
            {
                continue;
            }

            string? parentDirectory = null;
            if (map is not null && map.TryGetValue(record.ParentFrn, out string? fromBatch))
            {
                parentDirectory = fromBatch;
            }

            parentDirectory ??= ResolveParentDirectory(volume, record.ParentFrn);
            if (parentDirectory is null)
            {
                continue;
            }

            map ??= new Dictionary<long, string>(8);
            map[record.Frn] = Combine(parentDirectory, record.Name);
        }

        return map;
    }

    private static string? ResolveParentDirectory(VolumeIndex volume, long parentFrn)
    {
        if (parentFrn == 0 || !volume.TryGetIndex(parentFrn, out int parentIndex))
        {
            return null;
        }

        var nodes = volume.Nodes;
        if ((uint)parentIndex >= (uint)nodes.Count)
        {
            return null;
        }

        var parent = nodes[parentIndex];
        if (parent.Frn == 0 || !parent.IsDirectory)
        {
            return null;
        }

        string directory = volume.GetPath(parentIndex);
        return directory.Length == 0 ? null : directory;
    }

    private static string? ResolveItemPath(
        VolumeIndex volume, long parentFrn, string? name, Dictionary<long, string>? batchDirs)
    {
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        string? directory = null;
        if (batchDirs is not null && batchDirs.TryGetValue(parentFrn, out string? fromBatch))
        {
            directory = fromBatch;
        }

        directory ??= ResolveParentDirectory(volume, parentFrn);
        return directory is null ? null : Combine(directory, name);
    }

    private static string? ResolveItemPath(
        IndexEngine engine, char volumeLetter, long parentFrn, string? name)
    {
        if (string.IsNullOrEmpty(name) || parentFrn == 0)
        {
            return null;
        }

        var volume = engine.GetVolume(volumeLetter);
        return volume is null ? null : ResolveItemPath(volume, parentFrn, name, null);
    }

    private readonly struct PendingHit
    {
        public readonly WatchSubscription Subscription;
        public readonly ChangeEvent Event;

        public PendingHit(WatchSubscription subscription, ChangeEvent changeEvent)
        {
            Subscription = subscription;
            Event = changeEvent;
        }
    }

    private sealed class WatchFile
    {
        public DateTime LastProcessedUtc { get; set; }

        public List<WatchSubscription>? Subscriptions { get; set; }
    }
}
