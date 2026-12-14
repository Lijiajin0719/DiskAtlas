using DiskAtlas.Native;

namespace DiskAtlas.UI;

public sealed partial class AgentStoragePage
{
    private readonly DetailsSplitter _divider = new()
    {
        Name = "AgentResizeGrip",
        AccessibleName = L10n.T("调整本机应用列表宽度", "Resize the local apps list"),
        ResizeLeftPane = true,
        Dock = DockStyle.None
    };
    private double? _listWidth, _beforeDrag;
    private bool _draggingDivider;

    private void WireDivider()
    {
        _divider.GetWidth = () => _sidebar.Width;
        _divider.WidthChanged += ResizeList;
        _divider.KeyboardWidthRequested += ResizeList;
        _divider.ResetRequested += () => SetListWidth(null);
        _divider.DragCancelled += () => SetListWidth(_beforeDrag);
        _divider.DragStateChanged += dragging =>
        {
            if (dragging) _beforeDrag = _listWidth;
            _draggingDivider = dragging;
            DoubleBuffered = !dragging;
            if (IsHandleCreated && !Disposing) UpdateStyles();
        };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            const int composited = 0x02000000;
            var cp = base.CreateParams;
            if (_draggingDivider) cp.ExStyle |= composited;
            return cp;
        }
    }

    private int ListWidth(int frame, int? request = null)
    {
        int available = frame - D(10);
        int buttons = _reveal.Width + _move.Width + Math.Max(_preview.Width, _delete.Width) + D(48);
        int right = Math.Max(buttons, Math.Clamp(available / 2, D(310), D(396)));
        int max = Math.Clamp(available - right, D(64), D(420));
        int min = Math.Clamp(max - D(40), D(64), D(144));
        int preferred = request ?? (_listWidth.HasValue ? (int)Math.Round(_listWidth.Value * DeviceDpi / 96d)
            : Math.Clamp(frame / 4, D(144), D(244)));
        return Math.Clamp(preferred, min, max);
    }

    private void ResizeList(int request)
    {
        int width = ListWidth(_headerCard.Width, request);
        if (width != _sidebar.Width) SetListWidth(width * 96d / DeviceDpi);
    }

    private void SetListWidth(double? logical)
    {
        _listWidth = logical;
        if (!_ready || IsDisposed || Disposing || _sidebar.Width == ListWidth(_headerCard.Width)) return;
        if (!IsHandleCreated || !Visible) { PerformLayout(); return; }

        // Publish both panes together on each move, including their native scrollbars.
        const int setRedraw = 0x000B;
        var handle = Handle;
        Win32.SendMessage(handle, setRedraw, 0, 0);
        try { PerformLayout(); }
        finally
        {
            Win32.SendMessage(handle, setRedraw, 1, 0);
            Invalidate(Rectangle.FromLTRB(_sidebar.Left, _sidebar.Top, _detail.Right, _detail.Bottom), true);
            const uint noErase = 0x20;
            Win32.RedrawWindow(handle, 0, 0, noErase | Win32.RDW_FLUSH_TREE);
        }
    }
}
