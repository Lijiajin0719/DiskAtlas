using System.Drawing.Drawing2D;
using DiskAtlas.Core.Content;
using DiskAtlas.Infra;

namespace DiskAtlas.UI;

public sealed partial class FullTextPage
{
    private readonly Dictionary<(string,float,float,FontStyle),Font> _faces = new();
    private Font Face(string name,float points,FontStyle style = FontStyle.Regular)
    {
        var key = (name,Theme.FontScale,points,style);
        if (!_faces.TryGetValue(key,out var font)) _faces[key] = font = Theme.MakeFont(name,points,style);
        return font;
    }

    public void ApplyTheme()
    {
        _layoutReady = false;
        var t = _shell.Theme;
        _small = Face(t.FontBody.Name, 9f);
        _smallBold = Face(t.FontBody.Name, 9f, FontStyle.Bold);
        _tiny = Face(t.FontBody.Name, 7.875f);
        _tinyBold = Face(t.FontBody.Name, 7.5f, FontStyle.Bold);
        Font = t.FontBody;
        BackColor = _tabsBar.BackColor = _tabs.BackColor = _workHost.BackColor = t.Background;
        _indexChip.BackColor = _gridCard.BackColor = _previewCard.BackColor = _searchCard.BackColor =
            _badge.BackColor = t.Surface;
        _separator.BackColor = t.Border;
        _splitter.ApplyTheme();
        _previewSplitter.ApplyTheme();
        _searchBox.ApplyTheme();
        _searchBox.Controls[0].Font = Face(t.FontBody.Name, 11.25f);
        _searchBox.Controls[0].Height = _searchBox.Controls[0].PreferredSize.Height;
        _searchBox.Controls[0].Top = (_searchBox.Height - _searchBox.Controls[0].Height) / 2;
        foreach (Control p in new Control[] { this, _gridCard, _previewCard, _searchCard, _tabsBar, _indexChip, _findFrame })
        {
            foreach (Control c in p.Controls)
            {
                if (c is not (Command or Label or ThemedCheckBox)) continue;
                c.Font = _small;
                c.ForeColor = t.TextSecondary;
                c.BackColor = p.BackColor;
                c.Invalidate();
            }
        }
        _scope.Font = _type.Font = _small;
        _header.FitToTheme();
        _resultCount.ForeColor = _previewTitle.ForeColor = _matchHeader.ForeColor = t.TextPrimary;
        _go.Font = _resultCount.Font = t.FontBodyMedium;
        _matchHeader.Font = _smallBold;
        _previewTitle.Font = _pagePrev.Font = _pageNext.Font = t.FontSubtitle;
        _advanced.Font = t.FontBody;
        _previewPath.Font = _findCount.Font = _metadata.Font = _footLabel.Font = _toggleColumns.Font = t.FontCaption;
        foreach (var title in _colTitles)
        {
            title.Font = _smallBold;
            title.BackColor = t.HeaderSurface;
        }
        foreach (var frame in _filters.Append(_findFrame).Append(_nameFrame))
        {
            frame.Font = frame.Editor.Font = frame.Compact ? _tiny : _small;
            frame.RefreshStyle();
        }
        Ui.StyleGrid(_grid, t);
        _grid.ScrollBars = ScrollBars.Vertical;
        _grid.ColumnHeadersVisible = _grid.AllowUserToResizeColumns = false;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.None;
        _grid.RowTemplate.Height = D(44);
        foreach (DataGridViewRow row in _grid.Rows) if (row.Height != D(44)) row.Height = D(44);
        _grid.DefaultCellStyle.Font = _grid.AlternatingRowsDefaultCellStyle.Font = _small;
        _grid.DefaultCellStyle.Padding = _grid.AlternatingRowsDefaultCellStyle.Padding = new Padding(D(7),0,D(4),0);
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        foreach (DataGridViewColumn column in _grid.Columns)
        {
            column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            column.MinimumWidth = 10;
            column.DefaultCellStyle.Font = _small;
            column.DefaultCellStyle.Padding = _grid.DefaultCellStyle.Padding;
        }
        _preview.BackColor = _matches.BackColor = t.Surface;
        _preview.ForeColor = _matches.ForeColor = t.TextPrimary;
        _preview.Font = Face(t.FontBody.Name, 9.75f);
        _matches.Font = _small;
        _matches.ItemHeight = D(34);
        _floatForm?.ApplyDocumentTheme();
        _detailBtn.Invalidate();
        _detailPopup?.ApplyTheme();
        _layoutReady = true;
        UpdateSummary();
        LayoutPage();
        if (_selected != null) HighlightPreview();
        UpdateIndexStatus();
        Invalidate(true);
    }

    private void PaintGridSelection(object? sender, DataGridViewRowPrePaintEventArgs e)
    {
        var t = _shell.Theme;
        bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
        bool current = _grid.Focused && _grid.CurrentCellAddress.Y == e.RowIndex;
        bool highContrast = SystemInformation.HighContrast;
        Color fill = highContrast ? (selected ? SystemColors.Highlight : SystemColors.Window)
            : selected ? t.PrimarySubtle : _grid.HoverRow == e.RowIndex ? t.SurfaceHover : t.Surface;
        // Paint the complete row once in device pixels, not one DGV cell background
        // at a time. No native border, alternating-row edge, or focus box remains.
        var state = e.Graphics.Save();
        e.Graphics.SmoothingMode = SmoothingMode.None;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.None;
        using (var brush = new SolidBrush(fill))
            e.Graphics.FillRectangle(brush, Rectangle.Intersect(e.RowBounds, e.ClipBounds));
        if (selected || current)
        {
            using var accent = new SolidBrush(highContrast
                ? (selected ? SystemColors.HighlightText : SystemColors.WindowText)
                : current ? t.PrimarySolid : t.Primary);
            e.Graphics.FillRectangle(accent, e.RowBounds.X, e.RowBounds.Y + D(current ? 3 : 1),
                D(current ? 4 : 3), Math.Max(1, e.RowBounds.Height - D(current ? 6 : 2)));
        }
        e.Graphics.Restore(state);
        e.PaintParts = DataGridViewPaintParts.ContentForeground;
    }

    private void PaintResultCell(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.ColumnIndex < 0 || e.RowIndex < 0 || e.RowIndex >= _hits.Count || e.Graphics == null) return;
        e.Handled = true;
        var g = e.Graphics;
        var t = _shell.Theme;
        var hit = _hits[e.RowIndex];
        var r = e.CellBounds;
        bool selected = (e.State & DataGridViewElementStates.Selected) != 0;
        int left = D(9);
        if (e.ColumnIndex == 0 && r.Width > D(88))
        {
            PaintBadge(g, new Rectangle(r.X+left, r.Y+(r.Height-D(19))/2, D(32), D(19)), hit.Ext);
            left += D(40);
        }
        Color ink = SystemInformation.HighContrast
            ? (selected ? SystemColors.HighlightText : SystemColors.WindowText) : t.TextPrimary;
        TextRenderer.DrawText(g, e.FormattedValue?.ToString() ?? "", _small,
            new Rectangle(r.X+left,r.Y,Math.Max(1,r.Width-left-D(6)),r.Height),
            ink, Line | TextFormatFlags.PreserveGraphicsClipping);
    }

    private void PaintBadge(Graphics g, Rectangle r, string ext)
    {
        var t = _shell.Theme;
        bool green = ext is "txt" or "log" or "xls" or "xlsx" or "csv";
        bool amber = ext is "ppt" or "pptx" or "pdf";
        var bg = green ? t.SuccessSubtle : amber ? t.WarningSubtle : t.PrimarySubtle;
        var fg = green ? t.Success : amber ? t.Warning : t.Primary;
        Round(g, r, D(5), bg);
        TextRenderer.DrawText(g, ext.ToUpperInvariant(), _tinyBold, r, fg, Line | TextFormatFlags.HorizontalCenter);
    }

    private void PaintMatch(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _matches.Items.Count) return;
        var t = _shell.Theme;
        bool active = (e.State & DrawItemState.Selected) != 0;
        var r = e.Bounds;
        using var brush = new SolidBrush(t.Surface);
        e.Graphics.FillRectangle(brush,r);
        r.Height = Math.Max(1,r.Height-D(4));
        if (active) Round(e.Graphics, r, D(7), t.PrimarySubtle);
        int col = D(e.Index < 99 ? 22 : 30);
        TextRenderer.DrawText(e.Graphics, (e.Index+1).ToString(), _small, new Rectangle(r.Left+D(9),r.Y,col,r.Height),
            active ? t.Primary : t.TextMuted, Line);
        TextRenderer.DrawText(e.Graphics, _matches.Items[e.Index]?.ToString(), active ? _smallBold : _small,
            new Rectangle(r.Left+D(9)+col,r.Y,Math.Max(1,r.Width-col-D(16)),r.Height), active ? t.TextPrimary : t.TextSecondary, Line);
    }
}
