using System;
using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;
using Microsoft.Data.Sqlite;
using DiskAtlas.Core.Content.Postings;
using SQLitePCL;

namespace DiskAtlas.Core.Content;
public sealed partial class ContentIndexService
{
    private sealed class TypePolicy
    {
        internal readonly ContentIndexTypeMode Mode;
        internal readonly bool Ocr;
        internal readonly string[] Custom;
        internal readonly string[] Selectable;
        internal readonly string SqlExtensions;
        private readonly HashSet<string> _custom;
        private readonly HashSet<string> _visible;
        internal TypePolicy(ContentIndexTypeMode mode, IEnumerable<string>? extensions, bool ocr)
        {
            Mode = (Enum.IsDefined(mode) ? mode : ContentIndexTypeMode.Default);
            Ocr = ocr;
            Custom = NormalizeExtensions(extensions);
            _custom = new HashSet<string>(Custom, StringComparer.OrdinalIgnoreCase);
            Selectable = ContentExtractor.Extensions.Where((string e) => Chooses(e, ContentFormats.DefaultIndexExts.Contains(e)) && (Ocr || !ContentFormats.ImageExts.Contains(e))).ToArray();
            _visible = new HashSet<string>(Selectable, StringComparer.OrdinalIgnoreCase);
            SqlExtensions = ((Selectable.Length == 0) ? "NULL" : string.Join(",", Selectable.Select((string e) => "'" + e.Replace("'", "''") + "'")));
        }

        internal bool Chooses(string extension, bool isDefault)
        {
            return Mode switch
            {
                ContentIndexTypeMode.All => true,
                ContentIndexTypeMode.Custom => _custom.Contains(extension),
                _ => isDefault,
            };
        }

        internal bool Allows(string extension)
        {
            return _visible.Contains(extension);
        }

        internal bool SameSelection(TypePolicy other)
        {
            if (Mode == other.Mode)
            {
                return Enumerable.SequenceEqual<string>(Custom, other.Custom, StringComparer.Ordinal);
            }

            return false;
        }
    }

    private sealed record ProgressSample(IndexProgressEstimate Value, long When, double StageSeconds);
    private readonly record struct StartupWork(double Files, double BodyBytes, double ParseSeconds, double ImageOcr, double DocumentOcr)
    {
        internal StartupWork Add(double weight, int group, long bytes, bool container)
        {
            long num = ((group == 0) ? 0 : Math.Clamp(bytes, 0L, 80000004L));
            double num2 = group switch
            {
                0 => 0.0005,
                1 => 0.0006 + (double)num / 167772160.0,
                2 => 0.012 + (double)num / 36700160.0,
                3 => 0.024 + (double)num / 30408704.0,
                4 => 0.006 + (double)num / 22020096.0,
                _ => 0.0012 + (double)num / 73400320.0,
            };
            return new StartupWork(Files + weight, BodyBytes + (double)num * weight, ParseSeconds + num2 * weight, ImageOcr + ((group == 0) ? weight : 0.0), DocumentOcr + (container ? weight : 0.0));
        }
    }

    private sealed record PostingExpr(int Kind, int Slot = -1, PostingExpr? Left = null, PostingExpr? Right = null)
    {
        internal bool Hit(int[] counts)
        {
            return Kind switch
            {
                0 => counts[Slot] > 0,
                1 => Left.Hit(counts) && Right.Hit(counts),
                2 => Left.Hit(counts) || Right.Hit(counts),
                3 => !Left.Hit(counts),
                _ => true,
            };
        }

        internal bool Scores(int[] counts, int target)
        {
            return Kind switch
            {
                0 => Slot == target && counts[Slot] > 0,
                1 => Hit(counts) && (Left.Scores(counts, target) || Right.Scores(counts, target)),
                2 => (Left.Hit(counts) && Left.Scores(counts, target)) || (Right.Hit(counts) && Right.Scores(counts, target)),
                _ => false,
            };
        }

        internal void CollectMust(List<int> list)
        {
            if (Kind == 0) list.Add(Slot);
            else if (Kind == 1)
            {
                Left!.CollectMust(list);
                Right!.CollectMust(list);
            }
        }
    }

    private readonly object _typePolicyGate = new object ();
    private TypePolicy _typePolicy = new TypePolicy(ContentIndexTypeMode.All, Array.Empty<string>(), ocr: true);
    private bool _typeScopePending;
    private ProgressSample? _progressSample;
    private long _progressStarted;
    private long _stageStarted;
    private int _waitForProgress;
    private long _pauseBegan;
    private long _pausedTicks;
    private readonly object _progressClockGate = new object ();
    private StableStageRate _stageSmoothing = new StableStageRate();
    private string? _progressStage;
    private long _progressUpdated;
    private bool _lastProgressWasWaiting;
    private readonly PositionProgressWork _positionRate = new PositionProgressWork();
    private long _positionDone;
    private long _positionTotal;
    private long _positionOcr;
    private long _positionBytesLeft;
    private long _flightUnits;
    private long _flightWrite;
    private double _flightTime;
    private double _flightWriteTime;
    private readonly PhaseClock _flightRate = new PhaseClock(3.9736429850260414E-08, 2097152.0);
    private readonly PhaseClock _flushRate = new PhaseClock(4.545454545454546E-08, 1000000.0);
    private int _flightSamples;
    private readonly object _postingGenerationGate = new object ();
    private NativeTokenizer? _postingQueryTokenizer;
    private PostingReader? _postingQueryReader;
    private string? _postingOpenFolder;
    private const string PostingMark = ".diskatlas-postings-generation";
    private const string PostingSchema = "CREATE TABLE IF NOT EXISTS posting_checkpoint(id INTEGER PRIMARY KEY CHECK(id=1),ready INTEGER NOT NULL,folder TEXT NOT NULL);\r\nINSERT OR IGNORE INTO posting_checkpoint VALUES(1,0,'');\r\nCREATE TRIGGER IF NOT EXISTS posting_docs_i AFTER INSERT ON docs BEGIN UPDATE posting_checkpoint SET ready=0 WHERE id=1 AND ready=1; END;\r\nCREATE TRIGGER IF NOT EXISTS posting_docs_u AFTER UPDATE ON docs BEGIN UPDATE posting_checkpoint SET ready=0 WHERE id=1 AND ready=1; END;\r\nCREATE TRIGGER IF NOT EXISTS posting_docs_d AFTER DELETE ON docs BEGIN UPDATE posting_checkpoint SET ready=0 WHERE id=1 AND ready=1; END;\r\nCREATE TRIGGER IF NOT EXISTS posting_text_i AFTER INSERT ON doc_text BEGIN UPDATE posting_checkpoint SET ready=0 WHERE id=1 AND ready=1; END;\r\nCREATE TRIGGER IF NOT EXISTS posting_text_u AFTER UPDATE ON doc_text BEGIN UPDATE posting_checkpoint SET ready=0 WHERE id=1 AND ready=1; END;\r\nCREATE TRIGGER IF NOT EXISTS posting_text_d AFTER DELETE ON doc_text BEGIN UPDATE posting_checkpoint SET ready=0 WHERE id=1 AND ready=1; END;CREATE TABLE IF NOT EXISTS posting_live(id INTEGER PRIMARY KEY CHECK(id=1), high INTEGER NOT NULL, manifest TEXT NOT NULL);\nINSERT OR IGNORE INTO posting_live VALUES(1,0,'');\nCREATE TABLE IF NOT EXISTS posting_gone(seq INTEGER PRIMARY KEY, doc INTEGER NOT NULL UNIQUE);\nCREATE TRIGGER IF NOT EXISTS posting_retire AFTER DELETE ON docs\nWHEN OLD.id <= (SELECT high FROM posting_live WHERE id=1) BEGIN\n    INSERT OR IGNORE INTO posting_gone(doc) VALUES(OLD.id);\nEND;";
    private long _retireCursor;
    private TypePolicy CurrentTypePolicy => Volatile.Read(in _typePolicy);
    public bool TypeScopePending => Volatile.Read(in _typeScopePending);

    public bool OcrEnabled
    {
        get
        {
            return CurrentTypePolicy.Ocr;
        }

        set
        {
            lock (_typePolicyGate)
            {
                TypePolicy currentTypePolicy = CurrentTypePolicy;
                if (currentTypePolicy.Ocr == value)
                {
                    return;
                }

                Volatile.Write(ref _typePolicy, new TypePolicy(currentTypePolicy.Mode, currentTypePolicy.Custom, value));
            }

            PublishTypeScope();
        }
    }

    public bool AllExtensions
    {
        get
        {
            return CurrentTypePolicy.Mode == ContentIndexTypeMode.All;
        }

        set
        {
            ApplyTypeScope(value ? ContentIndexTypeMode.All : ContentIndexTypeMode.Default, Array.Empty<string>());
        }
    }

    private static string DiscoverStage => L10n.T("匹配文件", "Matching files");
    private static string ExtractStage => L10n.T("提取正文", "Extracting text");
    private static string OcrStage => L10n.T("文字识别（OCR）", "Recognizing text (OCR)");
    private static string PositionStage => L10n.T("建立词位索引", "Building position index");
    private static string FinalStage => L10n.T("保存索引", "Saving index");

    public IndexProgressEstimate? ProgressEstimate
    {
        get
        {
            ProgressSample progressSample = Volatile.Read(in _progressSample);
            if ((object)progressSample == null)
            {
                return null;
            }

            IndexProgressEstimate value = progressSample.Value;
            bool flag = Volatile.Read(in _waitForProgress) > 0;
            bool flag2 = Stopwatch.GetElapsedTime(progressSample.When).TotalSeconds > Math.Clamp(progressSample.StageSeconds * 0.35, 6.0, 25.0);
            return value with
            {
                Paused = flag,
                Stalled = (!flag && flag2),
                Calibrating = (value.Calibrating || flag2),
                Elapsed = Stopwatch.GetElapsedTime(Interlocked.Read(in _progressStarted))
            };
        }
    }

    private long ActiveContentTicks
    {
        get
        {
            lock (_progressClockGate)
            {
                long timestamp = Stopwatch.GetTimestamp();
                return Math.Max(0L, timestamp - _progressStarted - _pausedTicks - ((_pauseBegan == 0L) ? 0 : Math.Max(0L, timestamp - _pauseBegan)));
            }
        }
    }

    private bool PositionProgressActive
    {
        get
        {
            if (_progressStage == PositionStage)
            {
                return _positionTotal > 0;
            }

            return false;
        }
    }

    private string PostingsRoot => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_dbPath)), Path.GetFileName(_dbPath).Equals("content.daidx", StringComparison.OrdinalIgnoreCase) ? "postings" : (Path.GetFileName(_dbPath) + "-postings"));

    public event Action? TypeScopeChanged;
    internal event Action? TypeScopeCommitted;
    public static string[] NormalizeExtensions(IEnumerable<string>? extensions)
    {
        if (extensions == null)
        {
            return Array.Empty<string>();
        }

        SortedSet<string> sortedSet = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string extension in extensions)
        {
            if (!string.IsNullOrWhiteSpace(extension))
            {
                string text = ExtLookup.Find(extension.AsSpan().Trim().TrimStart('.'));
                if (text != null)
                {
                    sortedSet.Add(text.ToLowerInvariant());
                }
            }
        }

        return sortedSet.ToArray();
    }

    public string[] GetSelectableExtensions()
    {
        return (string[])CurrentTypePolicy.Selectable.Clone();
    }

    internal static IEnumerable<string> IndexableExtensions(bool all, bool ocr)
    {
        return new TypePolicy(all ? ContentIndexTypeMode.All : ContentIndexTypeMode.Default, Array.Empty<string>(), ocr).Selectable;
    }

    internal bool ApplyTypeScope(ContentIndexTypeMode mode, IEnumerable<string>? extensions, bool pending = true, Action? saveChoice = null)
    {
        lock (_typePolicyGate)
        {
            TypePolicy currentTypePolicy = CurrentTypePolicy;
            TypePolicy typePolicy = new TypePolicy(mode, extensions, currentTypePolicy.Ocr);
            if (currentTypePolicy.SameSelection(typePolicy) && (!pending || TypeScopePending))
            {
                return false;
            }

            bool flag = !currentTypePolicy.SameSelection(typePolicy);
            if (!flag && pending && saveChoice != null)
            {
                return false;
            }

            Volatile.Write(ref _typeScopePending, pending);
            if (flag)
            {
                Volatile.Write(ref _typePolicy, typePolicy);
            }

            saveChoice?.Invoke();
        }

        PublishTypeScope();
        return true;
    }

    private void PublishTypeScope()
    {
        InvalidateQueries();
        try
        {
            this.TypeScopeChanged?.Invoke();
        }
        catch
        {
        }

        NotifyChanged();
    }

    private void NoteTypeScopeCommitted(TypePolicy policy)
    {
        lock (_typePolicyGate)
        {
            if (CurrentTypePolicy != policy || !TypeScopePending)
            {
                return;
            }

            Volatile.Write(ref _typeScopePending, value: false);
        }

        try
        {
            this.TypeScopeCommitted?.Invoke();
        }
        catch
        {
        }
    }

    private void BeginContentProgress(string stage, long total, double remaining)
    {
        lock (_progressClockGate)
        {
            Interlocked.Exchange(ref _progressStarted, Stopwatch.GetTimestamp());
            _pauseBegan = 0L;
            _pausedTicks = 0L;
            Volatile.Write(ref _waitForProgress, 0);
        }

        _progressStage = null;
        UpdateContentProgress(stage, 0L, total, remaining, remaining, calibrating: true, PendingOcr);
    }

    private void EndContentProgress()
    {
        Volatile.Write(ref _progressSample, null);
        Volatile.Write(ref _waitForProgress, 0);
    }

    private void MarkProgressWaiting(bool waiting)
    {
        lock (_progressClockGate)
        {
            long timestamp = Stopwatch.GetTimestamp();
            int waitForProgress = _waitForProgress;
            if (waiting)
            {
                if (waitForProgress == 0)
                {
                    _pauseBegan = timestamp;
                }

                Volatile.Write(ref _waitForProgress, waitForProgress + 1);
            }
            else if (waitForProgress > 0)
            {
                if (waitForProgress == 1)
                {
                    _pausedTicks += Math.Max(0L, timestamp - _pauseBegan);
                    _pauseBegan = 0L;
                }

                Volatile.Write(ref _waitForProgress, waitForProgress - 1);
            }
        }
    }

    private static double ColdStageSeconds(long items, double legacyEstimate)
    {
        double num = Math.Max(1.0, (double)items / 850.0);
        return StableStageRate.Bound(Math.Clamp(legacyEstimate, num * 0.55, Math.Max(6.0, num * 2.5)));
    }

    private void UpdateContentProgress(string stage, long done, long total, double remaining, double stageSeconds, bool calibrating, long pendingOcr, double? measuredRate = null)
    {
        long timestamp = Stopwatch.GetTimestamp();
        long activeContentTicks = ActiveContentTicks;
        if (_progressStage != stage)
        {
            _progressStage = stage;
            _stageStarted = activeContentTicks;
            _progressUpdated = activeContentTicks;
            _stageSmoothing = new StableStageRate();
        }

        bool flag = Volatile.Read(in _waitForProgress) > 0;
        double elapsed = ((flag || _lastProgressWasWaiting) ? 0.0 : ((double)(activeContentTicks - _progressUpdated) / (double)Stopwatch.Frequency));
        _lastProgressWasWaiting = flag;
        if (!flag || (object)Volatile.Read(in _progressSample) == null)
        {
            _progressUpdated = activeContentTicks;
            double value = stage==CleanupStage?remaining:_stageSmoothing.Update(remaining, elapsed);
            double val = (double)(activeContentTicks - _stageStarted) / (double)Stopwatch.Frequency;
            IndexProgressEstimate value2 = new IndexProgressEstimate(stage, done, total, measuredRate ?? ((double)done / Math.Max(1.0, val)), TimeSpan.FromSeconds(value), calibrating, flag, pendingOcr, Stopwatch.GetElapsedTime(_progressStarted, timestamp), Stalled: false);
            Volatile.Write(ref _progressSample, new ProgressSample(value2, timestamp, stageSeconds));
        }
    }

    private void BeginInFlightPosition()
    {
        _flightUnits = 0L;
        _flightTime = 0.0;
        _flightWrite = 0L;
        _flightWriteTime = 0.0;
    }

    private void PositionWorkInFlight(long finishedDocs, long bytes, double elapsed, long bufferedPositions, bool writing = false, long written = 0L)
    {
        if (!PositionProgressActive || (finishedDocs <= 0 && bytes <= 0 && !writing) || Volatile.Read(in _waitForProgress) > 0)
        {
            return;
        }

        long num = Math.Min(_positionTotal, _positionDone + finishedDocs);
        long num2 = _positionTotal - num;
        long num3 = Math.Max(0L, _positionBytesLeft - bytes);
        long num4 = finishedDocs * 8192 + bytes;
        long num5 = num4 - _flightUnits;
        double num6 = elapsed - _flightTime;
        if (num5 >= 524288 && num6 >= 0.18)
        {
            _flightRate.Add(num5, num6);
            _flightUnits = num4;
            _flightTime = elapsed;
            _flightSamples++;
        }

        if (writing)
        {
            if (written < _flightWrite)
            {
                _flightWrite = 0L;
                _flightWriteTime = 0.0;
            }

            if (_flightWrite > 0 && written > _flightWrite && elapsed > _flightWriteTime)
            {
                _flushRate.Add(written - _flightWrite, elapsed - _flightWriteTime);
            }

            _flightWrite = written;
            _flightWriteTime = elapsed;
        }
        else
        {
            _flightWrite = 0L;
            _flightWriteTime = 0.0;
        }

        double num7 = _positionRate.Estimate(num2, num3);
        double value = _flightRate.Seconds(num2 * 8192 + num3);
        double num8 = Math.Min(0.85, (double)_flightSamples * 0.19);
        double num9 = num7 * (1.0 - num8) + Math.Clamp(value, num7 * 0.15, num7 * 4.0) * num8 + 0.025 + _flushRate.Seconds(bufferedPositions);
        UpdateContentProgress(PositionStage, num, _positionTotal, num9, num9, _positionRate.Calibrating && _flightSamples < 3, _positionOcr);
    }

    private void RecordPositionProgress(long documents, double seconds, long rawSourceBytes = 0L, long emittedTerms = 0L)
    {
        _positionRate.Record(documents, rawSourceBytes, emittedTerms, seconds);
        if (!(_progressStage != PositionStage) && _positionTotal > 0)
        {
            _positionDone = Math.Min(_positionTotal, _positionDone + documents);
            _positionBytesLeft = Math.Max(0L, _positionBytesLeft - rawSourceBytes);
            double num = _positionRate.Estimate(_positionTotal - _positionDone, _positionBytesLeft);
            UpdateContentProgress(PositionStage, _positionDone, _positionTotal, num, num, _positionRate.Calibrating, _positionOcr);
        }
    }

    private double CheckpointSeconds()
    {
        return 0.06 + (double)WalLength() / 146800640.0;
    }

    private void BeginPositionProgress(SqliteConnection cn, long ocr = 0L)
    {
        SqliteCommand val = cn.CreateCommand();
        try
        {
            ((DbCommand)(object)val).CommandText = "SELECT COUNT(*),IFNULL(SUM(CASE WHEN EXISTS(SELECT 1 FROM doc_text t WHERE t.id=d.id) THEN MIN(MAX(d.size,0),@cap) ELSE 0 END),0) FROM docs d WHERE d.id>@last";
            val.Parameters.AddWithValue("@last", (object)_lastPublishedId);
            val.Parameters.AddWithValue("@cap", (object)80000004L);
            SqliteDataReader val2 = val.ExecuteReader();
            try
            {
                ((DbDataReader)(object)val2).Read();
                _positionTotal = ((DbDataReader)(object)val2).GetInt64(0);
                _positionBytesLeft = ((DbDataReader)(object)val2).GetInt64(1);
            }
            finally
            {
                ((IDisposable)val2)?.Dispose();
            }

            _positionDone = 0L;
            _positionOcr = ocr;
            double num = _positionRate.StartupEstimate(_positionTotal, _positionBytesLeft) + 0.2;
            UpdateContentProgress(PositionStage, 0L, _positionTotal, num, num, _positionRate.Calibrating, ocr);
            SetStatus(PositionStage);
        }
        finally
        {
            ((IDisposable)val)?.Dispose();
        }
    }

    private double EstimateFreshContent(IndexEngine index, SearchEngine search, long nodes, double fallback, CancellationToken ct)
    {
        NodeFlags nodeFlags = NodeFlags.IsDirectory | NodeFlags.IsSymlink;
        if (!search.ShowHiddenFiles)
        {
            nodeFlags |= NodeFlags.IsHidden;
        }

        if (!search.ShowSystemFiles)
        {
            nodeFlags |= NodeFlags.IsSystem;
        }

        TypePolicy currentTypePolicy = CurrentTypePolicy;
        bool ocr = currentTypePolicy.Ocr;
        List<string> list = search.IgnorePaths.ToList();
        if (!string.IsNullOrEmpty(Paths.DataDir))
        {
            list.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Paths.DataDir)) + Path.DirectorySeparatorChar);
        }

        if (list.Count > 128)
        {
            return fallback;
        }

        long timestamp = Stopwatch.GetTimestamp();
        StartupWork startupWork = default(StartupWork);
        foreach (char letter in index.Letters)
        {
            ct.ThrowIfCancellationRequested();
            VolumeIndex volume = index.GetVolume(letter);
            if (volume == null)
            {
                continue;
            }

            if (!Monitor.TryEnter(volume))
            {
                return fallback;
            }

            try
            {
                int num = Math.Min(volume.Nodes.Count, volume.Names.Count);
                int num2 = Math.Min(num, Math.Max(8, (int)(1536.0 * (double)num / (double)Math.Max(1L, nodes))));
                for (int i = 0; i < num2; i++)
                {
                    if ((i & 0x3F) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Stopwatch.GetElapsedTime(timestamp).TotalMilliseconds > 65.0)
                        {
                            return fallback;
                        }
                    }

                    int num3 = (int)((long)i * (long)num / num2);
                    int num4 = (int)((long)(i + 1) * (long)num / num2);
                    int num5 = num3 + (num4 - num3) / 2;
                    FileNode fileNode = volume.Nodes[num5];
                    if (fileNode.Frn == 0L || (fileNode.Flags & nodeFlags) != NodeFlags.None || fileNode.IsOffline || fileNode.IsEncrypted || fileNode.IsCloudPlaceholder || !ExtLookup.Accept(Path.GetExtension(volume.GetName(num5).AsSpan()).TrimStart('.'), currentTypePolicy, out var group, out var ocrContainer) || (volume.TryGetIndex(fileNode.Frn, out var index2) && index2 != num5))
                    {
                        continue;
                    }

                    if (list.Count > 0)
                    {
                        string path = volume.GetPath(num5);
                        if (list.Any((string prefix) => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                    }

                    startupWork = startupWork.Add(num4 - num3, group, fileNode.Size, ocrContainer);
                }
            }
            finally
            {
                Monitor.Exit(volume);
            }
        }

        double num6 = 0.8 + (double)nodes / 310000.0;
        if (startupWork.Files <= 0.0)
        {
            return num6 + 1.0;
        }

        double num7 = (DbExists() ? Math.Clamp((double)IndexedDocs / startupWork.Files, 0.0, 0.97) : 0.0);
        double num8 = 1.0 - num7;
        double num9 = _positionRate.StartupEstimate((long)(startupWork.Files * num8), (long)(startupWork.BodyBytes * num8));
        double num10 = (ocr ? Math.Max((double)PendingOcr * 0.16, (startupWork.ImageOcr * 0.16 + startupWork.DocumentOcr * 0.09) * num8) : 0.0);
        return num6 + Math.Max(0.0, startupWork.ParseSeconds * num8) * 0.67 + num9 + num10 + 0.2;
    }

    private static bool IsPostingFolderName(string? name)
    {
        Guid result;
        if (name != null && name.Length == 32)
        {
            return Guid.TryParseExact(name, "N", out result);
        }

        return false;
    }

    private void DeleteUnusedPostingFolders(string? keep)
    {
        if (!Directory.Exists(PostingsRoot))
        {
            return;
        }

        foreach (string item in Directory.EnumerateDirectories(PostingsRoot))
        {
            if (!Path.GetFileName(item).Equals(keep, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    DeletePostingFolder(item);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private void DeletePostingFolder(string path)
    {
        string fullPath = Path.GetFullPath(PostingsRoot);
        string fullPath2 = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(fullPath2), fullPath, StringComparison.OrdinalIgnoreCase) || !IsPostingFolderName(Path.GetFileName(fullPath2)) || !Directory.Exists(fullPath2) || (File.GetAttributes(fullPath2) & FileAttributes.ReparsePoint) != FileAttributes.None || !File.Exists(Path.Combine(fullPath2, ".diskatlas-postings-generation")) || Directory.EnumerateDirectories(fullPath2).Any())
        {
            return;
        }

        foreach (string item in Directory.EnumerateFiles(fullPath2))
        {
            if ((File.GetAttributes(item) & FileAttributes.ReparsePoint) != FileAttributes.None)
            {
                return;
            }
        }

        Directory.Delete(fullPath2, recursive: true);
    }

    private void ResetPostingReader()
    {
        PostingReader postingQueryReader = _postingQueryReader;
        NativeTokenizer postingQueryTokenizer = _postingQueryTokenizer;
        _postingQueryReader = null;
        _postingQueryTokenizer = null;
        _postingOpenFolder = null;
        _retireCursor = 0L;
        try
        {
            postingQueryReader?.Dispose();
        }
        finally
        {
            postingQueryTokenizer?.Dispose();
        }
    }

    private int PopulatePostingHits(SqliteConnection cn, SqliteTransaction tx, Recipe query, LiveView view, CancellationToken token,string cacheKey,char? volume)
    {
        Ranked[] array = Array.Empty<Ranked>();
        lock (_postingGenerationGate)
        {
            token.ThrowIfCancellationRequested();
            bool flag = view.Json.Length == 0 && view.Ready && IsPostingFolderName(view.Folder);
            if (view.Json.Length != 0 || flag)
            {
                string root = LiveDirectory(view.Folder);
                string text = view.Folder + ":" + (flag ? "legacy" : ((object)view.High));
                SqliteCommand val = cn.CreateCommand();
                try
                {
                    val.Transaction = tx;
                    ((DbCommand)(object)val).CommandText = "SELECT IFNULL(MAX(seq),0) FROM posting_gone";
                    long num = Convert.ToInt64(((DbCommand)(object)val).ExecuteScalar());
                    if (!flag && _postingQueryReader != null && _postingOpenFolder != text)
                    {
                        string? openFolder = _postingOpenFolder;
                        if (openFolder != null && openFolder.StartsWith(view.Folder + ":", StringComparison.Ordinal) && num >= _retireCursor && _postingQueryReader.TryExtend(root, JsonSerializer.Deserialize<Manifest>(view.Json)))
                        {
                            _postingOpenFolder = text;
                        }
                    }

                    if (_postingQueryReader == null || _postingOpenFolder != text || num < _retireCursor)
                    {
                        ResetPostingReader();
                        NativeTokenizer nativeTokenizer = new NativeTokenizer();
                        try
                        {
                            Manifest manifest = (flag ? null : JsonSerializer.Deserialize<Manifest>(view.Json));
                            _postingQueryReader = new PostingReader(root, nativeTokenizer, manifest);
                            _postingQueryTokenizer = nativeTokenizer;
                            _postingOpenFolder = text;
                        }
                        catch
                        {
                            nativeTokenizer.Dispose();
                            throw;
                        }
                    }

                    if (num > _retireCursor)
                    {
                        SqliteCommand val2 = cn.CreateCommand();
                        try
                        {
                            val2.Transaction = tx;
                            ((DbCommand)(object)val2).CommandText = "SELECT seq,doc FROM posting_gone WHERE seq>@last ORDER BY seq";
                            val2.Parameters.AddWithValue("@last", (object)_retireCursor);
                            var retiredIds = new List<int>();
                            long nextCursor = _retireCursor;
                            SqliteDataReader val3 = val2.ExecuteReader();
                            try
                            {
                                while (((DbDataReader)(object)val3).Read())
                                {
                                    token.ThrowIfCancellationRequested();
                                    nextCursor = ((DbDataReader)(object)val3).GetInt64(0);
                                    retiredIds.Add(((DbDataReader)(object)val3).GetInt32(1));
                                }
                            }
                            finally
                            {
                                ((IDisposable)val3)?.Dispose();
                            }
                            if (retiredIds.Count > 0)
                            {
                                _postingQueryReader.RetireBulk(retiredIds, token);
                                _retireCursor = nextCursor;
                            }
                        }
                        finally
                        {
                            ((IDisposable)val2)?.Dispose();
                        }
                    }

                    PostingReader? postingQueryReader = _postingQueryReader;
                    CancellationToken cancellation = token;
                    array = postingQueryReader.Unsorted(query,cacheKey,cancellation);
                }
                finally
                {
                    ((IDisposable)val)?.Dispose();
                }
            }
        }

        if(array.Length==0)return 0;
        SqliteCommand val4 = cn.CreateCommand();
        try
        {
            val4.Transaction = tx;
            // This table is connection-local. Clear it in the query transaction, and reuse
            // the empty table across pooled connections instead of recreating its schema.
            val4.CommandText = "CREATE TEMP TABLE IF NOT EXISTS posting_hits(id INTEGER NOT NULL, score REAL NOT NULL); DELETE FROM temp.posting_hits;";
            ((DbCommand)(object)val4).ExecuteNonQuery();
            ((DbCommand)(object)val4).CommandText = "INSERT INTO posting_hits(id,score) VALUES(@id,@s)";
            // Filter against the covering (vol,frn,rowid) index before staging large result sets.
            System.Collections.BitArray? allowed=null;
            if(volume.HasValue && array.Length>=90000 && array.Length*4L>=view.High && view.High is >0 and <64000000){
                allowed=new(view.High+1);
                using var scope=cn.CreateCommand();scope.Transaction=tx;
                scope.CommandText="SELECT id FROM docs WHERE vol=@vol AND id<=@high";
                scope.Parameters.AddWithValue("@vol",volume.Value.ToString());
                scope.Parameters.AddWithValue("@high",view.High);
                using var reader=scope.ExecuteReader();
                while(reader.Read()){token.ThrowIfCancellationRequested();allowed[reader.GetInt32(0)]=true;}
            }
            static void Check(int rc){if(rc!=0)throw new InvalidDataException($"SQLite staging failed ({rc})");}
            const int width=64;
            string sql=array.Length>=width?"INSERT INTO posting_hits(id,score) VALUES "+string.Join(",",Enumerable.Repeat("(?,?)",width)):val4.CommandText;
            Check(SQLitePCL.raw.sqlite3_prepare_v2(cn.Handle,sql,out var stmt));
            using(stmt){
                int used=0;
                Span<Ranked> block=stackalloc Ranked[width];
                foreach(var row in array){
                    token.ThrowIfCancellationRequested();
                    if(allowed!=null && row.Id>=0 && row.Id<allowed.Length && !allowed[row.Id])continue;
                    block[used++]=row;
                    if(used==width){Write(stmt,block);used=0;}
                }
                if(used>0){
                    Check(SQLitePCL.raw.sqlite3_prepare_v2(cn.Handle,val4.CommandText,out var tail));
                    using(tail)for(int i=0;i<used;i++)Write(tail,block.Slice(i,1));
                }
            }
            void Write(SQLitePCL.sqlite3_stmt command,ReadOnlySpan<Ranked> rows){
                for(int j=0;j<rows.Length;j++){
                    Check(SQLitePCL.raw.sqlite3_bind_int(command,2*j+1,rows[j].Id));
                    Check(SQLitePCL.raw.sqlite3_bind_double(command,2*j+2,rows[j].Score));
                }
                int rc=SQLitePCL.raw.sqlite3_step(command);
                if(rc!=SQLitePCL.raw.SQLITE_DONE){token.ThrowIfCancellationRequested();Check(rc);}
                Check(SQLitePCL.raw.sqlite3_reset(command));
            }
        }
        finally
        {
            ((IDisposable)val4)?.Dispose();
        }
        return array.Length;
    }

    private static Recipe? MakePostingRecipe(ContentText.QNode node, ContentQuery q, string text, bool fuzzy, out bool ranked)
    {
        ranked = true;
        string text2;
        try
        {
            text2 = ContentText.CompileFts(node, fuzzy);
        }
        catch (ContentText.NeedSqlException)
        {
            text2 = string.Empty;
            ranked = false;
        }

        if (ranked && text2.Length == 0)
        {
            return null;
        }

        bool useRank = ranked;
        List<Phrase> phrases = new List<Phrase>();
        PostingExpr? expr = Create(node);
        if ((object?)expr == null)
        {
            return null;
        }

        if (ranked && q.MixedZh)
        {
            string text3 = ChineseVariant.ToSimplified(text);
            if (text3 == text)
            {
                text3 = ChineseVariant.ToTraditional(text);
            }

            if (text3 != text)
            {
                ContentText.QNode? qNode = ContentText.ParseQuery(text3);
                string text4 = ContentText.CompileFts(qNode, fuzzy);
                if (text4.Length > 0 && text4 != text2)
                {
                    PostingExpr? altExpr = Create(qNode);
                    if ((object?)altExpr != null)
                    {
                        expr = new PostingExpr(2, -1, expr, altExpr);
                    }
                }
            }
        }

        PostingExpr rootExpr = expr;
        List<int> mustList = new List<int>();
        if (useRank) rootExpr.CollectMust(mustList);
        int[]? mustIds = mustList.Count > 0 ? mustList.Distinct().ToArray() : null;
        return new Recipe("postings", text2, phrases.ToArray(), rootExpr.Hit, null, 0, useRank ? new Func<int[], int, bool>(rootExpr.Scores) : null, !useRank, !useRank, mustIds);
        PostingExpr? Create(ContentText.QNode? n)
        {
            if ((n is ContentText.QTerm || n is ContentText.QPhrase) ? true : false)
            {
                string text5 = ((n is ContentText.QTerm qTerm) ? qTerm.Text : ((ContentText.QPhrase)n).Text);
                string text6 = ContentText.TermToFts(text5, n is ContentText.QTerm && fuzzy);
                if (text6.Length == 0)
                {
                    if (!useRank)
                    {
                        return new PostingExpr(4);
                    }

                    return null;
                }

                if (phrases.Count >= 256)
                {
                    throw new InvalidOperationException(L10n.T("搜索最多支持 256 个查询词组。", "Search supports up to 256 query phrases."));
                }

                int count = phrases.Count;
                phrases.Add(new Phrase(text5, text6.EndsWith('*')));
                return new PostingExpr(0, count);
            }

            if (n is ContentText.QNot qNot)
            {
                PostingExpr? innerExpr = Create(qNot.Inner);
                if ((object?)innerExpr != null)
                {
                    return new PostingExpr(3, -1, innerExpr);
                }

                return null;
            }

            ContentText.QNode? qNode2 = ((n is ContentText.QAnd qAnd) ? qAnd.Left : (n as ContentText.QOr)?.Left);
            ContentText.QNode? qNode3 = ((n is ContentText.QAnd qAnd2) ? qAnd2.Right : (n as ContentText.QOr)?.Right);
            PostingExpr? leftExpr = ((qNode2 == null) ? null : Create(qNode2));
            PostingExpr? rightExpr = ((qNode3 == null) ? null : Create(qNode3));
            if (leftExpr == null)
            {
                return rightExpr;
            }

            if (rightExpr == null)
            {
                return leftExpr;
            }

            return new PostingExpr((n is ContentText.QAnd) ? 1 : 2, -1, leftExpr, rightExpr);
        }
    }
}