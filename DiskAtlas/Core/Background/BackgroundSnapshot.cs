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
            var source = linked.Length > 0 ? (login ? L10n.T("服务 + 登录项", "Service + sign-in") : L10n.T("Windows 服务", "Services")) : login ? L10n.T("登录项", "Sign-in item") : L10n.T("普通进程", "Process");
            var startup = linked.Length switch
            {
                0 => login ? L10n.T("已登记", "Registered") : L10n.T("未匹配", "No match"),
                1 when !login => Describe(linked[0].Mode),
                _ => L10n.T("多项", "Multiple"),
            };
            var owner = DescribeOwner(members, out var relation, out var detached);
            var count = members.Count(x => x.HasWindow);
            var detail = (L10n.IsEnglish ? $"{relation} · Processes: {members.Length} · With a window: {count}" : $"{relation} · {members.Length} 个进程，{count} 个带窗口");
            if (linked.Length > 0) detail += L10n.T(" · 服务：", " · Services: ") + string.Join(L10n.T("、", ", "), linked.Select(x => x.Name));
            if (login) detail += L10n.T(" · 已登记登录项，实际开关以 Windows 为准", " · Sign-in entry found. Check Windows for its actual status.");
            _running.Add(new BackgroundRow("p:" + group.Key, image.Name, image.Path, L10n.T("运行中", "Running"), owner, startup,
                source, detail, ProcessIds(members), Working(members), count == 0, detached,
                linked.Length == 1 && !login ? linked[0] : null, login, linked.Length > 0));
        }
        foreach (var item in snapshot.LoginItems)
        {
            var members = Members(item.Path);
            _login.Add(new BackgroundRow($"l:{item.Source}\t{item.Name}", item.Name, item.Path, RunningState(item.Path, members),
                DescribeOwner(members, out _, out _), L10n.T("已登记", "Registered"), item.Source,
                L10n.T("登录项已登记，不一定启用。请在 Windows「启动」核对开关；关闭后仍可手动打开。", "A sign-in entry does not mean startup is enabled. Check Windows Settings → Apps → Startup. You can still open the app manually."),
                ProcessIds(members), Working(members), Login: true));
        }
        foreach (var svc in snapshot.Services)
        {
            var members = Members(svc.Path);
            var host = _processes.GetValueOrDefault(svc.ProcessId);
            string owner = DescribeOwner(members, out _, out _);
            string detail = $"{svc.Id} · " + (svc.CanChange ? L10n.T("可更改启动类型，不会终止当前服务", "You can change the startup type without stopping this service") : svc.Protection);
            _services.Add(new BackgroundRow($"s:{svc.Id}", svc.Name, svc.Path, svc.State, owner, Describe(svc.Mode),
                L10n.T("Windows 服务", "Services"), detail, svc.ProcessId > 0 ? svc.ProcessId.ToString() : "",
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
        ServiceMode.Automatic => L10n.T("自动", "Automatic"), ServiceMode.Delayed => L10n.T("自动（延迟）", "Auto (delayed)"), ServiceMode.Manual => L10n.T("手动", "Manual"),
        ServiceMode.Disabled => L10n.T("禁用", "Disabled"), _ => L10n.T("未知", "Unknown")
    };

    private static string ImageKey(BackgroundProcess p) => p.Path ?? $"#{p.Id}:{p.Created}";
    private BackgroundProcess[] Members(string? path) => path == null ? [] : _images[path].OrderBy(p => p.Id).ToArray();
    private static string ProcessIds(BackgroundProcess[] items) => string.Join(", ", items.Select(x => x.Id));
    private static long Working(BackgroundProcess[] items) =>
        items.Length == 0 || items.Any(x => x.WorkingBytes < 0) ? -1 : items.Sum(x => x.WorkingBytes);
    private static string RunningState(string? path, BackgroundProcess[] items) =>
        items.Length != 0 ? L10n.T("运行中", "Running") : path == null ? L10n.T("未知", "Unknown") : L10n.T("未检测到", "Not detected");

    private string DescribeOwner(BackgroundProcess[] items, out string detail, out bool detached)
    {
        detached = false;
        if (items.Length == 0)
        {
            detail = L10n.T("没有匹配的运行路径", "No matching process path");
            return L10n.T("未识别", "Unknown");
        }
        if (items.Any(p => p.HasWindow))
        {
            detail = L10n.T("同一程序有可见窗口", "This app has a visible window");
            return L10n.T("主窗运行中", "Visible");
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
            detail = (L10n.IsEnglish ? $"Parent process {parent.Name} (PID {parent.Id}) in the same folder has a visible window" : $"同目录父进程 {parent.Name}（PID {parent.Id}）有可见窗口");
            return L10n.T("父窗运行中", "Parent visible");
        }
        if (exited)
        {
            detached = true;
            detail = L10n.T("至少一个原父进程已退出，不代表主程序一定关闭", "At least one parent process has exited. The main app may still be running");
            return L10n.T("父进程退出", "Parent exited");
        }
        detail = L10n.T("未发现匹配的前台窗口，主程序可能在托盘或其他会话中", "No matching window. The app may be in the system tray or another session");
        return L10n.T("未见主窗", "None visible");
    }
}
