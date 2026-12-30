using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

/// <summary>Publish live bounds and repaint real child windows once per accepted divider sample.
/// Window moves cannot blit obsolete pixels from the previous bounds while the layout is incomplete.</summary>
internal sealed class LiveSplitFrame : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Position
    {
        public nint Hwnd, After;
        public int X, Y, Width, Height;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Box(Rectangle bounds)
    {
        public readonly int Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool RedrawWindow(nint handle, in Box rect, nint region, uint flags);

    private sealed class ChildWindow(LiveSplitFrame frame) : NativeWindow
    {
        protected override void WndProc(ref Message m)
        {
            if (frame._layingOut && m.Msg == 0x0046 && m.LParam != 0) // WM_WINDOWPOSCHANGING
            {
                var pos = Marshal.PtrToStructure<Position>(m.LParam);
                pos.Flags |= 0x0008 | 0x0100; // SWP_NOREDRAW | SWP_NOCOPYBITS
                Marshal.StructureToPtr(pos, m.LParam, false);
            }
            base.WndProc(ref m);
        }
    }

    private readonly Control _root;
    private readonly List<(Control Control, ChildWindow Window)> _windows = new();
    private bool _layingOut;

    internal LiveSplitFrame(Control root)
    {
        _root = root;
        Collect(root);
        void Collect(Control control)
        {
            var window = new ChildWindow(this);
            if (control.IsHandleCreated) window.AssignHandle(control.Handle);
            _windows.Add((control, window));
            control.HandleCreated += OnCreate;
            foreach (Control child in control.Controls) Collect(child);
        }
    }

    private void OnCreate(object? sender, EventArgs e)
    {
        if (sender is not Control control) return;
        foreach (var entry in _windows)
            if (entry.Control == control && entry.Window.Handle == 0)
            {
                entry.Window.AssignHandle(control.Handle);
                return;
            }
    }

    internal void Commit(Rectangle dirty, Action arrange)
    {
        _layingOut = true;
        try { arrange(); }
        finally
        {
            _layingOut = false;
            dirty.Intersect(_root.ClientRectangle);
            if (_root.IsHandleCreated && _root.Visible && !dirty.IsEmpty)
            {
                const uint invalidate = 0x0001, noErase = 0x0020, children = 0x0080, now = 0x0100, frame = 0x0400;
                if (!RedrawWindow(_root.Handle, new Box(dirty), 0, invalidate | noErase | children | now | frame))
                    _root.Invalidate(dirty, true);
            }
        }
    }

    public void Dispose()
    {
        foreach (var entry in _windows)
        {
            entry.Control.HandleCreated -= OnCreate;
            if (entry.Window.Handle != 0) entry.Window.ReleaseHandle();
        }
        _windows.Clear();
    }
}
