namespace DiskAtlas.UI;

/// <summary>WinForms still uses the HWND while Closed is delivered; the owning page disposes it.</summary>
internal sealed class ResultColumnMenu : ContextMenuStrip
{
    internal ResultColumnMenu()
    {
        AccessibleName = L10n.T("结果列选项", "Result columns");
        ThemedMenus.Apply(this);
        // Column visibility is state, so this menu keeps the check gutter the other menus drop.
        ShowImageMargin = true;
    }
    internal void ClearOptions()
    {
        foreach(var item in Items.Cast<ToolStripItem>().ToArray())item.Dispose();
    }
}
