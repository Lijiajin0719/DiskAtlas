using System.Buffers.Binary;
using System.Text;
using DiskAtlas.Core.Volume;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>One change record derived from a USN record.</summary>
public readonly struct ChangeEvent
{
    public readonly DateTime Time;
    public readonly char Volume;
    public readonly long Frn;
    public readonly long ParentFrn;
    public readonly string Name;
    public readonly ChangeKind Kind;

    /// <summary>USN attribute bits; 0 means an old record whose directory-ness is unknown.</summary>
    public readonly ushort Attributes;

    /// <summary>0x10 is FILE_ATTRIBUTE_DIRECTORY; null when unknown.</summary>
    public bool? IsDirectory => Attributes == 0 ? null : (Attributes & 0x0010) != 0;

    public ChangeEvent(DateTime time, char volume, long frn, long parentFrn, string name, ChangeKind kind, ushort attributes = 0)
    {
        Time = time;
        Volume = volume;
        Frn = frn;
        ParentFrn = parentFrn;
        Name = name;
        Kind = kind;
        Attributes = attributes;
    }
}

public enum ChangeKind
{
    Created = 1,
    Deleted = 2,
    Renamed = 3,
    Modified = 4,
}

/// <summary>
/// Appends USN events to changes.log: 20-byte header, parent FRN, name length, UTF-8 name.
/// Keeps 7 days per record age and 1.5M records per volume, pruned by file size and day rollover.
/// </summary>
public sealed class TimeTravelLog : IDisposable
{
    private const int RetentionDays = 7;
    private const int MaxRecordsPerVolume = 1_500_000;

    /// <summary>Test seam: the const is inlined at compile time, so a property is used instead.</summary>
    internal static int MaxRecordsPerVolumeOverride { get; set; } = MaxRecordsPerVolume;

    internal void PruneForTest()
    {
        lock (_gate)
        {
            Prune();
        }
    }

    // Size trigger only: the per-volume cap is enforced inside Prune on the shared file.
    private const long MaxLogBytes = (long)MaxRecordsPerVolume * 40;

    private static readonly Lazy<TimeTravelLog> Lazy = new(() => new TimeTravelLog());
    public static TimeTravelLog Current => Lazy.Value;

    private readonly object _gate = new();
    private FileStream? _stream;
    private DateTime _dayStamp = DateTime.Today;

    public string FilePath { get; }

    public bool Enabled { get; set; } = true;

    public int RecordedCount { get; private set; }

    private TimeTravelLog()
    {
        FilePath = Path.Combine(Paths.DataDir, "changes.log");
        TryOpen();
    }

    private void TryOpen()
    {
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            _stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        }
        catch
        {
            _stream = null;
        }
    }

    /// <summary>Called from the sync thread; only converts and appends, no index walks.</summary>
    public void Record(char volume, IReadOnlyList<UsnRecord> records)
    {
        if (!Enabled || records.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            if (_stream is null)
            {
                TryOpen();
                if (_stream is null)
                {
                    return;
                }
            }

            try
            {
                // Day rollover prunes by rewriting the file.
                if (DateTime.Today != _dayStamp)
                {
                    _dayStamp = DateTime.Today;
                    Prune();
                }

                // Size trigger, so frequent restarts cannot let the log grow unbounded.
                if (_stream.Length > MaxLogBytes)
                {
                    Prune();
                }

                var buffer = new List<byte>(records.Count * 40);

                foreach (var record in records)
                {
                    var kind = Classify(record.Reason);
                    if (kind is null)
                    {
                        continue;
                    }

                    var time = record.Timestamp > 0
                        ? DateTime.FromFileTimeUtc(record.Timestamp).ToLocalTime()
                        : DateTime.Now;

                    // The log format stores attributes as 16 bits; widening it would orphan existing logs.
                    AppendRecord(buffer, time, volume, record.Frn, record.ParentFrn, record.Name, kind.Value,
                        (ushort)record.Attributes);
                    RecordedCount++;

                    if (RecordedCount % 20_000 == 0)
                    {
                        Prune();
                    }
                }

                if (buffer.Count > 0)
                {
                    _stream.Write(buffer.ToArray(), 0, buffer.Count);
                    _stream.Flush();
                }
            }
            catch (Exception ex)
            {
                // Log failures must not break index sync.
                Log.Current.Warn(L10n.T("变更历史写入失败：", "Could not write change log: ") + ex.Message);
            }
        }
    }

    private static ChangeKind? Classify(uint reason)
    {
        if ((reason & 0x00000200u) != 0) return ChangeKind.Deleted;           // FILE_DELETE
        if ((reason & 0x00001000u) != 0) return ChangeKind.Renamed;           // RENAME_OLD_NAME
        if ((reason & 0x00002000u) != 0) return ChangeKind.Renamed;           // RENAME_NEW_NAME
        if ((reason & 0x00000100u) != 0) return ChangeKind.Created;           // FILE_CREATE
        if ((reason & (0x00000001u | 0x00000002u | 0x00000004u)) != 0) return ChangeKind.Modified;
        return null;
    }

    private static void AppendRecord(List<byte> buffer, DateTime time, char volume, long frn,
        long parentFrn, string name, ChangeKind kind, ushort attributes)
    {
        Span<byte> header = stackalloc byte[20];
        BinaryPrimitives.WriteInt64LittleEndian(header, time.ToFileTimeUtc());
        BinaryPrimitives.WriteInt64LittleEndian(header[8..], frn);
        header[16] = (byte)volume;
        header[17] = (byte)kind;
        // Reused reserved bytes hold USN attributes; 0 marks an old record.
        BinaryPrimitives.WriteUInt16LittleEndian(header[18..], attributes);

        buffer.AddRange(header.ToArray());

        Span<byte> parent = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(parent, parentFrn);
        buffer.AddRange(parent.ToArray());

        byte[] nameBytes = Encoding.UTF8.GetBytes(name ?? string.Empty);
        buffer.Add((byte)(nameBytes.Length & 0xFF));
        buffer.Add((byte)((nameBytes.Length >> 8) & 0xFF));
        buffer.AddRange(nameBytes);
    }

    /// <summary>Reads events after since, capped at 400k records (about 16 MB).</summary>
    public List<ChangeEvent> Query(string? nameContains, DateTime since, int maxRecords = 400_000)
    {
        var result = new List<ChangeEvent>();

        lock (_gate)
        {
            if (!File.Exists(FilePath))
            {
                return result;
            }

            try
            {
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                var events = new List<ChangeEvent>(4096);
                Span<byte> header = stackalloc byte[20];
                Span<byte> parent = stackalloc byte[8];

                while (stream.Position < stream.Length)
                {
                    if (stream.Read(header) < 20)
                    {
                        break;
                    }

                    long fileTime = BinaryPrimitives.ReadInt64LittleEndian(header);
                    long frn = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);
                    char volume = (char)header[16];
                    var kind = (ChangeKind)header[17];
                    ushort attributes = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);

                    if (stream.Read(parent) < 8)
                    {
                        break;
                    }

                    long parentFrn = BinaryPrimitives.ReadInt64LittleEndian(parent);

                    int length = stream.ReadByte();
                    int high = stream.ReadByte();
                    if (length < 0 || high < 0)
                    {
                        break;
                    }

                    int nameLength = length | (high << 8);
                    var nameBytes = new byte[nameLength];
                    if (stream.Read(nameBytes, 0, nameLength) < nameLength)
                    {
                        break;
                    }

                    DateTime time;
                    try
                    {
                        time = DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
                    }
                    catch
                    {
                        continue;
                    }

                    if (time < since)
                    {
                        continue;
                    }

                    string name = Encoding.UTF8.GetString(nameBytes);
                    if (nameContains is { Length: > 0 } &&
                        !name.Contains(nameContains, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    events.Add(new ChangeEvent(time, volume, frn, parentFrn, name, kind, attributes));

                    if (events.Count >= maxRecords)
                    {
                        break;
                    }
                }

                result = events;
            }
            catch (Exception ex)
            {
                Log.Current.Warn(L10n.T("变更历史读取失败：", "Could not read change log: ") + ex.Message);
            }
        }

        return result;
    }

    /// <summary>Names are read only when provideNames is true; otherwise no strings are allocated.</summary>
    public readonly struct RawEvent
    {
        public readonly DateTime Time;      // local time
        public readonly char Volume;
        public readonly long Frn;
        public readonly long ParentFrn;
        public readonly ChangeKind Kind;

        /// <summary>0 = old record, directory-ness unknown.</summary>
        public readonly ushort Attributes;

        /// <summary>Set only when provideNames is true.</summary>
        public readonly string? Name;

        public bool? IsDirectory => Attributes == 0 ? null : (Attributes & 0x0010) != 0;

        public RawEvent(DateTime time, char volume, long frn, long parentFrn, ChangeKind kind, ushort attributes, string? name = null)
        {
            Time = time;
            Volume = volume;
            Frn = frn;
            ParentFrn = parentFrn;
            Kind = kind;
            Attributes = attributes;
            Name = name;
        }
    }

    /// <summary>
    /// Single pass over records after since; visit returns false to stop. Shares _gate with Record,
    /// so only background analysis threads should call it.
    /// </summary>
    public void StreamRecords(DateTime since, Func<RawEvent, bool> visit, bool provideNames = false)
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath))
            {
                return;
            }

            try
            {
                using var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                Span<byte> header = stackalloc byte[20];
                Span<byte> parent = stackalloc byte[8];

                while (stream.Position < stream.Length)
                {
                    if (stream.Read(header) < 20)
                    {
                        break;
                    }

                    long fileTime = BinaryPrimitives.ReadInt64LittleEndian(header);
                    char volume = (char)header[16];
                    var kind = (ChangeKind)header[17];
                    ushort attributes = BinaryPrimitives.ReadUInt16LittleEndian(header[18..]);

                    if (stream.Read(parent) < 8)
                    {
                        break;
                    }

                    long parentFrn = BinaryPrimitives.ReadInt64LittleEndian(parent);
                    long frn = BinaryPrimitives.ReadInt64LittleEndian(header[8..]);

                    int length = stream.ReadByte();
                    int high = stream.ReadByte();
                    if (length < 0 || high < 0)
                    {
                        break;
                    }

                    int nameLength = length | (high << 8);
                    string? name = null;
                    if (provideNames)
                    {
                        var nameBytes = new byte[nameLength];
                        if (nameLength > 0 && stream.Read(nameBytes, 0, nameLength) < nameLength)
                        {
                            break;
                        }
                        name = Encoding.UTF8.GetString(nameBytes);
                    }
                    else
                    {
                        stream.Seek(nameLength, SeekOrigin.Current);
                    }

                    DateTime time;
                    try
                    {
                        time = DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
                    }
                    catch
                    {
                        continue;
                    }

                    if (time < since)
                    {
                        continue;
                    }

                    if (!visit(new RawEvent(time, volume, frn, parentFrn, kind, attributes, name)))
                    {
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                // Insight data failures must not break the main flow.
                Log.Current.Warn(L10n.T("变更历史流式读取失败：", "Could not stream change log: ") + ex.Message);
            }
        }
    }

    /// <summary>First event of this volume; null when it has none.</summary>
    public DateTime? OldestEventTime(char volume)
    {
        DateTime? oldest = null;
        // MinValue disables the time filter; stop at the first hit for this volume
        StreamRecords(DateTime.MinValue, e =>
        {
            if (e.Volume == volume)
            {
                oldest = e.Time;
                return false;
            }
            return true;
        });
        return oldest;
    }

    /// <summary>Deletes after since grouped by volume and parent FRN; names are never read.</summary>
    public Dictionary<(char Volume, long ParentFrn), int> CountDeletedSince(DateTime since)
    {
        var result = new Dictionary<(char, long), int>();
        StreamRecords(since, e =>
        {
            if (e.Kind == ChangeKind.Deleted)
            {
                var key = (e.Volume, e.ParentFrn);
                result[key] = result.TryGetValue(key, out int count) ? count + 1 : 1;
            }
            return true;
        });
        return result;
    }

    public static List<ChangeEvent> TimelineOf(List<ChangeEvent> events, long frn) =>
        events.Where(e => e.Frn == frn).OrderBy(e => e.Time).ToList();

    public static List<string> Describe(List<ChangeEvent> events)
    {
        var lines = new List<string>(Math.Min(events.Count, 40));

        foreach (var group in events
                     .GroupBy(e => e.Frn)
                     .OrderByDescending(g => g.Max(e => e.Time))
                     .Take(20))
        {
            var ordered = group.OrderBy(e => e.Time).ToList();
            var first = ordered[0];
            var last = ordered[^1];

            string names = string.Join(" → ",
                ordered.Where(e => e.Kind != ChangeKind.Modified)
                    .Select(e => e.Name)
                    .Where(n => n.Length > 0)
                    .Distinct()
                    .Take(4));

            string kindText = last.Kind switch
            {
                ChangeKind.Deleted => L10n.T("已删除", "Deleted"),
                ChangeKind.Renamed => L10n.T("已重命名", "Renamed"),
                ChangeKind.Created => L10n.T("新建", "Created"),
                _ => L10n.T("内容变更", "Modified"),
            };

            lines.Add($"{first.Volume}: …{names}　{last.Time:MM-dd HH:mm} {kindText}");
        }

        return lines;
    }

    /// <summary>Rewrites the log without expired records or per-volume overflow, in two streaming passes.</summary>
    private void Prune()
    {
        try
        {
            _stream?.Dispose();
            _stream = null;

            if (!File.Exists(FilePath))
            {
                TryOpen();
                return;
            }

            DateTime cutoff = DateTime.Now.AddDays(-RetentionDays);
            string temp = FilePath + ".tmp";

            // Pass 1: count survivors per volume to get the overflow count.
            var dropOldest = new Dictionary<char, int>();
            using (var counter = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                var survived = new Dictionary<char, int>();
                Span<byte> header = stackalloc byte[20];
                Span<byte> parent = stackalloc byte[8];

                while (counter.Position < counter.Length)
                {
                    if (counter.Read(header) < 20)
                    {
                        break;
                    }

                    long fileTime = BinaryPrimitives.ReadInt64LittleEndian(header);
                    char volume = (char)header[16];
                    if (counter.Read(parent) < 8)
                    {
                        break;
                    }

                    int length = counter.ReadByte();
                    int high = counter.ReadByte();
                    if (length < 0 || high < 0)
                    {
                        break;
                    }

                    counter.Seek(length | (high << 8), SeekOrigin.Current);

                    DateTime time;
                    try
                    {
                        time = DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
                    }
                    catch
                    {
                        continue;
                    }

                    if (time < cutoff)
                    {
                        continue;
                    }

                    survived[volume] = survived.TryGetValue(volume, out int n) ? n + 1 : 1;
                }

                int cap = MaxRecordsPerVolumeOverride;
                foreach (var (volume, total) in survived)
                {
                    if (total > cap)
                    {
                        dropOldest[volume] = total - cap;
                    }
                }
            }

            // Pass 2: rewrite without expired and overflow records.
            using (var input = new FileStream(FilePath, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                Span<byte> header = stackalloc byte[20];
                Span<byte> parent = stackalloc byte[8];

                while (input.Position < input.Length)
                {
                    long start = input.Position;
                    if (input.Read(header) < 20)
                    {
                        break;
                    }

                    long fileTime = BinaryPrimitives.ReadInt64LittleEndian(header);
                    char volume = (char)header[16];
                    if (input.Read(parent) < 8)
                    {
                        break;
                    }

                    int length = input.ReadByte();
                    int high = input.ReadByte();
                    if (length < 0 || high < 0)
                    {
                        break;
                    }

                    int nameLength = length | (high << 8);
                    input.Seek(nameLength, SeekOrigin.Current);

                    DateTime time;
                    try
                    {
                        time = DateTime.FromFileTimeUtc(fileTime).ToLocalTime();
                    }
                    catch
                    {
                        continue;
                    }

                    if (time < cutoff)
                    {
                        continue;
                    }

                    if (dropOldest.TryGetValue(volume, out int remaining) && remaining > 0)
                    {
                        dropOldest[volume] = remaining - 1;
                        continue;
                    }

                    long end = input.Position;
                    input.Position = start;
                    var copy = new byte[end - start];
                    input.ReadExactly(copy, 0, copy.Length);
                    output.Write(copy, 0, copy.Length);
                }
            }

            File.Move(temp, FilePath, overwrite: true);
            RecordedCount = 0;
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("变更历史清理失败：", "Could not clean up change history: ") + ex.Message);
        }
        finally
        {
            TryOpen();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _stream?.Dispose();
            _stream = null;
        }
    }
}
