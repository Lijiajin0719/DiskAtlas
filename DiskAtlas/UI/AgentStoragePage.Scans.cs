using DiskAtlas.Core.AgentStorage;

namespace DiskAtlas.UI;

public sealed partial class AgentStoragePage
{
    internal static Func<AgentProfile, CancellationToken, AgentInventory>? TestInventory { get; set; }
    private readonly Dictionary<AgentProfile, AgentSnapshot?> _snapshots = new();
    private readonly Dictionary<AgentProfile, CancellationTokenSource> _running = new();
    private readonly List<AgentProfile> _pending = [];
    private CancellationTokenSource? _scan, _unpack;
    private IReadOnlyList<AgentFile>? _all;
    internal bool ScansComplete => _loaded && _scan == null && _running.Count == 0 && _pending.Count == 0;

    private void CancelScans()
    {
        _scan?.Cancel();
        _unpack?.Cancel();
        foreach (var work in _running.Values) work.Cancel();
        _running.Clear();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!_ready || IsDisposed || Disposing || !Visible) return;
        if (!_loaded) RefreshNow();
        else RunQueue();
    }

    private void ClearFiles(bool scanning = true)
    {
        _unpack?.Cancel();
        _typing.Stop();
        _all = _ordered = null;
        _reviewed = null;
        _rows = [];
        Ui.SetRowCount(_files, 0);
        _files.EmptyTitle = scanning ? L10n.T("正在统计文件", "Counting files") : "";
        _files.EmptySubtitle = scanning ? L10n.T("仅读取文件信息，不读取对话正文", "Only file details are read, not chat text.") : "";
        _files.Invalidate();
        _locations.Enabled = Agent != null;
        _summary.Text = scanning ? L10n.T("统计中…", "Counting…") : "";
        Detail();
    }

    public async void RefreshNow()
    {
        if (!_ready || _working || IsDisposed || Disposing || !Visible) return;
        _loaded = true;
        var selected = Agent;
        CancelScans();
        using var work = _scan = new CancellationTokenSource();
        _pending.Clear();
        _snapshots.Clear();
        _syncing = true;
        _agents.Items.Clear();
        _syncing = false;
        ClearFiles();
        _name.Text = L10n.T("正在识别本机应用", "Finding local apps");
        _folders.Text = L10n.T("检查程序位置、本机索引和已知数据目录", "Checking app locations, the local index, and known data folders.");
        _apps.Text = L10n.T("本机应用", "Local apps");
        _add.Enabled = false;
        try
        {
            var result = await Task.Run(() => _discover(work.Token), work.Token);
            if (!_ready || work.IsCancellationRequested) return;
            _pending.AddRange(result.Concat(_custom).Distinct());
            _agents.BeginUpdate();
            foreach (var agent in _pending) _agents.Items.Add(agent);
            _agents.EndUpdate();
            UpdateProgress();
            if (_pending.Count > 0)
            {
                int prior = _pending.FindIndex(a => selected != null && a.Id == selected.Id && a.Name == selected.Name &&
                    (!a.ReadOnly || a.Roots.SequenceEqual(selected.Roots, StringComparer.OrdinalIgnoreCase)));
                _agents.SelectedIndex = Math.Max(0, prior);
            }
            else Empty(L10n.T("没有识别到本地数据",
                "No local data found"), L10n.T("可用「指定目录」检查自定义的应用数据目录",
                "Use Add folder to check a custom data folder."));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (AgentPaths.Expected(ex))
        {
            if (_ready && !work.IsCancellationRequested) Empty(L10n.T("无法完成识别",
                "Could not finish finding apps"), L10n.T("请检查目录访问权限后重新扫描",
                "Check folder permissions and rescan."));
        }
        finally
        {
            if (_ready && _scan == work)
            {
                _scan = null;
                _add.Enabled = !_isolated;
                RunQueue();
            }
        }
    }

    private void UpdateProgress()
    {
        int total = _agents.Items.Count;
        var title = L10n.T("本机应用", "Local apps");
        _apps.Text = _snapshots.Count == total ? $"{title}  {total}" : $"{title}  {_snapshots.Count}/{total}";
    }

    // One serial prefetch. A user selection can take the second slot immediately.
    private void RunQueue()
    {
        if (_scan != null || _pending.Count == 0 || !Visible || !_ready || _running.Count >= 2) return;
        int index = Agent is { } selected ? _pending.IndexOf(selected) : -1;
        if (index < 0 && _running.Count != 0) return;
        index = Math.Max(0, index);
        var next = _pending[index];
        _pending.RemoveAt(index);
        ScanProfile(next);
    }

    private async void ScanProfile(AgentProfile profile)
    {
        using var work = new CancellationTokenSource();
        _running.Add(profile, work);
        var fixture = _isolated ? TestInventory : null;
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var inventory = fixture?.Invoke(profile, work.Token) ?? AgentInventory.Scan(profile, _vault, work.Token);
                return AgentSnapshot.Create(inventory, work.Token).Snapshot;
            }, work.Token);
            if (!_ready || work.IsCancellationRequested) return;
            _snapshots[profile] = snapshot;
            if (Agent == profile) Present(profile, snapshot);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex) when (AgentPaths.Expected(ex))
        {
            if (!_ready || work.IsCancellationRequested) return;
            _snapshots[profile] = null;
            if (Agent == profile) Empty(L10n.T("无法读取数据目录",
                "Cannot read the data folder"), L10n.T("请检查访问权限后重新扫描",
                "Check permissions and rescan."));
        }
        finally
        {
            if (_ready && _running.TryGetValue(profile, out var active) && active == work)
            {
                _running.Remove(profile);
                UpdateProgress();
                RunQueue();
            }
        }
    }

    private void Empty(string title, string subtitle)
    {
        _name.Text = _files.EmptyTitle = title;
        _folders.Text = _files.EmptySubtitle = subtitle;
        _summary.Text = "";
        _files.Invalidate();
    }

    private void LoadAgent()
    {
        if (Agent is not { } agent) return;
        _unpack?.Cancel();
        _typing.Stop();
        _reviewed = null;
        _syncing = true;
        try
        {
            _filter.SelectedIndex = 0;
            _search.Clear();
        }
        finally { _syncing = false; }

        _locations.Enabled = true;
        if (_snapshots.TryGetValue(agent, out var snapshot))
        {
            if (snapshot != null) Present(agent, snapshot);
            else
            {
                ClearFiles(false);
                Empty(L10n.T("无法读取数据目录", "Cannot read the data folder"), L10n.T("请检查访问权限后重新扫描", "Check permissions and rescan."));
            }
            return;
        }
        ClearFiles();
        _name.Text = agent.Name;
        _folders.Text = agent.Roots.Length == 0 ? L10n.T("未识别到本机数据目录", "No local data folder found") : string.Join("  ·  ", agent.Roots);
        RunQueue();
    }

    private void Present(AgentProfile agent, AgentSnapshot data, AgentFile? select = null, int index = 0)
    {
        _all = data.View(agent.Id, _vault);
        _ordered = null;
        string partial = data.Limited || data.Skipped > 0 ? L10n.T("部分统计 · ", "Partial · ") : "";
        _name.Text = $"{agent.Name}   {partial}{Ui.FormatSize(data.Bytes)}";
        _folders.Text = L10n.IsEnglish
            ? $"Chats: {data.Chats:N0}   ·   Cache: {Ui.FormatSize(data.Cache)}   ·   Held: {Ui.FormatSize(data.Held)}"
            : $"会话文件 {data.Chats:N0}   ·   缓存 {Ui.FormatSize(data.Cache)}   ·   暂存 {Ui.FormatSize(data.Held)}";
        if (data.Limited)
            _folders.Text = (L10n.IsEnglish ? $"File limit: {AgentInventory.MaxFiles:N0}  ·  " : $"已达 {AgentInventory.MaxFiles:N0} 项上限  ·  ") + _folders.Text;
        if (data.Skipped > 0)
            _folders.Text = (L10n.IsEnglish ? $"Skipped: {data.Skipped:N0}  ·  " : $"跳过 {data.Skipped:N0} 项  ·  ") + _folders.Text;
        _unpack?.Cancel();
        ShowRows(_all, index, 2, true);
        if (_sort != 2 || !_descending || _filter.SelectedIndex != 0 || _search.Text.Trim().Length > 0)
            ApplyFilter(select);
    }

    private async Task UpdateFile(AgentProfile profile, AgentFile file, string? destination)
    {
        if (!_snapshots.TryGetValue(profile, out var current) || current == null) return;
        var source = Agent == profile ? _all : null;
        var replacement = destination == null ? null : file with { FullPath = destination, Held = !file.Held };
        var (snapshot, selectedIndex) = await Task.Run(() =>
        {
            var next = (source ?? current.Read(profile.Id, _vault, CancellationToken.None)).ToList();
            int index = next.IndexOf(file);
            if (index < 0) throw new IOException(L10n.T("文件已处理，列表已变化，请重新扫描以核对状态。",
                "The file was processed, but the list changed. Rescan to check its status."));
            if (replacement == null) next.RemoveAt(index);
            else next[index] = replacement;
            var rebuilt = AgentSnapshot.Create(new(next, current.Skipped, current.Limited), CancellationToken.None);
            return (rebuilt.Snapshot, replacement == null ? index : Array.IndexOf(rebuilt.Rows, replacement));
        });
        if (!_ready || !_snapshots.TryGetValue(profile, out var latest) || latest != current) return;
        _snapshots[profile] = snapshot;
        if (Agent != profile) return;
        _reviewed = null;
        if (replacement != null && _filter.SelectedIndex != 0)
        {
            _syncing = true;
            _filter.SelectedIndex = replacement.Held ? 7 : 1 + (int)replacement.Kind;
            _syncing = false;
        }
        Present(profile, snapshot, replacement, selectedIndex);
    }
}
