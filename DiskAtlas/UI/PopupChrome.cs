using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

/// <summary>One CSS box-shadow layer: blur radius, vertical offset and opacity.</summary>
internal readonly record struct PopupShadow(float Blur, float OffsetY, float Alpha);

internal sealed class PopupChromeSpec
{
    public float Radius { get; init; } = 10;
    public Color Fill { get; init; }
    public Color Border { get; init; }
    public PopupShadow[] Shadows { get; init; } = Array.Empty<PopupShadow>();
}

/// <summary>
/// Outer shell of a floating window: blurred shadow, antialiased rounded card and hairline border.
/// The shell lives in its own layered window directly beneath the content window, which is clipped one
/// pixel inside the card so its hard region edge never shows.
/// </summary>
internal static class PopupChrome
{
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;

    private sealed class State
    {
        public Func<PopupChromeSpec> Spec = null!;
        public nint Shadow;
        public byte[] Pixels = Array.Empty<byte>();
        public int PixelW, PixelH, Margin;
        public string Key = "";
    }

    private static readonly ConditionalWeakTable<Control, State> States = new();

    /// <summary>Dialogs, toasts and tooltips sit on the plain surface; menus on the tinted popup face.</summary>
    public static PopupChromeSpec Surface(Theme theme) => Shell(theme, theme.Surface);

    internal static PopupChromeSpec Desk(Theme t) => Shell(t, t.Background);

    public static PopupChromeSpec Menu(Theme theme) => Shell(theme, NightFieldChrome.PopupFace(theme));

    private static PopupChromeSpec Shell(Theme theme, Color fill) => new()
    {
        Radius = 10,
        Fill = fill,
        Border = theme.IsDark ? Color.FromArgb(26, 255, 255, 255) : Color.FromArgb(23, 0, 0, 0),
        Shadows = theme.IsDark
            ? new[] { new PopupShadow(2, 1, 0.16f), new PopupShadow(28, 12, 0.32f) }
            : new[] { new PopupShadow(2, 1, 0.10f), new PopupShadow(28, 12, 0.20f) },
    };

    public static void Attach(Control window, Func<PopupChromeSpec> spec)
    {
        var state = new State { Spec = spec };
        States.AddOrUpdate(window, state);

        window.HandleCreated += (_, _) => Sync(window, state);
        window.HandleDestroyed += (_, _) => Destroy(state);
        window.VisibleChanged += (_, _) => Sync(window, state);
        window.Move += (_, _) => Sync(window, state);
        window.Resize += (_, _) => Sync(window, state);
        window.SizeChanged += (_, _) => Sync(window, state);
        if (window is Form form)
        {
            form.Shown += (_, _) => Sync(window, state);
        }

        if (window is ToolStripDropDown drop)
        {
            drop.Opened += (_, _) => Sync(window, state);
        }

        if (window.IsHandleCreated)
        {
            Sync(window, state);
        }
    }

    public static void AttachMenu(ToolStripDropDown drop) => Attach(drop, () => Menu(Theme.Current));

    /// <summary>Re-renders the shell when the spec changed without a size change, e.g. after a theme switch.</summary>
    public static void Refresh(Control window)
    {
        if (States.TryGetValue(window, out State? state))
        {
            Sync(window, state);
        }
    }

    /// <summary>Room the shadow needs around the card, in device pixels.</summary>
    public static int MarginFor(PopupChromeSpec spec, float scale)
    {
        float blur = spec.Shadows.Length == 0 ? 0 : spec.Shadows.Max(s => s.Blur) * scale;
        float offset = spec.Shadows.Length == 0 ? 0 : spec.Shadows.Max(s => Math.Abs(s.OffsetY)) * scale;
        return (int)Math.Ceiling(blur * 1.5f) + (int)Math.Ceiling(offset) + 2;
    }

    /// <summary>Same shell painted inside a control; the caller reserves <see cref="MarginFor"/> around the card.</summary>
    public static void Paint(Graphics g, Rectangle card, PopupChromeSpec spec, float scale)
    {
        if (card.Width < 3 || card.Height < 3)
        {
            return;
        }

        int margin = MarginFor(spec, scale);
        int radius = Math.Max(0, (int)Math.Round(spec.Radius * scale));
        Bitmap bitmap = BitmapFor(card.Width, card.Height, radius, margin, spec, scale);

        var saved = g.Save();
        g.InterpolationMode = InterpolationMode.NearestNeighbor;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        g.DrawImage(bitmap, new Rectangle(card.X - margin, card.Y - margin, bitmap.Width, bitmap.Height));
        g.Restore(saved);
    }

    private static void EnsureShadow(State state)
    {
        if (state.Shadow != 0)
        {
            return;
        }

        // The system "static" class needs no registration; a NativeWindow would try to register its own
        // variant and fail once the process owns a static-class control.
        state.Shadow = CreateWindowEx(
            0x00080000 | 0x00000020 | 0x08000000 | 0x00000080, // LAYERED | TRANSPARENT | NOACTIVATE | TOOLWINDOW
            "static", null, unchecked((int)0x80000000), // WS_POPUP
            0, 0, 1, 1, 0, 0, 0, 0);
        state.Key = "";
    }

    private static void Destroy(State state)
    {
        if (state.Shadow != 0)
        {
            DestroyWindow(state.Shadow);
        }

        state.Shadow = 0;
        state.Pixels = Array.Empty<byte>();
        state.Key = "";
    }

    private static void Sync(Control window, State state)
    {
        if (!window.IsHandleCreated || window.IsDisposed)
        {
            return;
        }

        // ToolStripDropDown never raises HandleCreated, so the shadow is created on first sight.
        EnsureShadow(state);
        if (state.Shadow == 0)
        {
            return;
        }

        if (!window.Visible)
        {
            ShowWindow(state.Shadow, 0); // SW_HIDE
            return;
        }

        if (!GetWindowRect(window.Handle, out var rect))
        {
            return;
        }

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 2 || height <= 2)
        {
            return;
        }

        var spec = state.Spec();
        float scale = window.DeviceDpi / 96f;
        int radius = Math.Max(0, (int)Math.Round(spec.Radius * scale));
        int margin = MarginFor(spec, scale);
        string key = KeyFor(width, height, radius, margin, spec, scale);

        if (key != state.Key)
        {
            state.Pixels = Render(width, height, radius, margin, spec, scale);
            state.PixelW = width + margin * 2;
            state.PixelH = height + margin * 2;
            state.Margin = margin;
            state.Key = key;
            ApplyRegion(window, width, height, radius);
        }

        Present(state, rect.Left - state.Margin, rect.Top - state.Margin);
        SetWindowPos(state.Shadow, window.Handle, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    private static void ApplyRegion(Control window, int width, int height, int radius)
    {
        try
        {
            using var path = Theme.CreateRoundedPath(new Rectangle(1, 1, width - 2, height - 2), Math.Max(0, radius - 1));
            var previous = window.Region;
            window.Region = new Region(path);
            previous?.Dispose();
        }
        catch
        {
        }
    }

    private static string KeyFor(int width, int height, int radius, int margin, PopupChromeSpec spec, float scale) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{width}x{height}|{radius}|{margin}|{spec.Fill.ToArgb()}|{spec.Border.ToArgb()}|{scale}|{string.Join(',', spec.Shadows.Select(s => $"{s.Blur}/{s.OffsetY}/{s.Alpha}"))}");

    /// <summary>Premultiplied BGRA: the shadow base is black, so only its alpha carries.</summary>
    private static byte[] Render(int width, int height, int radius, int margin, PopupChromeSpec spec, float scale)
    {
        int w = width + margin * 2;
        int h = height + margin * 2;

        var card = new float[w * h];
        Rasterize(card, w, h, margin, margin, width, height, radius);
        var inner = new float[w * h];
        Rasterize(inner, w, h, margin + 1, margin + 1, width - 2, height - 2, Math.Max(0, radius - 1));

        var shadow = new float[w * h];
        foreach (var layer in spec.Shadows)
        {
            float sigma = layer.Blur * scale / 2f;
            int offset = (int)Math.Round(layer.OffsetY * scale);
            var blurred = (float[])card.Clone();
            if (sigma > 0.05f)
            {
                Blur(blurred, w, h, sigma);
            }

            for (int y = 0; y < h; y++)
            {
                int source = y - offset;
                for (int x = 0; x < w; x++)
                {
                    float value = source >= 0 && source < h ? blurred[source * w + x] : 0f;
                    int i = y * w + x;
                    shadow[i] = 1f - (1f - shadow[i]) * (1f - layer.Alpha * value);
                }
            }
        }

        float fr = spec.Fill.R / 255f, fg = spec.Fill.G / 255f, fb = spec.Fill.B / 255f;
        float br = spec.Border.R / 255f, bg = spec.Border.G / 255f, bb = spec.Border.B / 255f;
        float ringAlpha = spec.Border.A / 255f;

        var pixels = new byte[w * h * 4];
        for (int i = 0; i < w * h; i++)
        {
            float cover = card[i];
            float ring = Math.Clamp(card[i] - inner[i], 0f, 1f) * ringAlpha;

            float r = 0f, g = 0f, b = 0f, a = shadow[i];
            r = fr * cover + r * (1f - cover);
            g = fg * cover + g * (1f - cover);
            b = fb * cover + b * (1f - cover);
            a = cover + a * (1f - cover);
            r = br * ring + r * (1f - ring);
            g = bg * ring + g * (1f - ring);
            b = bb * ring + b * (1f - ring);
            a = ring + a * (1f - ring);

            int p = i * 4;
            pixels[p] = (byte)Math.Clamp(MathF.Round(b * 255f), 0, 255);
            pixels[p + 1] = (byte)Math.Clamp(MathF.Round(g * 255f), 0, 255);
            pixels[p + 2] = (byte)Math.Clamp(MathF.Round(r * 255f), 0, 255);
            pixels[p + 3] = (byte)Math.Clamp(MathF.Round(a * 255f), 0, 255);
        }

        return pixels;
    }

    /// <summary>Signed-distance coverage of a rounded rectangle; one pixel of antialiasing.</summary>
    private static void Rasterize(float[] target, int w, int h, int x0, int y0, int width, int height, int radius)
    {
        float cx = x0 + width / 2f, cy = y0 + height / 2f;
        float hx = width / 2f, hy = height / 2f;
        float r = Math.Min(radius, Math.Min(hx, hy));

        for (int y = Math.Max(0, y0 - 1); y < Math.Min(h, y0 + height + 1); y++)
        {
            for (int x = Math.Max(0, x0 - 1); x < Math.Min(w, x0 + width + 1); x++)
            {
                float px = x + 0.5f - cx, py = y + 0.5f - cy;
                float qx = Math.Abs(px) - (hx - r), qy = Math.Abs(py) - (hy - r);
                float ox = Math.Max(qx, 0f), oy = Math.Max(qy, 0f);
                float distance = MathF.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0f) - r;
                target[y * w + x] = Math.Clamp(0.5f - distance, 0f, 1f);
            }
        }
    }

    private static void Blur(float[] data, int w, int h, float sigma)
    {
        var scratch = new float[w * h];
        foreach (int size in BoxesForGauss(sigma, 3))
        {
            int radius = (size - 1) / 2;
            if (radius < 1)
            {
                continue;
            }

            BoxHorizontal(data, scratch, w, h, radius);
            BoxVertical(scratch, data, w, h, radius);
        }
    }

    private static int[] BoxesForGauss(float sigma, int passes)
    {
        float ideal = MathF.Sqrt(12f * sigma * sigma / passes + 1f);
        int lower = (int)MathF.Floor(ideal);
        if (lower % 2 == 0)
        {
            lower--;
        }

        int upper = lower + 2;
        float count = (12f * sigma * sigma - passes * lower * lower - 4f * passes * lower - 3f * passes)
            / (-4f * lower - 4f);
        int low = (int)MathF.Round(count);

        var sizes = new int[passes];
        for (int i = 0; i < passes; i++)
        {
            sizes[i] = i < low ? lower : upper;
        }

        return sizes;
    }

    private static void BoxHorizontal(float[] source, float[] target, int w, int h, int radius)
    {
        float inverse = 1f / (radius * 2 + 1);
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            float sum = 0f;
            for (int i = -radius; i <= radius; i++)
            {
                if (i >= 0 && i < w)
                {
                    sum += source[row + i];
                }
            }

            for (int x = 0; x < w; x++)
            {
                target[row + x] = sum * inverse;
                int add = x + radius + 1, remove = x - radius;
                if (add < w)
                {
                    sum += source[row + add];
                }

                if (remove >= 0)
                {
                    sum -= source[row + remove];
                }
            }
        }
    }

    private static void BoxVertical(float[] source, float[] target, int w, int h, int radius)
    {
        float inverse = 1f / (radius * 2 + 1);
        for (int x = 0; x < w; x++)
        {
            float sum = 0f;
            for (int i = -radius; i <= radius; i++)
            {
                if (i >= 0 && i < h)
                {
                    sum += source[i * w + x];
                }
            }

            for (int y = 0; y < h; y++)
            {
                target[y * w + x] = sum * inverse;
                int add = y + radius + 1, remove = y - radius;
                if (add < h)
                {
                    sum += source[add * w + x];
                }

                if (remove >= 0)
                {
                    sum -= source[remove * w + x];
                }
            }
        }
    }

    private static readonly Dictionary<string, Bitmap> Bitmaps = new();
    private static readonly Queue<string> BitmapOrder = new();
    private const int BitmapCacheSize = 6;

    private static Bitmap BitmapFor(int width, int height, int radius, int margin, PopupChromeSpec spec, float scale)
    {
        string key = KeyFor(width, height, radius, margin, spec, scale);
        if (Bitmaps.TryGetValue(key, out Bitmap? cached))
        {
            return cached;
        }

        byte[] premultiplied = Render(width, height, radius, margin, spec, scale);
        int w = width + margin * 2, h = height + margin * 2;

        // GDI+ blends straight alpha, so undo the premultiplication the layered window needs.
        var straight = new byte[premultiplied.Length];
        for (int p = 0; p < straight.Length; p += 4)
        {
            byte a = premultiplied[p + 3];
            if (a == 0)
            {
                continue;
            }

            straight[p] = (byte)Math.Min(255, premultiplied[p] * 255 / a);
            straight[p + 1] = (byte)Math.Min(255, premultiplied[p + 1] * 255 / a);
            straight[p + 2] = (byte)Math.Min(255, premultiplied[p + 2] * 255 / a);
            straight[p + 3] = a;
        }

        var bitmap = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            Marshal.Copy(straight, 0, data.Scan0, straight.Length);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }

        while (BitmapOrder.Count >= BitmapCacheSize)
        {
            string oldest = BitmapOrder.Dequeue();
            if (Bitmaps.Remove(oldest, out Bitmap? evicted))
            {
                evicted.Dispose();
            }
        }

        Bitmaps[key] = bitmap;
        BitmapOrder.Enqueue(key);
        return bitmap;
    }

    private static void Present(State state, int x, int y)
    {
        IntPtr screen = GetDC(IntPtr.Zero);
        IntPtr memory = CreateCompatibleDC(screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = state.PixelW,
            biHeight = -state.PixelH, // top-down
            biPlanes = 1,
            biBitCount = 32,
            biCompression = 0,
        };

        IntPtr bitmap = CreateDIBSection(screen, ref header, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            DeleteDC(memory);
            ReleaseDC(IntPtr.Zero, screen);
            return;
        }

        Marshal.Copy(state.Pixels, 0, bits, state.Pixels.Length);
        IntPtr previous = SelectObject(memory, bitmap);

        var destination = new POINT { X = x, Y = y };
        var size = new SIZE { Cx = state.PixelW, Cy = state.PixelH };
        var source = new POINT { X = 0, Y = 0 };
        var blend = new BLENDFUNCTION
        {
            BlendOp = 0, // AC_SRC_OVER
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = 1, // AC_SRC_ALPHA
        };

        UpdateLayeredWindow(state.Shadow, screen, ref destination, ref size, memory, ref source, 0, ref blend, 2);

        SelectObject(memory, previous);
        DeleteObject(bitmap);
        DeleteDC(memory);
        ReleaseDC(IntPtr.Zero, screen);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int Cx, Cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(int exStyle, string className, string? windowName, int style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize, nint hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int flags);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
}
