using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

/// <summary>One opaque frame for the native move/size loop. Read the window DC,
/// never the desktop, so overlapping applications cannot enter the preview.</summary>
internal sealed class DragSurface : Control
{
    private readonly Size _source;
    private Size _viewport;
    private IntPtr _memory, _bitmap, _previous;

    private DragSurface(Size size)
    {
        SetStyle(ControlStyles.Opaque | ControlStyles.ResizeRedraw | ControlStyles.UserPaint |
            ControlStyles.AllPaintingInWmPaint, true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        Size = _viewport = _source = size;
    }

    public static DragSurface? CaptureClient(Form owner)
    {
        Size size = owner.ClientSize;
        if (size.IsEmpty || (long)size.Width * size.Height > 12_000_000) return null;
        var surface = new DragSurface(size);
        var source = GetDC(owner.Handle);
        try
        {
            if (source != IntPtr.Zero &&
                (surface._memory = CreateCompatibleDC(source)) != IntPtr.Zero &&
                (surface._bitmap = CreateCompatibleBitmap(source, size.Width, size.Height)) != IntPtr.Zero &&
                (surface._previous = SelectObject(surface._memory, surface._bitmap)) != IntPtr.Zero &&
                StretchBlt(surface._memory, 0, 0, size.Width, size.Height, source,
                    0, 0, size.Width, size.Height, 0x00CC0020)) return surface;
            surface.Dispose();
            return null;
        }
        finally { if (source != IntPtr.Zero) ReleaseDC(owner.Handle, source); }
    }

    internal void FitViewport(Size viewport)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0 || _viewport == viewport) return;
        _viewport = viewport;
        // The parent clips this opaque child. Only grow its HWND in small steps
        // instead of moving a second full-size window on every mouse pixel.
        // The captured bitmap never grows; draw exactly the visible client.
        if (viewport.Width > Width || viewport.Height > Height)
            Size = new Size(Math.Max(Width, viewport.Width + 96), Math.Max(Height, viewport.Height + 64));
        Invalidate(new Rectangle(Point.Empty, viewport), false);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var dc = e.Graphics.GetHdc();
        try
        {
            StretchBlt(dc, 0, 0, _viewport.Width, _viewport.Height, _memory, 0, 0, _source.Width, _source.Height, 0x00CC0020);
        }
        finally { e.Graphics.ReleaseHdc(dc); }
    }

    protected override void Dispose(bool disposing)
    {
        if (_memory != IntPtr.Zero)
        {
            if (_previous != IntPtr.Zero) SelectObject(_memory, _previous);
            if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
            DeleteDC(_memory);
            _memory = IntPtr.Zero;
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h,
        IntPtr src, int sx, int sy, int sw, int sh, int rop);
}
