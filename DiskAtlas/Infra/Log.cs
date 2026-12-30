using System.Collections.Concurrent;

namespace DiskAtlas.Infra;

/// <summary>Append-only file log; buffered lines flush on a timer.</summary>
public sealed class Log : IDisposable
{
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly object _fileGate = new();
    private StreamWriter? _writer;
    private System.Threading.Timer? _timer;
    private bool _disposed;

    public string Path { get; }

    public int MaxLinesInMemory { get; init; } = 2000;

    public ConcurrentQueue<string> Memory { get; } = new();

    public bool Verbose { get; set; }

    public static Log Current { get; private set; } = new();

    private Log()
    {
        Path = System.IO.Path.Combine(Infra.Paths.DataDir, "diskatlas.log");
    }

    private Log(string path)
    {
        Path = path;
    }

    public static void Init(string? path = null)
    {
        var previous = Current;
        var next = new Log(path ?? System.IO.Path.Combine(Infra.Paths.DataDir, "diskatlas.log"));
        previous?.Dispose();
        Current = next;
    }

    public void Start()
    {
        try
        {
            Infra.Paths.EnsureDirectories();
            _writer = new StreamWriter(new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read))
            {
                AutoFlush = false,
            };
        }
        catch
        {
        }

        _timer = new System.Threading.Timer(_ => Flush(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
    }

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string message) => Write("ERROR", message);

    public void Debug(string message)
    {
        if (Verbose)
        {
            Write("DEBUG", message);
        }
    }

    public void Write(string level, string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}";
        _pending.Enqueue(line);
        Memory.Enqueue(line);
        while (Memory.Count > MaxLinesInMemory)
        {
            Memory.TryDequeue(out _);
        }
    }

    public void Flush()
    {
        if (_disposed)
        {
            return;
        }

        lock (_fileGate)
        {
            if (_writer is null)
            {
                return;
            }

            while (_pending.TryDequeue(out var line))
            {
                try
                {
                    _writer.WriteLine(line);
                }
                catch
                {
                    break;
                }
            }

            try
            {
                _writer.Flush();
            }
            catch
            {
            }
        }
    }

    public IReadOnlyList<string> Tail(int count) => Memory.Reverse().Take(Math.Max(1, count)).Reverse().ToList();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer?.Dispose();
        lock (_fileGate)
        {
            try
            {
                while (_pending.TryDequeue(out var line))
                {
                    _writer?.WriteLine(line);
                }
                _writer?.Flush();
                _writer?.Dispose();
            }
            catch
            {
            }
            _writer = null;
        }
    }
}

/// <summary>Log of user file operations (delete, rename, open).</summary>
public sealed class OperationLog
{
    public sealed class Entry
    {
        public DateTime Time { get; init; } = DateTime.Now;

        public string Operation { get; init; } = string.Empty;

        public string Path { get; init; } = string.Empty;

        public string Result { get; init; } = string.Empty;

        public string Detail { get; init; } = string.Empty;
    }

    private readonly object _gate = new();
    private readonly List<Entry> _entries = new();

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToList();
            }
        }
    }

    public event Action<Entry>? Appended;

    public void Record(string operation, string path, string result, string detail = "")
    {
        var entry = new Entry { Operation = operation, Path = path, Result = result, Detail = detail };
        lock (_gate)
        {
            _entries.Add(entry);
            while (_entries.Count > 5000)
            {
                _entries.RemoveAt(0);
            }
        }

        AppendToFile(entry);
        Appended?.Invoke(entry);
        Log.Current.Write("OPS", $"{operation} | {path} | {result} | {detail}");
    }

    private static void AppendToFile(Entry entry)
    {
        try
        {
            Infra.Paths.EnsureDirectories();
            File.AppendAllText(
                Infra.Paths.OperationLogFile,
                $"{entry.Time:yyyy-MM-dd HH:mm:ss}\t{Sanitize(entry.Operation)}\t{Sanitize(entry.Path)}\t{Sanitize(entry.Result)}\t{Sanitize(entry.Detail)}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    private static string Sanitize(string value) => value.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
}

/// <summary>Single-instance guard; a non-blocking WaitOne(0) treats an abandoned mutex as acquired.</summary>
public sealed class SingleInstance : IDisposable
{
    private Mutex? _mutex;
    private bool _owned;

    public bool IsPrimary => _owned;

    private static SingleInstance? _instance;

    public static SingleInstance? TryAcquire(string name)
    {
        Release();
        var instance = new SingleInstance();
        try
        {
            instance._mutex = new Mutex(false, name);
            instance._owned = instance._mutex.WaitOne(0);
        }
        catch (AbandonedMutexException)
        {
            instance._owned = true;
        }
        catch (Exception ex)
        {
            Log.Current.Warn("Could not acquire the single-instance guard: " + ex.Message);
        }

        if (!instance._owned)
        {
            instance.Dispose();
            return null;
        }
        return _instance = instance;
    }

    public static void Release()
    {
        if (_instance is null)
        {
            return;
        }

        _instance.Dispose();
        _instance = null;
    }

    public void Dispose()
    {
        bool owned = _owned;
        _owned = false;
        var mutex = _mutex;
        _mutex = null;
        if (mutex is null) return;
        if (owned)
            try { mutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        mutex.Dispose();
    }
}
