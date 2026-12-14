using DiskAtlas.Infra;
using System.Diagnostics;
using Microsoft.Win32.SafeHandles;
using DiskAtlas.Core.Ntfs;
using DiskAtlas.Core.Volume;

namespace DiskAtlas.Core;

public enum VolumeAccess
{
    Unknown,
    Full,
    Limited,
    Degraded,
    NoPermission,
    Unsupported,
}

public enum IndexMode
{
    None,
    Mft,
    UsnEnum,
    DirectoryScan,
}

public sealed class VolumeInfo
{
    public char Letter = 'C';
    public string Root = @"C:\";
    public string Label = string.Empty;
    public string FileSystem = string.Empty;
    public uint Serial;
    public ulong TotalBytes;
    public ulong FreeBytes;
    public bool IsNtfs;
    public bool IsFixed;
    public bool IsNetwork;
    public bool IsRemovable;
    public VolumeAccess Access = VolumeAccess.Unknown;
    public string AccessReason = string.Empty;
    public IndexMode Mode = IndexMode.None;
    public long JournalId;
    public long NextUsn;
    public long LowestValidUsn;
    public int NodeCount;
    public DateTime LastFullBuildUtc;
    public DateTime LastSyncUtc;
    public bool Indexed;

    public string DisplayName => IsFixed || !string.IsNullOrEmpty(Label)
        ? $"{Letter}: {Label}".TrimEnd()
        : $"{Letter}: [{FileSystem}]";
}

public sealed class VolumeManager
{
    private readonly IndexEngine _engine;
    internal string? SnapshotPath { get; set; }
    internal bool NeedsCheckpoint { get; set; }
    private readonly int _maxMftRecords;

    // Volume handles are cached per root: reopening every tick is costly and clashes with AV scans;
    // failures invalidate the entry so the next tick reopens it.
    private readonly Dictionary<string, UsnJournal> _journalCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns the cached handle, reopening it when missing or stale.</summary>
    private UsnJournal GetCachedJournal(string root)
    {
        if (_journalCache.TryGetValue(root, out var cached) && cached.IsOpen)
        {
            return cached;
        }
        if (_journalCache.TryGetValue(root, out var stale))
        {
            stale.Dispose();
            _journalCache.Remove(root);
        }
        var fresh = UsnJournal.TryOpen(root, writeAccess: false);
        if (fresh.IsOpen)
        {
            _journalCache[root] = fresh;
        }
        else
        {
            fresh.Dispose();
            return UsnJournal.TryOpen(root, writeAccess: false);   // Return an instance that carries the error; callers read LastError
        }
        return fresh;
    }

    /// <summary>Drops cached handles so the next access reopens them.</summary>
    internal void InvalidateJournalCache(string? root = null)
    {
        if (root is null)
        {
            foreach (var j in _journalCache.Values) j.Dispose();
            _journalCache.Clear();
        }
        else if (_journalCache.Remove(root, out var j))
        {
            j.Dispose();
        }
    }

    public VolumeManager(IndexEngine engine, IFileSystemProbe probe, int maxMftRecords = 4_000_000)
    {
        _engine = engine;
        Probe = probe;
        _maxMftRecords = maxMftRecords;
    }

    public IFileSystemProbe Probe { get; }

    public List<VolumeInfo> Volumes { get; } = new();

    public List<VolumeInfo> Discover(IEnumerable<char>? restrictToLetters = null)
    {
        Volumes.Clear();
        HashSet<char>? restrict = restrictToLetters is null
            ? null
            : new HashSet<char>(restrictToLetters.Select(char.ToUpperInvariant));

        var letters = new List<char>();
        for (int i = 0; i < 26; i++)
        {
            letters.Add((char)('A' + i));
        }

        foreach (var letter in letters)
        {
            if (restrict is not null && !restrict.Contains(letter))
            {
                continue;
            }

            string root = letter + ":\\";
            if (!Directory.Exists(root))
            {
                continue;
            }

            var info = new VolumeInfo { Letter = letter, Root = root };
            try
            {
                var drive = new DriveInfo(root);
                if (!drive.IsReady)
                {
                    info.Access = VolumeAccess.Unsupported;
                    info.AccessReason = "卷未就绪（未挂载或已锁定）";
                    info.IsRemovable = drive.DriveType == DriveType.Removable;
                    info.IsNetwork = drive.DriveType == DriveType.Network;
                    Volumes.Add(info);
                    continue;
                }

                info.FileSystem = drive.DriveFormat;
                info.Label = string.IsNullOrEmpty(drive.VolumeLabel) ? drive.Name : drive.VolumeLabel;
                info.TotalBytes = (ulong)drive.TotalSize;
                info.FreeBytes = (ulong)drive.AvailableFreeSpace;
                info.IsNtfs = string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
                info.IsFixed = drive.DriveType == DriveType.Fixed;
                info.IsRemovable = drive.DriveType == DriveType.Removable;
                info.IsNetwork = drive.DriveType == DriveType.Network;
                info.Access = VolumeAccess.Unknown;
            }
            catch (Exception ex)
            {
                info.Access = VolumeAccess.Unsupported;
                info.AccessReason = "无法读取卷信息：" + ex.Message;
            }

            Volumes.Add(info);
        }

        return Volumes;
    }

    public bool TryOpenVolume(VolumeInfo vol, bool createJournalIfMissing)
    {
        if (Directory.Exists(vol.Root) == false)
        {
            vol.Access = VolumeAccess.Unsupported;
            vol.AccessReason = "卷不存在或未挂载";
            return false;
        }

        if (!vol.IsNtfs)
        {
            vol.Access = VolumeAccess.Unsupported;
            vol.AccessReason = $"文件系统 {vol.FileSystem} 不支持 USN Journal/MFT";
            return false;
        }

        using var journal = UsnJournal.TryOpen(vol.Root, writeAccess: false);
        if (!journal.IsOpen)
        {
            vol.Access = VolumeAccess.NoPermission;
            vol.AccessReason = DescribeError(journal.LastError);
            return false;
        }

        if (journal.Query(out var data, out var queryError))
        {
            vol.JournalId = (long)data.UsnJournalId;
            vol.LowestValidUsn = data.LowestValidUsn;
            if (vol.NextUsn <= 0)
            {
                vol.NextUsn = data.NextUsn;
            }
            vol.Access = VolumeAccess.Full;
            return true;
        }

        if (createJournalIfMissing)
        {
            using var writable = UsnJournal.TryOpen(vol.Root, writeAccess: true);
            if (!writable.IsOpen)
            {
                vol.Access = VolumeAccess.NoPermission;
                vol.AccessReason = DescribeError(writable.LastError);
                return false;
            }

            if (writable.Create(64L * 1024 * 1024, 1024 * 1024, out var createError))
            {
                if (writable.Query(out var created, out _))
                {
                    vol.JournalId = (long)created.UsnJournalId;
                    vol.LowestValidUsn = created.LowestValidUsn;
                    vol.NextUsn = created.NextUsn;
                }
                vol.Access = VolumeAccess.Full;
                vol.AccessReason = "已创建 USN Journal";
                return true;
            }

            vol.Access = VolumeAccess.NoPermission;
            vol.AccessReason = "创建 USN Journal 失败：" + DescribeError(createError);
            return false;
        }

        vol.Access = VolumeAccess.Unsupported;
        vol.AccessReason = DescribeError(queryError);
        return false;
    }

    private static string DescribeError(uint error)
    {
        return error switch
        {
            Native.Win32.ERROR_ACCESS_DENIED => "拒绝访问（需要管理员权限）",
            Native.Win32.ERROR_NOT_READY => "设备未就绪",
            Native.Win32.ERROR_JOURNAL_NOT_ACTIVE => "卷上没有活动的 USN Journal",
            Native.Win32.ERROR_JOURNAL_DELETE_IN_PROGRESS => "USN Journal 正在被删除",
            _ => Native.Win32.Message(error) + $" (0x{error:X8})",
        };
    }

    /// <summary>Builds a full index (MFT first, USN enumeration as fallback); null on failure.</summary>
    public VolumeIndex? BuildFull(
        VolumeInfo vol,
        IProgress<double>? progress,
        CancellationToken ct,
        ICollection<string>? excludedDirectories = null)
    {
        using var journal = UsnJournal.TryOpen(vol.Root, writeAccess: false);
        if (!journal.IsOpen)
        {
            vol.Access = VolumeAccess.NoPermission;
            vol.AccessReason = DescribeError(journal.LastError);
            return null;
        }

        if (!journal.Query(out var data, out var queryError))
        {
            if (TryOpenVolume(vol, createJournalIfMissing: true))
            {
                journal.Query(out data, out _);
            }
            else
            {
                vol.Access = VolumeAccess.Unsupported;
                vol.AccessReason = "查询 USN Journal 失败：" + DescribeError(queryError);
                return null;
            }
        }

        vol.JournalId = (long)data.UsnJournalId;
        vol.LowestValidUsn = data.LowestValidUsn;
        vol.NextUsn = data.NextUsn;

        var index = new VolumeIndex
        {
            Letter = vol.Letter,
            Root = vol.Root,
            Serial = vol.Serial,
            FileSystem = vol.FileSystem,
            JournalId = vol.JournalId,
            NextUsn = 0,

            // Both full-build paths store 32-bit attributes, so this volume's schema is v5; incremental sync never changes it.
            AttributeSchema = 5,
        };

        SafeFileHandle? handle = journal.Handle;
        var reader = handle is null ? null : NtfsReader.TryCreate(handle);
        if (reader is not null && reader.RecordCount > 0)
        {
            long scanned = 0;
            int capacity=(int)Math.Min(4_000_000,reader.RecordCount);
            index.Nodes.Capacity = capacity;
            index.Names.Capacity = capacity;
            try
            {
                scanned = reader.ReadRecords(
                    visitor: (ref MftRecord record) => AddMftRecord(index, ref record),
                    progress: progress,
                    ct: ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                index.Nodes.Clear();
                index.Names.Clear();
                index.FrnToIndex.Clear();
                scanned = 0;
                Infra.Log.Current.Warn($"{vol.Root} MFT 读取异常，改用 USN 枚举：{ex.Message}");
            }

            if (!ct.IsCancellationRequested && index.Nodes.Count > 0)
            {
                // Drop DOS short-name duplicates before resolving paths, or children attach to removed entries.
                index.RebuildFrnIndex();
                IndexEngine.DropShortNameDuplicates(index);
                IndexEngine.ResolveNewVolume(index);
                ct.ThrowIfCancellationRequested();
                if (excludedDirectories is { Count: > 0 })
                {
                    int removed = IndexEngine.RemoveExcluded(index, excludedDirectories);
                    if (removed > 0)
                    {
                        Infra.Log.Current.Info($"{vol.Root} 已按排除列表移除 {removed:N0} 项");
                    }
                }

                index.NextUsn = data.NextUsn;
                index.JournalId = vol.JournalId;
                index.LastFullBuildUtc = DateTime.UtcNow;
                index.LastSyncUtc = DateTime.UtcNow;
                vol.Mode = IndexMode.Mft;
                vol.Access = VolumeAccess.Full;
                vol.AccessReason = $"NTFS MFT 直读（{reader.RunCount} 个片段，扫描 {scanned:N0} 条记录）";
                vol.NodeCount = index.Count;
                return index;
            }

            Infra.Log.Current.Warn($"{vol.Root} MFT 直读未得到有效记录（扫描 {scanned} 条），降级为 USN 枚举");
        }

        return BuildFromUsnEnum(journal, vol, index, progress, ct, excludedDirectories);
    }

    /// <summary>Skips real NTFS metadata only; other root $ directories ($Recycle.Bin, $WinREAgent) are real and must stay.</summary>
    private static bool IsNtfsMetadata(string name, long parentFrn)
    {
        if (name.Length == 0 || name[0] != '$')
        {
            return false;
        }

        foreach (var metafile in NtfsMetafiles)
        {
            if (name.Equals(metafile, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        // Remaining root-level $ entries are real directories; $Extend children go because their parent is not indexed.
        return !IndexEngine.IsRootFrn(parentFrn);
    }

    private static readonly string[] NtfsMetafiles =
    {
        "$MFT", "$MFTMirr", "$LogFile", "$Volume", "$AttrDef", "$Bitmap",
        "$Boot", "$BadClus", "$Secure", "$UpCase", "$Extend",
    };

    private static void AddMftRecord(VolumeIndex index, ref MftRecord record)
    {
        string name = record.PrimaryName ?? string.Empty;
        if (string.IsNullOrEmpty(name) || IsNtfsMetadata(name, record.ParentFrn))
        {
            return;
        }

        bool isDir = record.IsDirectory;
        var flags = NodeFlags.None;
        var flags2 = NodeFlags2.None;
        if (isDir)
        {
            flags |= NodeFlags.IsDirectory;
        }
        if (record.DataSize.HasValue && !isDir)
        {
            flags |= NodeFlags.SizeKnown;
        }
        NodeFlagMap.Apply(record.DosAttributes, ref flags, ref flags2);
        if (isDir)
        {
            flags |= NodeFlags.IsDirectory;
        }

        var node = new FileNode
        {
            Frn = record.Frn,
            ParentFrn = record.ParentFrn,
            Created = record.Created,
            Modified = record.Modified,
            Size = record.DataSize ?? -1,
            VolumeIndex = (byte)index.Letter,
            Flags = flags,
            Flags2 = flags2,
        };

        index.Nodes.Add(node);
        index.Names.Add(name);

        if (record.AliasNames is { Length: > 0 })
        {
            // Hard-link aliases: extra names for the same FRN, indexed as separate nodes.
            foreach (var alias in record.AliasNames)
            {
                if (string.IsNullOrEmpty(alias) || alias[0] == '$')
                {
                    continue;
                }
                var aliasNode = node;
                aliasNode.Flags |= NodeFlags.None;
                index.Nodes.Add(aliasNode);
                index.Names.Add(alias);
            }
        }
    }

    private VolumeIndex? BuildFromUsnEnum(
        UsnJournal journal,
        VolumeInfo vol,
        VolumeIndex index,
        IProgress<double>? progress,
        CancellationToken ct,
        ICollection<string>? excludedDirectories = null)
    {
        var buffer = new byte[512 * 1024];
        long startFrn = 0;
        long startUsn=vol.NextUsn;
        bool finished=false;

        for (int round = 0; round < 65536; round++)
        {
            if (ct.IsCancellationRequested)
            {
                return null;
            }

            var records = journal.EnumerateMft(startFrn, long.MaxValue, buffer, out long nextFrn);
            if (records.Count == 0 && nextFrn == 0)
            {
                if (journal.LastError is not (0 or 38)) return null;
                finished=true;
                break;
            }

            foreach (var record in records)
            {
                string name = record.Name;
                int slash = name.LastIndexOf('\\');
                string shortName = slash >= 0 ? name.Substring(slash + 1) : name;
                if (string.IsNullOrEmpty(shortName) || IsNtfsMetadata(shortName, record.ParentFrn))
                {
                    continue;
                }

                var flags = NodeFlags.None;
                var flags2 = NodeFlags2.None;
                if (record.IsDirectory)
                {
                    flags |= NodeFlags.IsDirectory;
                }
                NodeFlagMap.Apply(record.Attributes, ref flags, ref flags2);
                if (record.IsDirectory)
                {
                    flags |= NodeFlags.IsDirectory;
                }

                if (!index.FrnToIndex.ContainsKey(record.Frn))
                {
                    var node = new FileNode
                    {
                        Frn = record.Frn,
                        ParentFrn = record.ParentFrn,
                        Created = record.Timestamp,
                        Modified = record.Timestamp,
                        Size = -1,
                        VolumeIndex = (byte)index.Letter,
                        Flags = flags,
                        Flags2 = flags2,
                    };
                    index.FrnToIndex[record.Frn] = index.Nodes.Count;
                    index.Nodes.Add(node);
                    index.Names.Add(name);
                }


            }

            if (nextFrn <= startFrn) return null;
            startFrn = nextFrn;
        }

        if (!finished || index.Count==0) return null;
        index.RebuildFrnIndex();
        IndexEngine.ResolveNewVolume(index);
        if (excludedDirectories is { Count: > 0 })
        {
            IndexEngine.RemoveExcluded(index, excludedDirectories);
        }
        // Replay changes since enumeration began, including files created behind the cursor.
        index.NextUsn=startUsn;
        vol.NextUsn=startUsn;
        ct.ThrowIfCancellationRequested();
        index.LastFullBuildUtc = DateTime.UtcNow;
        index.LastSyncUtc = DateTime.UtcNow;
        vol.Mode = IndexMode.UsnEnum;
        vol.Access = VolumeAccess.Limited;
        vol.AccessReason = "MFT 原始读取不可用，已降级为 USN 枚举（文件大小需按需查询）";
        progress?.Report(100);
        return index;
    }

    public SyncResult Sync(VolumeInfo vol)
    {
        var result = new SyncResult();
        // Cached handle; the cache owns it, so no using here — InvalidateJournalCache evicts it.
        var journal = GetCachedJournal(vol.Root);
        if (!journal.IsOpen)
        {
            vol.Access = VolumeAccess.NoPermission;
            vol.AccessReason = DescribeError(journal.LastError);
            result.Error = journal.LastErrorMessage;
            return result;
        }

        if (!journal.Query(out var data, out var queryError))
        {
            // Query failure may mean a stale handle (volume removed): drop it and reopen next tick.
            InvalidateJournalCache(vol.Root);
            result.NeedsRebuild = false;
            result.Error = "USN Journal 查询暂时不可用：" + DescribeError(queryError);
            return result;
        }

        if (vol.JournalId != 0 && (long)data.UsnJournalId != vol.JournalId)
        {
            // Journal was deleted and recreated: the incremental chain is broken.
            vol.JournalId = (long)data.UsnJournalId;
            vol.NextUsn = data.NextUsn;
            result.NeedsRebuild = true;
            result.Error = "USN Journal 已被重建，索引需要全量刷新";
            return result;
        }

        if (vol.JournalId == 0)
        {
            vol.JournalId = (long)data.UsnJournalId;
        }

        // Compare FirstUsn, not LowestValidUsn: some volumes report LowestValidUsn 0 while FirstUsn is large,
        // and a stale StartUsn then makes the driver return 1181 forever.
        if (data.FirstUsn > 0 && (vol.NextUsn <= 0 || vol.NextUsn < data.FirstUsn))
        {
            long lostFrom = vol.NextUsn;
            vol.NextUsn = data.FirstUsn;
            result.NeedsRebuild = true;
            result.Error = lostFrom <= 0
                ? "索引没有可用的 USN 起点，需要全量刷新"
                : $"USN 增量起点 {lostFrom:N0} 早于日志现存最早记录 {data.FirstUsn:N0}，" +
                  $"这段 {(data.FirstUsn - lostFrom):N0} 的变更已经轮转出去了，需要全量刷新";
            // Keep going: apply what the journal still holds before the rebuild happens.
        }

        if (data.NextUsn <= vol.NextUsn)
        {
            result.UpToDate = true;
            return result;
        }

        var buffer = new byte[256 * 1024];
        var all = new List<UsnRecord>(4096);
        long pointer = vol.NextUsn;
        bool truncated = true;
        // 96 blocks is about 24 MB per tick; the old 64 fell far behind and 256 pushed private memory to 3 GB.
        const int MaxBlocksPerSync = 96;
        for (int i = 0; i < MaxBlocksPerSync; i++)
        {
            var batch = journal.ReadIncremental((long)data.UsnJournalId, pointer, buffer, out long nextPointer);
            if (batch.Count == 0 && nextPointer <= pointer)
            {
                // No progress: stop in place; jumping to the journal end silently drops every change.
                truncated = false;
                if (journal.LastError != 0)
                {
                    result.Error = $"读取 USN 增量失败：{journal.LastErrorMessage} (code {journal.LastError})";
                }

                // 1181: the start USN was already purged, so retrying in place can never succeed.
                if (journal.LastError == Native.Win32.ERROR_JOURNAL_ENTRY_DELETED)
                {
                    vol.NextUsn = data.NextUsn;
                    result.NeedsRebuild = true;
                    result.Error = "USN 增量起点已被日志轮转删除，需要全量刷新索引";
                    return result;
                }

                break;
            }

            all.AddRange(batch);
            if (nextPointer > pointer)
            {
                pointer = nextPointer;
            }

            if (pointer >= data.NextUsn)
            {
                truncated = false;
                break;
            }

            if (batch.Count == 0)
            {
                truncated = false;
                break;
            }
        }

        if (all.Count == 0 && pointer >= data.NextUsn)
        {
            vol.NextUsn = pointer;
            result.UpToDate = true;
            return result;
        }

        if (all.Count == 0)
        {
            vol.NextUsn = pointer;
            if (result.Error.Length == 0)
            {
                result.Error = truncated
                    ? "USN 增量读取无进展（已保留指针，下次继续）"
                    : string.Empty;
            }
            return result;
        }

        if (all.Count > 0)
        {
            var volumeIndex = _engine.GetVolume(vol.Letter);
            if (volumeIndex is null)
            {
                result.NeedsRebuild = true;
                return result;
            }

            // Never feed our own checkpoint/journal writes back into the next delta.
            if (SnapshotPath is { } snapshot)
            {
                string directory=Path.GetDirectoryName(snapshot) ?? "";
                string filename=Path.GetFileName(snapshot);
                if (all.All(r=>
                {
                    if (r.Name!=filename && r.Name!=filename+".tmp" && r.Name!=filename+".delta" &&
                        r.Name!="changes.log" && r.Name!="diskatlas.log") return false;
                    int p=volumeIndex.IndexOfFrn(r.ParentFrn);
                    return p>=0 && directory.Equals(volumeIndex.GetPath(p),StringComparison.OrdinalIgnoreCase);
                }))
                {
                    _engine.ApplyUsnBatch(vol.Letter,all);
                    vol.NextUsn=pointer;
                    result.UpToDate=true;
                    return result;
                }
            }

            // The watch bypass must run before ApplyUsnBatch, while deleted items can still resolve their parent path.
            // Its own try/catch: a watch failure must never break index sync.
            try
            {
                DiskAtlas.Core.Insights.WatchService.Current.OnUsnBatch(volumeIndex, all);
            }
            catch
            {
            }

            // Tag rename pairing also needs pre-apply paths (OLD/NEW name pairs).
            try
            {
                DiskAtlas.Core.Insights.TagStore.OnUsnBatch(volumeIndex, all);
            }
            catch
            {
            }

            // Path re-resolution runs inside ApplyUsnBatch under the volume lock; doing it outside races with search.
            if (!IndexStore.CommitChanges(_engine,volumeIndex,all,pointer,SnapshotPath)) NeedsCheckpoint=true;

            // Change-history bypass: writes a log only, never affects indexing.
            try
            {
                DiskAtlas.Core.Insights.TimeTravelLog.Current.Record(vol.Letter, all);
            }
            catch
            {
            }

            vol.NextUsn = pointer;
            vol.Indexed = true;
            vol.NodeCount = volumeIndex.Count;
            result.Changed = true;
        }

        vol.LastSyncUtc = DateTime.UtcNow;
        return result;
    }

    public VolumeIndex? BuildScan(
        char letter,
        string rootLabel,
        IEnumerable<string> roots,
        HashSet<string> excludedDirs,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        var scanner = new DirectoryScanner(letter, rootLabel);
        var index = scanner.Scan(roots, excludedDirs, progress, ct);
        return ct.IsCancellationRequested ? null : index;
    }

    [DebuggerDisplay("{Changed} {NeedsRebuild} {UpToDate} {Error}")]
    public sealed class SyncResult
    {
        public bool Changed { get; set; }
        public bool NeedsRebuild { get; set; }
        public bool UpToDate { get; set; }
        public string Error { get; set; } = string.Empty;
    }
}
