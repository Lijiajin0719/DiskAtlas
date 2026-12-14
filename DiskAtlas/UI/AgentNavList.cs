using System.Collections.ObjectModel;

namespace DiskAtlas.UI;

internal sealed class AgentNavList : Control, IWheelScrollTarget
{
    private readonly System.Windows.Forms.Timer _wheel = new() { Interval = 12 };
    private int _index = -1, _rowHeight = 54, _hover = -1;
    private double _offset, _target, _from;
    private long _started, _lastTyped;
    private int _grab = -1, _batch;
    private string _prefix = "";

    internal AgentNavList()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        AccessibleRole = AccessibleRole.List;
        TabStop = true;
        Items = new ItemCollection(this);
        _wheel.Tick += (_, _) =>
        {
            double time = Math.Clamp((Environment.TickCount64 - _started) / 78d, 0, 1);
            double remaining = 1 - time;
            Scroll(_target - (_target - _from) * remaining * remaining);
            if (time >= 1) _wheel.Stop();
        };
    }

    internal ItemCollection Items { get; }
    internal event DrawItemEventHandler? DrawItem;
    internal event EventHandler? SelectedIndexChanged;
    internal object? SelectedItem => _index >= 0 && _index < Items.Count ? Items[_index] : null;
    internal int SelectedIndex
    {
        get => _index;
        set => SelectItem(value, true);
    }
    internal int ItemHeight
    {
        get => _rowHeight;
        set { if (value > 0 && value != _rowHeight) { _rowHeight = value; Reflow(); } }
    }

    private int D(int n) => Math.Max(1, LogicalToDeviceUnits(n));
    internal int Offset => (int)Math.Round(_offset);
    internal int MaxOffset => Math.Max(0, Items.Count * ItemHeight - ClientSize.Height);
    private int Gutter => D(15);
    private int ContentWidth => Math.Max(0, ClientSize.Width - (MaxOffset > 0 ? Gutter : D(2)));

    internal Rectangle ScrollThumb
    {
        get
        {
            if (MaxOffset == 0 || Height <= 2 * D(4)) return Rectangle.Empty;
            int top = D(4), track = Height - top * 2;
            int height = Math.Clamp((int)((long)track * Height / (Items.Count * ItemHeight)), Math.Min(track, D(27)), track);
            int y = top + (int)Math.Round(_offset / MaxOffset * (track - height));
            return new Rectangle(Width - (Gutter + D(5)) / 2, y, D(5), height);
        }
    }

    internal Rectangle GetItemRectangle(int index) => new(0, index * ItemHeight - Offset, ContentWidth, ItemHeight);

    internal int IndexFromPoint(Point p)
    {
        if (p.X < 0 || p.X >= ContentWidth || p.Y < 0 || p.Y >= Height) return -1;
        int index = (p.Y + Offset) / ItemHeight;
        return index < Items.Count ? index : -1;
    }

    internal void BeginUpdate() => _batch++;
    internal void EndUpdate()
    {
        if (_batch > 0 && --_batch == 0) Reflow();
    }

    private void Reflow()
    {
        _wheel.Stop();
        _target = _offset = Math.Clamp(_offset, 0, MaxOffset);
        Invalidate();
    }

    private void Scroll(double value)
    {
        int previous = Offset;
        _offset = Math.Clamp(value, 0, MaxOffset);
        if (previous == Offset) return;
        _hover = -1;
        Invalidate();
    }

    internal void SelectItem(int index, bool reveal)
    {
        if (index < -1 || index >= Items.Count) return;
        if (reveal && index >= 0)
        {
            int edge = index * ItemHeight;
            if (edge < Offset || edge + ItemHeight > Offset + Height)
            {
                _wheel.Stop();
                _target = edge < Offset ? edge : edge + ItemHeight - Height;
                Scroll(_target);
                _target = _offset;
            }
        }
        if (_index == index) return;
        int previous = _index;
        _index = index;
        if (previous >= 0) Invalidate(GetItemRectangle(previous));
        if (index >= 0)
        {
            Invalidate(GetItemRectangle(index));
            AccessibilityNotifyClients(AccessibleEvents.Selection, index);
        }
        SelectedIndexChanged?.Invoke(this, EventArgs.Empty);
    }

    protected override void OnResize(EventArgs e)
    {
        Reflow();
        base.OnResize(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        using var surface = new SolidBrush(BackColor);
        e.Graphics.FillRectangle(surface, e.ClipRectangle);
        if (Items.Count == 0) return;
        int first = Offset / ItemHeight, last = Math.Min(Items.Count - 1, (Offset + Height) / ItemHeight);
        for (int i = first; i <= last; i++)
        {
            var row = GetItemRectangle(i);
            if (!row.IntersectsWith(e.ClipRectangle)) continue;
            var state = i == _index ? DrawItemState.Selected : DrawItemState.None;
            if (i == _hover && Enabled) state |= DrawItemState.HotLight;
            if (i == _index && Focused && ShowFocusCues) state |= DrawItemState.Focus;
            DrawItem?.Invoke(this, new DrawItemEventArgs(e.Graphics, Font, row, i, state, ForeColor, BackColor));
        }
        var thumb = ScrollThumb;
        if (!thumb.IsEmpty)
        {
            var theme = Theme.Current;
            using var fill = new SolidBrush(_grab >= 0 ? theme.Primary : theme.BorderStrong);
            Theme.FillRoundedRectangle(e.Graphics, fill, thumb, (thumb.Width + 1) / 2);
        }
    }

    public bool HandleWheel(int delta)
    {
        if (!Enabled || !Visible || MaxOffset == 0 || delta == 0) return false;
        int lines = SystemInformation.MouseWheelScrollLines;
        if (lines == 0) return true;
        double step = lines < 0 ? Math.Max(ItemHeight, Height - ItemHeight) : Math.Min(lines, 8) * ItemHeight;
        _target = Math.Clamp((_wheel.Enabled ? _target : _offset) -
            delta * step / SystemInformation.MouseWheelScrollDelta, 0, MaxOffset);
        _started = Environment.TickCount64;
        Scroll(_offset + (_target - _offset) * .35);
        _from = _offset;
        if (Offset != (int)Math.Round(_target)) _wheel.Start();
        else _wheel.Stop();
        return true;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        if (HandleWheel(e.Delta)) { if (e is HandledMouseEventArgs handled) handled.Handled = true; }
        else base.OnMouseWheel(e);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && e.X >= ContentWidth && MaxOffset > 0 && !ScrollThumb.IsEmpty)
        {
            _wheel.Stop();
            var thumb = ScrollThumb;
            _grab = e.Y >= thumb.Top && e.Y < thumb.Bottom ? e.Y - thumb.Top : thumb.Height / 2;
            Capture = true;
            Drag(e.Y);
            return;
        }
        int index = IndexFromPoint(e.Location);
        if ((e.Button is MouseButtons.Left or MouseButtons.Right) && index >= 0)
        {
            Focus();
            if (e.Button == MouseButtons.Left) SelectItem(index, false);
        }
        base.OnMouseDown(e);
    }

    private void Drag(int y)
    {
        int travel = Height - D(4) * 2 - ScrollThumb.Height;
        if (travel > 0) Scroll((y - _grab - D(4)) * (double)MaxOffset / travel);
        _target = _offset;
        Invalidate(new Rectangle(ContentWidth, 0, Gutter, Height));
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_grab >= 0) { Drag(e.Y); return; }
        SetHover(IndexFromPoint(e.Location));
        base.OnMouseMove(e);
    }

    private void SetHover(int index)
    {
        if (_hover == index) return;
        int prior = _hover;
        _hover = index;
        if (prior >= 0) Invalidate(GetItemRectangle(prior));
        if (index >= 0) Invalidate(GetItemRectangle(index));
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        SetHover(-1);
        base.OnMouseLeave(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && _grab >= 0) Capture = false;
        base.OnMouseUp(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        if (!Capture) { _grab = -1; Invalidate(); }
        base.OnMouseCaptureChanged(e);
    }

    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    protected override bool IsInputKey(Keys keyData) => (keyData & Keys.KeyCode) is
        Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Items.Count == 0 || e.Handled) return;
        int page = Math.Max(1, Height / ItemHeight);
        int index = e.KeyCode switch
        {
            Keys.Up => _index - 1, Keys.Down => _index + 1,
            Keys.PageUp => _index - page, Keys.PageDown => _index + page,
            Keys.Home => 0, Keys.End => Items.Count - 1, _ => int.MinValue
        };
        if (index != int.MinValue)
        {
            SelectedIndex = Math.Clamp(index, 0, Items.Count - 1);
            e.SuppressKeyPress = true;
        }
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);
        if (e.Handled || char.IsControl(e.KeyChar) || Items.Count == 0) return;
        long now = Environment.TickCount64;
        _prefix = now - _lastTyped > 900 ? e.KeyChar.ToString() : _prefix + e.KeyChar;
        _lastTyped = now;
        for (int i = 0; i < Items.Count; i++)
        {
            int index = ((_prefix.Length == 1 ? _index + 1 : Math.Max(0, _index)) + i) % Items.Count;
            if (!Items[index].ToString()!.StartsWith(_prefix, StringComparison.CurrentCultureIgnoreCase)) continue;
            SelectedIndex = index;
            e.Handled = true;
            break;
        }
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new ListAccess(this);
    protected override void Dispose(bool disposing) { if (disposing) _wheel.Dispose(); base.Dispose(disposing); }

    internal sealed class ItemCollection(AgentNavList owner) : Collection<object>
    {
        public new int Add(object item) { int index = Count; base.Add(item); return index; }
        protected override void InsertItem(int index, object item)
        {
            base.InsertItem(index, item);
            if (owner._batch == 0) owner.Reflow();
        }
        protected override void ClearItems()
        {
            owner.SelectItem(-1, false);
            base.ClearItems();
            owner.Reflow();
        }
    }

    private sealed class ListAccess(AgentNavList owner) : ControlAccessibleObject(owner)
    {
        public override int GetChildCount() => owner.Items.Count;
        public override AccessibleObject? GetChild(int index) =>
            (uint)index < (uint)owner.Items.Count ? new RowAccess(owner, index) : null;
        public override AccessibleObject? GetSelected() => GetChild(owner.SelectedIndex);
        public override AccessibleObject? GetFocused() => owner.Focused ? GetSelected() ?? this : null;
        public override AccessibleObject? HitTest(int x, int y) =>
            GetChild(owner.IndexFromPoint(owner.PointToClient(new Point(x, y)))) ?? base.HitTest(x, y);
    }

    private sealed class RowAccess(AgentNavList owner, int index) : AccessibleObject
    {
        public override string? Name
        {
            get => (uint)index < (uint)owner.Items.Count ? owner.Items[index].ToString() : null;
            set { }
        }
        public override AccessibleObject Parent => owner.AccessibilityObject;
        public override AccessibleRole Role => AccessibleRole.ListItem;
        public override Rectangle Bounds => owner.RectangleToScreen(Rectangle.Intersect(owner.ClientRectangle, owner.GetItemRectangle(index)));
        public override AccessibleStates State => AccessibleStates.Selectable | AccessibleStates.Focusable |
            (owner.SelectedIndex == index ? AccessibleStates.Selected | (owner.Focused ? AccessibleStates.Focused : AccessibleStates.None) : AccessibleStates.None) |
            (owner.GetItemRectangle(index).IntersectsWith(owner.ClientRectangle) ? AccessibleStates.None : AccessibleStates.Offscreen);
        public override string DefaultAction => L10n.T("选择", "Select");
        public override void DoDefaultAction() => owner.SelectedIndex = index;
        public override void Select(AccessibleSelection flags)
        {
            if ((flags & AccessibleSelection.TakeFocus) != 0) owner.Focus();
            if ((flags & (AccessibleSelection.TakeSelection | AccessibleSelection.AddSelection)) != 0)
                owner.SelectedIndex = index;
        }
    }
}
