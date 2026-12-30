using System.Runtime.InteropServices;

namespace DiskAtlas.UI;

/// <summary>Keeps fixed-row native lists, their thumbs and wheel input on the same viewport.</summary>
public class LiveListBox : ListBox, IWheelScrollTarget
{
    private const int Wheel = 0x020A, VerticalScroll = 0x0115;
    private const int ThumbPosition = 4, ThumbTrack = 5, EndScroll = 8;
    private int _wheelRemainder;
    internal bool OwnWheel { get; init; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScrollInfo
    {
        public uint Size, Mask;
        public int Minimum, Maximum;
        public uint Page;
        public int Position, Track;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetScrollInfo(nint hwnd, int bar, ref ScrollInfo info);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool RedrawWindow(nint hwnd, nint rect, nint region, uint flags);

    internal int VisibleRows => Math.Max(1, ClientSize.Height / Math.Max(1, ItemHeight));
    private int LastTop => Math.Max(0, Items.Count - VisibleRows);
    private bool IsFixedVertical => !MultiColumn && DrawMode != DrawMode.OwnerDrawVariable;
    private int CurrentTop => Items.Count == 0 ? 0 : TopIndex;

    public bool HandleWheel(int delta)
    {
        if (!IsFixedVertical || !IsHandleCreated || !Visible || !Enabled || delta == 0) return false;
        int lines = SystemInformation.MouseWheelScrollLines;
        if (lines == 0 || LastTop == 0) { _wheelRemainder = 0; return OwnWheel; }
        if (!OwnWheel && (delta > 0 && CurrentTop <= 0 || delta < 0 && CurrentTop >= LastTop))
        { _wheelRemainder = 0; return false; }
        _wheelRemainder += delta;
        int notches = _wheelRemainder / 120;
        _wheelRemainder %= 120;
        if (notches != 0)
        {
            int rows = lines < 0 ? VisibleRows : lines;
            ScrollTo((int)Math.Clamp((long)CurrentTop - (long)notches * rows, 0, LastTop));
        }
        return true;
    }

    internal void ScrollTo(int top)
    {
        if (Items.Count == 0) return;
        top = Math.Clamp(top, 0, LastTop);
        if (top == CurrentTop) return;
        TopIndex = top;
        PresentViewport();
    }

    private void PresentViewport()
    {
        if (!IsHandleCreated || !Visible) return;
        // One paint of this HWND and its native scrollbar; never queue a timer or repaint the dialog.
        const uint invalidate = 0x0001, noErase = 0x0020, now = 0x0100, frame = 0x0400;
        if (!RedrawWindow(Handle, 0, 0, invalidate | noErase | now | frame))
        { Invalidate(); Update(); }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == Wheel && HandleWheel((short)(m.WParam.ToInt64() >> 16)))
        { m.Result = 0; return; }
        if (m.Msg != VerticalScroll || !IsFixedVertical || Items.Count == 0 || m.LParam != 0)
        { base.WndProc(ref m); return; }

        int request = (ushort)m.WParam.ToInt64();
        if (request is ThumbTrack or ThumbPosition)
        {
            int row = (ushort)(m.WParam.ToInt64() >> 16);
            if (Items.Count > ushort.MaxValue)
            {
                var info = new ScrollInfo { Size = (uint)Marshal.SizeOf<ScrollInfo>(), Mask = 0x0010 };
                if (GetScrollInfo(m.HWnd, 1, ref info)) row = info.Track;
            }
            ScrollTo(row);
            m.Result = 0;
            return;
        }

        int before = CurrentTop;
        base.WndProc(ref m);
        if (request != EndScroll && CurrentTop != before) PresentViewport();
    }
}
