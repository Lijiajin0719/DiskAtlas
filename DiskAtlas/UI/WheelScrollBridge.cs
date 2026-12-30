using System.Runtime.InteropServices;
using System.Threading;

namespace DiskAtlas.UI;

/// <summary>Painted scroll target without ScrollableControl, so it defines its own scroll step.</summary>
public interface IWheelScrollTarget
{
    /// <summary>Handles one wheel delta (HIGHWORD, ±120 per notch); true when consumed.</summary>
    bool HandleWheel(int delta);
}

/// <summary>Host for painted scroll surfaces. WM_MOUSEWHEEL targets the focused window, not the
/// window under the cursor, so the filter hit-tests the cursor and lets the top-level form route.</summary>
public interface IWheelScrollHost
{
    /// <summary>Wheel at the cursor; true when the host consumed the message.</summary>
    bool TryHandleWheel(Control? hovered, int delta);
}

/// <summary>Routes wheel input to the nearest scrollable ancestor. ScrollableControl swallows
/// WM_MOUSEWHEEL even with AutoScroll=false, so it never bubbles to the real scroller.</summary>
public sealed class WheelScrollBridge : IMessageFilter
{
    private const int WM_MOUSEWHEEL = 0x020A;

    /// <summary>Diagnostic counters: wheel messages seen and redirected.</summary>
    internal static long SeenWheel;
    internal static long Redirected;

    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != WM_MOUSEWHEEL)
        {
            return false;
        }

        Interlocked.Increment(ref SeenWheel);

        // HIGHWORD of wParam is a signed notch count: +120 up, -120 down.
        int delta = (short)((long)m.WParam.ToInt64() >> 16);
        if (delta == 0)
        {
            return false;
        }

        // The message targets the focused window, which may not be under the cursor; hit-test first.
        var receiver = Control.FromChildHandle(m.HWnd) ?? Control.FromHandle(m.HWnd);
        long point = m.LParam.ToInt64();
        var atCursor = HitTest(new Point((short)point, (short)(point >> 16)));

        if (TryRouteToHost(atCursor, delta) || TryRouteToHost(receiver, delta))
        {
            return true;
        }

        if (atCursor is AgentNavList agentList && !ReferenceEquals(receiver, agentList) && agentList.HandleWheel(delta))
        {
            Interlocked.Increment(ref Redirected);
            return true;
        }

        if (atCursor is LiveListBox list && !ReferenceEquals(receiver,list) && list.HandleWheel(delta))
        {
            Interlocked.Increment(ref Redirected);
            return true;
        }

        // A document preview is read-only and often doesn't own focus (the result
        // grid or find field does). Route wheel over its visible body/scrollbar to it.
        var document = atCursor as FullTextPreviewView ?? atCursor?.Parent as FullTextPreviewView;
        if (document is not null && !ReferenceEquals(receiver, document) && document.HandleWheel(delta))
        {
            Interlocked.Increment(ref Redirected);
            return true;
        }

        // receiver follows Windows' own dispatch; hit-testing is only the fallback when it fails.
        var hovered = receiver ?? atCursor;
        if (hovered is null)
        {
            return false;
        }

        if (hovered is IWheelScrollTarget direct && direct.HandleWheel(delta))
        {
            Interlocked.Increment(ref Redirected);
            return true;
        }

        // Leave controls that scroll themselves untouched.
        if (IsSelfScrollable(hovered))
        {
            return false;
        }

        for (var c = hovered.Parent; c is not null; c = c.Parent)
        {
            if (c is not ScrollableControl { AutoScroll: true } target || !CanScrollVertically(target))
            {
                continue;
            }

            // Already addressed to this container; let default handling run.
            if (m.HWnd == target.Handle)
            {
                return false;
            }

            // Repost instead of setting AutoScrollPosition; WinForms then owns bounds and reflow.
            Interlocked.Increment(ref Redirected);
            Native.PostMessage(target.Handle, WM_MOUSEWHEEL, m.WParam, m.LParam);
            return true;
        }

        return false;
    }

    /// <summary>Offers the message to the control's top-level form as an IWheelScrollHost.</summary>
    private static bool TryRouteToHost(Control? control, int delta)
    {
        if (control is null)
        {
            return false;
        }

        var host = control.FindForm() as IWheelScrollHost;
        if (host is null || !host.TryHandleWheel(control, delta))
        {
            return false;
        }

        Interlocked.Increment(ref Redirected);
        return true;
    }

    /// <summary>Diagnostic: reports whether the control scrolls itself and the first scrollable ancestor.</summary>
    internal static string Diagnose(Control? start)
    {
        if (start is null)
        {
            return "start=null";
        }

        var chain = new List<string>();
        for (var c = start.Parent; c is not null; c = c.Parent)
        {
            chain.Add($"{c.GetType().Name}{{autoScroll={(c is ScrollableControl sc0 && sc0.AutoScroll)}," +
                      $"canScroll={(c is ScrollableControl sc1 && CanScrollVertically(sc1))}}}");
        }

        bool self = IsSelfScrollable(start);
        var chosen = self ? "(自身可滚，不拦截)" :
            AncestorOf(start)?.GetType().Name ?? "(没找到可滚祖先)";
        return $"start={start.GetType().Name} multiline={(start as TextBox)?.Multiline.ToString() ?? "-"} " +
               $"selfScrollable={self} chosen={chosen} chain={string.Join(" < ", chain)}";
    }

    private static Control? AncestorOf(Control start)
    {
        for (var c = start.Parent; c is not null; c = c.Parent)
        {
            if (c is ScrollableControl { AutoScroll: true } target && CanScrollVertically(target))
            {
                return target;
            }
        }

        return null;
    }

    /// <summary>True when the control scrolls natively and has content to scroll.</summary>
    private static bool IsSelfScrollable(Control c)
    {
        switch (c)
        {
            case DataGridView:
            case TreeView:
            case RichTextBox:
                return true;
            // A single-line TextBox has nothing to scroll.
            case TextBox tb:
                return tb.Multiline;
            case ComboBox:
                // ComboBox uses the wheel to change items, by Windows convention.
                return true;
            case ListBox lb:
                return lb.ItemHeight > 0 && lb.ClientSize.Height < lb.Items.Count * lb.ItemHeight;
            // Nested container keeps the wheel only when it actually scrolls.
            case ScrollableControl { AutoScroll: true } nested:
                return CanScrollVertically(nested);
            default:
                return false;
        }
    }

    private static bool CanScrollVertically(ScrollableControl c)
    {
        try
        {
            return c.IsHandleCreated && c.DisplayRectangle.Height > c.ClientSize.Height + 1;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>WinForms has no Control.FromPoint; go through WindowFromPoint and FromChildHandle.</summary>
    internal static Control? HitTest(Point screenLocation)
    {
        try
        {
            IntPtr hwnd = Native.WindowFromPoint(new NativePoint
            {
                X = screenLocation.X,
                Y = screenLocation.Y,
            });
            if (hwnd == IntPtr.Zero)
            {
                return null;
            }

            return Control.FromChildHandle(hwnd) ?? Control.FromHandle(hwnd);
        }
        catch
        {
            return null;
        }
    }

    private static class Native
    {
        [DllImport("user32.dll")]
        public static extern IntPtr WindowFromPoint(NativePoint point);

        [DllImport("user32.dll")]
        public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }
}
