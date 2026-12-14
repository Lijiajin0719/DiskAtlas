namespace DiskAtlas.Core.Background;

internal sealed record BackgroundProcess(int Id, int ParentId, long Created, string Name, string? Path,
    bool HasWindow, long WorkingBytes);
internal sealed record LoginItem(string Name, string? Path, string Source);
internal sealed record BackgroundService(string Id, string Name, string? Path, int ProcessId, string State,
    ServiceMode Mode, string Protection, string Fingerprint)
{
    internal bool CanChange => Mode is ServiceMode.Automatic or ServiceMode.Manual or ServiceMode.Disabled
        && Protection.Length == 0 && Fingerprint.Length != 0;
}

internal enum ServiceMode { Unknown, Automatic, Delayed, Manual, Disabled }
internal enum BackgroundView { Running, Hidden, Detached, Login, Services, Editable }

internal sealed record BackgroundSnapshot(IReadOnlyList<BackgroundProcess> Processes, IReadOnlyList<LoginItem> LoginItems,
    IReadOnlyList<BackgroundService> Services, IReadOnlyList<string> Notices)
{
    internal static readonly BackgroundSnapshot Empty = new([], [], [], []);
}

internal sealed record BackgroundRow(string Key, string Label, string? Path, string State, string Owner, string Startup,
    string Source, string Detail, string Pids, long WorkingBytes, bool Hidden = false, bool Detached = false,
    BackgroundService? Service = null, bool Login = false, bool HasService = false)
{
    internal bool Matches(string filter) => filter.Length == 0 || Label.Contains(filter, StringComparison.OrdinalIgnoreCase)
        || Path?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true
        || Service?.Id.Contains(filter, StringComparison.OrdinalIgnoreCase) == true
        || Pids.Split(", ").Contains(filter) || Source.Contains(filter, StringComparison.OrdinalIgnoreCase);
}

internal sealed class BackgroundProjection
{
    private readonly List<BackgroundRow> _running = [], _login = [], _services = [];
    private readonly Dictionary<int, BackgroundProcess> _processes;
    private readonly ILookup<string, BackgroundProcess> _images;
    private static readonly StringComparer ByPath = StringComparer.OrdinalIgnoreCase;

    internal BackgroundProjection(BackgroundSnapshot snapshot)
    {
        _processes = snapshot.Processes.ToDictionary(p => p.Id);
        _images = snapshot.Processes.ToLookup(ImageKey, ByPath);
        var registered = snapshot.LoginItems.Where(x => x.Path != null).ToLookup(x => x.Path!, ByPath);
        var hosts = snapshot.Services.Where(x => x.ProcessId > 0).ToLookup(x => x.ProcessId);
        foreach (var group in _images)
        {
            var image = group.First();
            var members = group.OrderBy(x => x.Id).ToArray();
            var linked = members.SelectMany(x => hosts[x.Id]).Distinct().ToArray();
            var login = image.Path != null && registered.Contains(image.Path);
            var source = linked.Length > 0 ? (login ? "服务 + 登录项" : "Windows 服务") : login ? "登录项" : "普通进程";
            var startup = linked.Length switch
            {
                0 => login ? "已登记" : "未匹配",
                1 when !login => Describe(linked[0].Mode),
                _ => "多项",
            };
            var owner = DescribeOwner(members, out var relation, out var detached);
            var count = members.Count(x => x.HasWindow);
            var detail = $"{relation} · {members.Length} 个进程，{count} 个带窗口";
            if (linked.Length > 0) detail += " · 服务：" + string.Join("、", linked.Select(x => x.Name));
            if (login) detail += " · 已登记登录项，实际开关以 Windows 为准";
            _running.Add(new BackgroundRow("p:" + group.Key, image.Name, image.Path, "运行中", owner, startup,
                source, detail, ProcessIds(members), Working(members), count == 0, detached,
                linked.Length == 1 && !login ? linked[0] : null, login, linked.Length > 0));
        }
        foreach (var item in snapshot.LoginItems)
        {
            var members = Members(item.Path);
            _login.Add(new BackgroundRow($"l:{item.Source}\t{item.Name}", item.Name, item.Path, RunningState(item.Path, members),
                DescribeOwner(members, out _, out _), "已登记", item.Source,
                "登录项已登记，不一定启用。请在 Windows「启动」核对开关；关闭后仍可手动打开。",
                ProcessIds(members), Working(members), Login: true));
        }
        foreach (var svc in snapshot.Services)
        {
            var members = Members(svc.Path);
            var host = _processes.GetValueOrDefault(svc.ProcessId);
            string owner = DescribeOwner(members, out _, out _);
            string detail = $"{svc.Id} · " + (svc.CanChange ? "可更改启动类型，不会终止当前服务" : svc.Protection);
            _services.Add(new BackgroundRow($"s:{svc.Id}", svc.Name, svc.Path, svc.State, owner, Describe(svc.Mode),
                "Windows 服务", detail, svc.ProcessId > 0 ? svc.ProcessId.ToString() : "",
                host?.WorkingBytes ?? -1, Service: svc, HasService: true));
        }
    }

    internal IEnumerable<BackgroundRow> Rows(BackgroundView view) => view switch
    {
        BackgroundView.Hidden => _running.Where(x => x.Hidden),
        BackgroundView.Detached => _running.Where(x => x.Detached),
        BackgroundView.Login => _login,
        BackgroundView.Services => _services,
        BackgroundView.Editable => _services.Where(x => x.Service?.CanChange == true),
        _ => _running
    };

    internal static string Describe(ServiceMode mode) => mode switch
    {
        ServiceMode.Automatic => "自动", ServiceMode.Delayed => "自动（延迟）", ServiceMode.Manual => "手动",
        ServiceMode.Disabled => "禁用", _ => "未知"
    };

    private static string ImageKey(BackgroundProcess p) => p.Path ?? $"#{p.Id}:{p.Created}";
    private BackgroundProcess[] Members(string? path) => path == null ? [] : _images[path].OrderBy(p => p.Id).ToArray();
    private static string ProcessIds(BackgroundProcess[] items) => string.Join(", ", items.Select(x => x.Id));
    private static long Working(BackgroundProcess[] items) =>
        items.Length == 0 || items.Any(x => x.WorkingBytes < 0) ? -1 : items.Sum(x => x.WorkingBytes);
    private static string RunningState(string? path, BackgroundProcess[] items) =>
        items.Length != 0 ? "运行中" : path == null ? "未知" : "未检测到";

    private string DescribeOwner(BackgroundProcess[] items, out string detail, out bool detached)
    {
        detached = false;
        if (items.Length == 0)
        {
            detail = "没有匹配的运行路径";
            return "未识别";
        }
        if (items.Any(p => p.HasWindow))
        {
            detail = "同一程序有可见窗口";
            return "主窗运行中";
        }

        var exited = false;
        foreach (var child in items)
        {
            if (child.Created <= 0 || child.ParentId <= 0 || child.ParentId == child.Id) continue;
            if (!_processes.TryGetValue(child.ParentId, out var parent) ||
                (parent.Created > 0 && parent.Created > child.Created))
            {
                exited = true;
                continue;
            }
            if (parent.Created <= 0 || !parent.HasWindow || parent.Path == null || child.Path == null) continue;
            if (!ByPath.Equals(Path.GetDirectoryName(parent.Path), Path.GetDirectoryName(child.Path))) continue;
            detail = $"同目录父进程 {parent.Name}（PID {parent.Id}）有可见窗口";
            return "父窗运行中";
        }
        if (exited)
        {
            detached = true;
            detail = "至少一个原父进程已退出，不代表主程序一定关闭";
            return "父进程退出";
        }
        detail = "未发现匹配的前台窗口，主程序可能在托盘或其他会话中";
        return "未见主窗";
    }
}
