using System.Runtime.InteropServices;
using System.Text;

namespace DiskAtlas.Core;

/// <summary>
/// Finds which process holds a file via the Restart Manager (rstrtmgr.dll) rather than handle-table scans:
/// no admin rights needed, scoped to one file, returns in milliseconds.
/// </summary>
public static class LockFinder
{
    private const int ErrorSuccess = 0;
    private const int ErrorMoreData = 234;
    private const int CchRmSessionKey = 32;

    public readonly record struct LockOwner(int ProcessId, string AppName, string ServiceName, bool IsService)
    {
        public string Display
        {
            get
            {
                if (IsService && !string.IsNullOrWhiteSpace(ServiceName))
                {
                    return L10n.IsEnglish ? $"{AppName} (service {ServiceName}, PID {ProcessId})" :
                        $"{AppName}（服务 {ServiceName}，PID {ProcessId}）";
                }

                return string.IsNullOrWhiteSpace(AppName)
                    ? $"PID {ProcessId}"
                    : L10n.IsEnglish ? $"{AppName} (PID {ProcessId})" : $"{AppName}（PID {ProcessId}）";
            }
        }
    }

    /// <summary>Processes holding the path; empty on failure, since diagnostics must not block the main operation.</summary>
    public static IReadOnlyList<LockOwner> Find(string path)
    {
        var owners = new List<LockOwner>(2);
        if (string.IsNullOrWhiteSpace(path))
        {
            return owners;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch
        {
            full = path;
        }

        uint session = 0;
        var key = new StringBuilder(CchRmSessionKey + 1);
        int result = RmStartSession(out session, 0, key);
        if (result != ErrorSuccess)
        {
            return owners;
        }

        try
        {
            string[] resources = { full };
            result = RmRegisterResources(session, (uint)resources.Length, resources,
                0, null, 0, null);
            if (result != ErrorSuccess)
            {
                return owners;
            }

            uint needed = 0;
            uint count = 0;
            uint rebootReasons;
            result = RmGetList(session, out needed, ref count, null, out rebootReasons);

            if (result == ErrorMoreData && needed > 0)
            {
                var infos = new RM_PROCESS_INFO[needed];
                count = needed;
                result = RmGetList(session, out needed, ref count, infos, out rebootReasons);
                if (result == ErrorSuccess)
                {
                    for (int i = 0; i < count && i < infos.Length; i++)
                    {
                        var info = infos[i];
                        owners.Add(new LockOwner(
                            info.Process.dwProcessId,
                            info.strAppName ?? string.Empty,
                            info.strServiceShortName ?? string.Empty,
                            info.ApplicationType == RM_APP_TYPE.RmService));
                    }
                }
            }
        }
        catch
        {
            // Treat diagnosis failure as "no holders"; never fail the delete/rename flow.
        }
        finally
        {
            RmEndSession(session);
        }

        return owners;
    }

    /// <summary>One-line holder description for error messages; null when nobody holds the file.</summary>
    public static string? Describe(string path)
    {
        var owners = Find(path);
        if (owners.Count == 0)
        {
            return null;
        }

        var names = owners.Select(o => o.Display);
        return L10n.IsEnglish ? "In use by " + string.Join(", ", names) : "被 " + string.Join("、", names) + " 占用";
    }

    private enum RM_APP_TYPE
    {
        RmUnknownApp = 0,
        RmMainWindow = 1,
        RmOtherWindow = 2,
        RmService = 3,
        RmExplorer = 4,
        RmConsole = 5,
        RmCritical = 1000,
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public int dwProcessId;
        public long ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strAppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string strServiceShortName;

        public RM_APP_TYPE ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;

        [MarshalAs(UnmanagedType.Bool)]
        public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint pSessionHandle);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[]? rgsFilenames,
        uint nApplications, [In] RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [In, Out] RM_PROCESS_INFO[]? rgAffectedApps, out uint lpdwRebootReasons);
}
