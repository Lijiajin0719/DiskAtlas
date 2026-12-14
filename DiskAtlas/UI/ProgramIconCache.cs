using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

internal sealed class ProgramIconCache : IDisposable
{
    private const int Capacity = 384;
    private readonly Dictionary<string, Dictionary<int, Bitmap?>> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, Bitmap> _fallbacks = new();
    private readonly Queue<(string Path, int Size)> _pending = new();
    private readonly object _gate = new();
    private Control? _owner;
    private Action? _repaint;
    private bool _working;
    private bool _paintQueued;
    private bool _disposed;

    public void Attach(Control owner, Action repaint)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _owner = owner;
            _repaint = repaint;
        }
    }

    public Image Get(string? executablePath, int size = 24)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            size = Math.Clamp(size, 16, 64);
            if (_owner is null || !TryNormalizeExecutable(executablePath, out string path)) return Fallback(size);
            if (!_icons.TryGetValue(path, out var sizes))
            {
                if (_icons.Count >= Capacity) return Fallback(size);
                _icons.Add(path, sizes = new());
            }

            if (sizes.TryGetValue(size, out var bitmap)) return bitmap ?? Fallback(size);
            if (sizes.Count < 3)
            {
                sizes.Add(size, null);
                _pending.Enqueue((path, size));
                if (!_working)
                {
                    _working = true;
                    _ = Task.Run(LoadPending);
                }
            }
            return Fallback(size);
        }
    }

    private void LoadPending()
    {
        while (true)
        {
            (string Path, int Size) next;
            lock (_gate)
            {
                if (_disposed || !_pending.TryDequeue(out next))
                {
                    _working = false;
                    return;
                }
            }

            Bitmap? bitmap = TryLoad(next.Path, next.Size);
            if (bitmap is null) continue;
            Control? owner;
            lock (_gate)
            {
                if (_disposed)
                {
                    bitmap.Dispose();
                    continue;
                }

                _icons[next.Path][next.Size] = bitmap;
                if (_paintQueued) continue;
                _paintQueued = true;
                owner = _owner;
            }

            if (owner is { IsDisposed: false, IsHandleCreated: true })
            {
                try
                {
                    owner.BeginInvoke((Action)Repaint);
                    continue;
                }
                catch (InvalidOperationException) { }
            }
            lock (_gate) _paintQueued = false;
        }
    }

    private void Repaint()
    {
        Action? repaint;
        lock (_gate)
        {
            _paintQueued = false;
            repaint = _disposed ? null : _repaint;
        }
        repaint?.Invoke();
    }

    internal static bool TryNormalizeExecutable(string? path, out string executable)
    {
        executable = string.Empty;
        if (path is not { Length: >= 7 } || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] != '\\' || path.AsSpan(2).Contains(':') || path.Contains('/') ||
            path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
            !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            string full = Path.GetFullPath(path);
            if (!string.Equals(path, full, StringComparison.OrdinalIgnoreCase)) return false;
            executable = full;
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (IOException) { return false; }
    }

    private static Bitmap? TryLoad(string path, int size)
    {
        IntPtr icon = IntPtr.Zero;
        try
        {
            string root = Path.GetPathRoot(path)!;
            if (new DriveInfo(root).DriveType != DriveType.Fixed) return null;

            // Inspect ancestors before touching the executable; never follow directory links.
            var parents = new Stack<string>();
            for (string? parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
                parents.Push(parent);
            while (parents.TryPop(out string? parent))
            {
                var attributes = File.GetAttributes(parent);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return null;
            }

            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return null;

            uint count = ExtractIconEx(path, 0, out icon, IntPtr.Zero, 1);
            if (count != 1 || icon == IntPtr.Zero) return null;
            using var source = Icon.FromHandle(icon);
            var result = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(result);
                g.DrawIcon(source, new Rectangle(0, 0, size, size));
                return result;
            }
            catch
            {
                result.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            ExternalException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
        finally
        {
            if (icon != IntPtr.Zero) DestroyIcon(icon);
        }
    }

    private Bitmap Fallback(int size)
    {
        if (_fallbacks.TryGetValue(size, out var image)) return image;
        image = new Bitmap(size, size);
        using (var g = Graphics.FromImage(image))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            using var background = new SolidBrush(Color.FromArgb(228, 56, 92, 152));
            Theme.FillRoundedRectangle(g, background, new Rectangle(0, 0, size, size), Math.Max(2, size / 5));
            int inset = Math.Max(2, size / 7);
            Icons.Draw(g, AppIcon.BackgroundApps, Rectangle.Inflate(new Rectangle(0, 0, size, size), -inset, -inset),
                Color.White, Math.Max(1, size / 16f));
        }
        _fallbacks.Add(size, image);
        return image;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _owner = null;
            _repaint = null;
            _pending.Clear();
            foreach (var sizes in _icons.Values)
                foreach (var icon in sizes.Values) icon?.Dispose();
            foreach (var fallback in _fallbacks.Values) fallback.Dispose();
            _icons.Clear();
            _fallbacks.Clear();
        }
    }

    [DllImport("shell32.dll", EntryPoint = "ExtractIconExW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconEx(string file, int index, out IntPtr large, IntPtr small, uint icons);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr icon);
}
