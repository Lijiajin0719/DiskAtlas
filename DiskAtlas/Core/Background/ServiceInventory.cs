using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DiskAtlas.Native;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace DiskAtlas.Core.Background;

internal interface IServiceSettings : IDisposable
{
    BackgroundService Read();
    void SetMode(ServiceMode mode);
}

internal static class ServiceEdits
{
    internal static BackgroundService Apply(BackgroundService selected, ServiceMode target, IServiceSettings settings)
    {
        if (target is not (ServiceMode.Manual or ServiceMode.Automatic or ServiceMode.Disabled) ||
            target == selected.Mode || !selected.CanChange)
            throw new InvalidOperationException(L10n.T("该项不能这样更改。", "This change is not supported."));
        var live = settings.Read();
        if (!live.CanChange || live.Mode != selected.Mode || !SameService(selected, live))
            throw new InvalidOperationException(L10n.T("服务配置或权限已变化，请刷新后重新确认。", "Service settings or permissions changed. Refresh and confirm again."));
        settings.SetMode(target);
        var updated = settings.Read();
        if (updated.Mode != target || !SameService(selected, updated))
            throw new InvalidOperationException(L10n.T("写入后未能确认结果，请刷新并在 Windows 服务中核对。", "The change could not be verified. Refresh and check Windows Services."));
        return updated;
    }

    internal static bool SameService(BackgroundService a, BackgroundService b) =>
        a.Id == b.Id && a.Fingerprint == b.Fingerprint && a.Path == b.Path;
}

internal static class ServiceInventory
{
    private const int QueryConfig = 1, ChangeConfig = 2, ListDependents = 8, OwnProcess = 0x10;
    private const int ErrorMoreData = 234;
    private const int MaxConfig = 8192;

    private static readonly Dictionary<string, (string File, string[] Publishers)> Helpers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Steam Client Service"] = ("steamservice.exe", ["Valve Corp.", "Valve Corporation"]),
        ["Bonjour Service"] = ("mDNSResponder.exe", ["Apple Inc.", "Apple Inc"]),
        ["Apple Mobile Device Service"] = ("AppleMobileDeviceService.exe", ["Apple Inc.", "Apple Inc"]),
        ["iPod Service"] = ("iPodService.exe", ["Apple Inc.", "Apple Inc"]),
        ["OptionsPlusUpdaterService"] = ("logioptionsplus_updater.exe", ["Logitech Inc", "Logitech Inc."]),
        ["LogiLampArrayService"] = ("logi_lamparray_service.exe", ["Logitech Inc", "Logitech Inc."]),
        ["CorsairService"] = ("Corsair.Service.exe", ["Corsair Memory, Inc.", "Corsair Memory, Inc"]),
        ["Razer Chroma SDK Service"] = ("RzSDKService.exe", ["Razer Inc.", "Razer USA Ltd."]),
        ["Razer Chroma SDK Server"] = ("RzSDKServer.exe", ["Razer Inc.", "Razer USA Ltd."]),
        ["NVIDIA FrameView SDK service"] = ("FrameViewBridge.exe", ["NVIDIA Corporation"]),
        ["EpicOnlineServices"] = ("EpicOnlineServicesHost.exe", ["Epic Games, Inc.", "Epic Games, Inc"]),
    };

    internal static void Collect(List<BackgroundService> items, CancellationToken token)
    {
        using var manager = OpenSCManagerW(null, null, 5);
        if (manager.IsInvalid) throw new Win32Exception();
        const int length = 256 * 1024;
        var buffer = Marshal.AllocHGlobal(length);
        int resume = 0;
        try
        {
            int size = Marshal.SizeOf<StatusEntry>();
            do
            {
                token.ThrowIfCancellationRequested();
                bool ok = EnumServicesStatusExW(manager, 0, 0x30, 3, buffer, length, out _, out int count, ref resume, null);
                int error = Marshal.GetLastWin32Error();
                if (!ok && (error != ErrorMoreData || count == 0)) throw new Win32Exception(error);
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var current = Marshal.PtrToStructure<StatusEntry>(buffer + i * size);
                    string id = Text(current.Id);
                    string name = Text(current.Display);
                    string state = current.State switch
                    {
                        1 => L10n.T("已停止", "Stopped"), 2 => L10n.T("启动中", "Starting"), 3 => L10n.T("停止中", "Stopping"), 4 => L10n.T("运行中", "Running"),
                        5 => L10n.T("恢复中", "Resuming"), 6 => L10n.T("暂停中", "Pausing"), 7 => L10n.T("已暂停", "Paused"), _ => L10n.T("未知", "Unknown")
                    };
                    var row = new BackgroundService(id, name, null, current.Pid, state, ServiceMode.Unknown,
                        L10n.T("无权读取详细配置，或服务已移除", "Access denied or service removed"), "");
                    using var handle = OpenServiceW(manager, id, QueryConfig);
                    if (!handle.IsInvalid)
                    {
                        try { row = Inspect(handle, row, manager); }
                        catch (Win32Exception) { }
                    }
                    items.Add(row);
                }
                if (ok) break;
            } while (resume != 0);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static IServiceSettings Open(BackgroundService selected) => new Settings(selected);

    private sealed class Settings : IServiceSettings
    {
        private readonly BackgroundService _row;
        private readonly ServiceHandle _handle;
        private readonly FileStream _pin;

        internal Settings(BackgroundService row)
        {
            _row = row;
            using var manager = OpenSCManagerW(null, null, 1);
            if (manager.IsInvalid) throw new Win32Exception();
            _handle = OpenServiceW(manager, row.Id, QueryConfig | ListDependents | ChangeConfig);
            if (_handle.IsInvalid) throw new Win32Exception();
            try
            {
                if (!row.CanChange || row.Path == null || !TrustedLocation(row.Path))
                    throw new InvalidOperationException(L10n.T("无法核对服务文件。", "Could not verify the service executable."));
                _pin = File.Open(row.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch { _handle.Dispose(); throw; }
        }
        public BackgroundService Read() => Inspect(_handle, _row, null);
        public void SetMode(ServiceMode mode)
        {
            int start = mode switch
            {
                ServiceMode.Automatic => 2, ServiceMode.Manual => 3, ServiceMode.Disabled => 4,
                _ => throw new InvalidOperationException(L10n.T("无效的启动方式。", "Invalid startup type."))
            };
            if (!ChangeServiceConfigW(_handle, -1, start, -1, 0, 0, 0, 0, 0, 0, 0))
                throw new Win32Exception();
        }
        public void Dispose()
        {
            _pin.Dispose();
            _handle.Dispose();
        }
    }

    private static BackgroundService Inspect(ServiceHandle handle, BackgroundService row, ServiceHandle? manager)
    {
        var buffer = Marshal.AllocHGlobal(MaxConfig);
        try
        {
            if (!QueryServiceConfigW(handle, buffer, MaxConfig, out _)) throw new Win32Exception();
            var config = Marshal.PtrToStructure<Configuration>(buffer);
            var binary = Text(config.Path);
            var path = BackgroundInventory.ParseExecutable(binary);
            string account = Text(config.Account);
            bool linked = Text(config.Dependencies).Length != 0 || Text(config.Group).Length != 0;
            int? Info(int type) => QueryServiceConfig2W(handle, type, buffer, MaxConfig, out _)
                ? Marshal.ReadInt32(buffer) : null;
            int? delayed = config.Start == 2 || Helpers.ContainsKey(row.Id) ? Info(3) : 0;
            var mode = config.Start switch
            {
                2 when delayed == 0 => ServiceMode.Automatic,
                2 when delayed == 1 => ServiceMode.Delayed,
                3 => ServiceMode.Manual, 4 => ServiceMode.Disabled, _ => ServiceMode.Unknown
            };
            var item = row with { Path = path, Mode = mode };
            BackgroundService ReadOnly(string reason) => item with { Protection = reason, Fingerprint = "" };
            if (config.Type != OwnProcess || config.Error > 1) return ReadOnly(L10n.T("系统或共享服务，不能在此更改", "System and shared services cannot be edited here"));
            if (linked) return ReadOnly(L10n.T("存在服务依赖或启动组，不能在此更改", "This service has dependencies or belongs to a startup group"));
            if (mode == ServiceMode.Delayed) return ReadOnly(L10n.T("已设置延迟启动，请保留该启动条件", "This service uses delayed startup"));
            if (mode == ServiceMode.Unknown || delayed != 0) return ReadOnly(L10n.T("未能核实完整的启动条件", "The startup conditions could not be verified"));
            if (!Helpers.ContainsKey(row.Id)) return ReadOnly(L10n.T("不属于已核验的第三方辅助服务", "Not a verified third-party helper"));
            if (Info(8) != 0 || Info(12) != 0) return ReadOnly(L10n.T("服务有触发条件或保护限制，或无法核实", "Service triggers or protection settings are present or could not be verified"));
            if (path == null) return ReadOnly(L10n.T("未能确认服务程序路径", "Could not verify the service path"));

            using var check = manager == null ? null : OpenServiceW(manager, row.Id, ListDependents | ChangeConfig);
            if (check?.IsInvalid == true)
                return ReadOnly(L10n.T("当前账户没有更改此服务的权限", "Your account cannot change this service"));
            if (!EnumDependentServicesW(check ?? handle, 3, 0, 0, out _, out int n) || n != 0)
                return ReadOnly(L10n.T("存在依赖项，或依赖关系无法确认", "Dependencies exist or could not be checked"));
            if (!TrustedHelper(row.Id, path, out var hash))
                return ReadOnly(L10n.T("未能核实本机策略、路径或签名", "Could not verify local policy, path or signature"));
            var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{row.Id}\0{binary}\0{account}\0{config.Type}\0{config.Error}\0{hash}")));
            return item with { Protection = "", Fingerprint = fingerprint };
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static bool IsHelper(string id, string file, string publisher) =>
        Helpers.TryGetValue(id, out var helper) && helper.File.Equals(file, StringComparison.OrdinalIgnoreCase)
        && helper.Publishers.Contains(publisher, StringComparer.OrdinalIgnoreCase);

    private static bool TrustedLocation(string path)
    {
        var roots = new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 };
        return roots.Select(x => Environment.GetFolderPath(x, Environment.SpecialFolderOption.DoNotVerify))
            .Any(d => d.Length != 0 && path.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase))
            && BackgroundInventory.LocalFolder(Path.GetDirectoryName(path)!)
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
    }

    private static bool TrustedHelper(string id, string path, out string hash)
    {
        hash = "";
        try
        {
            if (!Environment.UserDomainName.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) return false;
            using var management = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Provisioning\OMADM\Accounts", false);
            if (management?.SubKeyCount > 0 || !TrustedLocation(path)) return false;
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 128L * 1024 * 1024 || !Win32.TryVerifySigned(path, out bool signed) || !signed) return false;
            using var signer = X509Certificate.CreateFromSignedFile(path);
            using var cert = new X509Certificate2(signer);
            if (!IsHelper(id, Path.GetFileName(path), cert.GetNameInfo(X509NameType.SimpleName, false))) return false;
            hash = Convert.ToHexString(SHA256.HashData(file));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or ArgumentException or System.Security.SecurityException or InvalidOperationException)
        { return false; }
    }

    private static string Text(nint value) => Marshal.PtrToStringUni(value) ?? "";

    [StructLayout(LayoutKind.Sequential)]
    private struct StatusEntry
    {
        internal nint Id, Display;
        internal int Type, State, Controls, Error, SpecificError, Checkpoint, WaitHint, Pid, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Configuration
    {
        internal int Type, Start, Error;
        internal nint Path, Group;
        internal int Tag;
        internal nint Dependencies, Account, Display;
    }

    private sealed class ServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public ServiceHandle() : base(true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ServiceHandle OpenSCManagerW(string? machine, string? db, int access);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ServiceHandle OpenServiceW(ServiceHandle manager, string id, int access);
    [DllImport("advapi32.dll")] private static extern bool CloseServiceHandle(nint handle);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool EnumServicesStatusExW(ServiceHandle manager, int level, int type, int state, nint buffer,
        int size, out int needed, out int count, ref int resume, string? group);
    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool QueryServiceConfigW(ServiceHandle handle, nint buffer, int size, out int needed);
    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool QueryServiceConfig2W(ServiceHandle handle, int type, nint buffer, int length, out int needed);
    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool EnumDependentServicesW(ServiceHandle handle, int state, nint buffer, int size, out int needed, out int count);
    [DllImport("advapi32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool ChangeServiceConfigW(ServiceHandle handle, int type, int start, int error, nint binary, nint group,
        nint tag, nint dependencies, nint account, nint password, nint display);
}
