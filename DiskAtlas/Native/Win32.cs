using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DiskAtlas.Native;

/// <summary>Win32, NTFS and USN journal P/Invoke declarations.</summary>
internal static class Win32
{
    [DllImport("user32.dll")] public static extern IntPtr GetFocus();
    public const uint GENERIC_READ = 0x80000000u;
    public const uint GENERIC_WRITE = 0x40000000u;
    public const uint FILE_READ_ATTRIBUTES = 0x00000080u;
    public const uint FILE_SHARE_READ = 0x00000001u;
    public const uint FILE_SHARE_WRITE = 0x00000002u;
    public const uint FILE_SHARE_DELETE = 0x00000004u;
    public const uint OPEN_EXISTING = 3u;

    public const uint FSCTL_ENUM_USN_DATA = 0x000900B3u;
    public const uint FSCTL_READ_USN_JOURNAL = 0x000900BBu;
    public const uint FSCTL_CREATE_USN_JOURNAL = 0x000900E7u;
    // CTL_CODE(FILE_DEVICE_FILE_SYSTEM, 61, METHOD_BUFFERED, FILE_ANY_ACCESS) = 0x000900F4
    public const uint FSCTL_QUERY_USN_JOURNAL = 0x000900F4u;
    public const uint FSCTL_DELETE_USN_JOURNAL = 0x000900F8u;

    // File attributes are 32-bit DWORDs everywhere (Win32, USN records), so these constants are uint;
    // the RECALL_* bits above 0xFFFF would be truncated by a ushort.
    public const uint FILE_ATTRIBUTE_READONLY = 0x00000001u;
    public const uint FILE_ATTRIBUTE_HIDDEN = 0x00000002u;
    public const uint FILE_ATTRIBUTE_SYSTEM = 0x00000004u;
    public const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010u;
    public const uint FILE_ATTRIBUTE_ARCHIVE = 0x00000020u;
    public const uint FILE_ATTRIBUTE_NORMAL = 0x00000080u;
    public const uint FILE_ATTRIBUTE_TEMPORARY = 0x00000100u;
    public const uint FILE_ATTRIBUTE_SPARSE_FILE = 0x00000200u;
    public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x00000400u;
    public const uint FILE_ATTRIBUTE_COMPRESSED = 0x00000800u;

    /// <summary>0x1000: content is not local (offline / remote storage).</summary>
    public const uint FILE_ATTRIBUTE_OFFLINE = 0x00001000u;

    /// <summary>0x2000: Windows Search keeps no content index for this file.</summary>
    public const uint FILE_ATTRIBUTE_NOT_CONTENT_INDEXED = 0x00002000u;

    public const uint FILE_ATTRIBUTE_ENCRYPTED = 0x00004000u;

    /// <summary>0x40000: cloud placeholder not yet opened (OneDrive online-only).</summary>
    public const uint FILE_ATTRIBUTE_RECALL_ON_OPEN = 0x00040000u;

    /// <summary>0x400000: data not fully local (placeholder, hydrated on access).</summary>
    public const uint FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS = 0x00400000u;

    /// <summary>Either RECALL_* bit means the data is not local; unrelated to EFS or sparse files.</summary>
    public const uint CLOUD_PLACEHOLDER_MASK = FILE_ATTRIBUTE_RECALL_ON_OPEN | FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS;

    public const uint USN_REASON_DATA_OVERWRITE = 0x00000001u;
    public const uint USN_REASON_DATA_EXTEND = 0x00000002u;
    public const uint USN_REASON_DATA_TRUNCATION = 0x00000004u;
    public const uint USN_REASON_FILE_CREATE = 0x00000100u;
    public const uint USN_REASON_FILE_DELETE = 0x00000200u;
    public const uint USN_REASON_RENAME_OLD_NAME = 0x00001000u;
    public const uint USN_REASON_RENAME_NEW_NAME = 0x00002000u;
    public const uint USN_REASON_BASIC_INFO_CHANGE = 0x00008000u;
    public const uint USN_REASON_HARD_LINK_CHANGE = 0x00010000u;
    public const uint USN_REASON_CLOSE = 0x80000000u;
    public const uint USN_REASON_RENAME = USN_REASON_RENAME_OLD_NAME | USN_REASON_RENAME_NEW_NAME;

    public const uint ERROR_ACCESS_DENIED = 5u;
    public const uint ERROR_NOT_READY = 21u;
    public const uint ERROR_INVALID_FUNCTION = 1u;
    public const uint ERROR_JOURNAL_NOT_ACTIVE = 1179u;
    public const uint ERROR_JOURNAL_DELETE_IN_PROGRESS = 1178u;

    /// <summary>ERROR_JOURNAL_ENTRY_DELETED: the read start was rotated out of the journal.</summary>
    public const uint ERROR_JOURNAL_ENTRY_DELETED = 1181u;
    public const uint ERROR_INVALID_PARAMETER = 87u;
    public const uint ERROR_INSUFFICIENT_BUFFER = 122u;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        IntPtr lpInBuffer,
        uint nInBufferSize,
        IntPtr lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetFilePointerEx(
        SafeFileHandle hFile,
        long liDistanceToMove,
        out long lpNewFilePointer,
        uint dwMoveMethod);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(
        SafeFileHandle hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToRead,
        out uint lpNumberOfBytesRead,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool GetVolumeInformation(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer,
        uint nVolumeNameSize,
        out uint lpVolumeSerialNumber,
        out uint lpMaximumComponentLength,
        out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer,
        uint nFileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint GetDriveType(string lpRootPathName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint GetFileAttributes(string lpFileName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetDiskFreeSpaceEx(
        string lpDirectoryName,
        out ulong lpFreeBytesAvailable,
        out ulong lpTotalNumberOfBytes,
        out ulong lpTotalNumberOfFreeBytes);

    public static uint LastError => (uint)Marshal.GetLastWin32Error();

    public static string Message(uint error) => new Win32Exception((int)error).Message;

    public static string MessageOfLastError() => Message(LastError);

    public const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    public const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    public const int DWMWCP_ROUNDED = 2;

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool ValidateRect(IntPtr hWnd, IntPtr lpRect);

    [DllImport("user32.dll")]
    public static extern bool RedrawWindow(IntPtr hWnd, IntPtr lprcUpdate, IntPtr hrgnUpdate, uint flags);

    /// <summary>INVALIDATE | ERASE | ALLCHILDREN | UPDATENOW: repaint the whole subtree in one pass.</summary>
    public const uint RDW_REPAINT_TREE = 0x0001 | 0x0004 | 0x0080 | 0x0100;

    /// <summary>ALLCHILDREN | UPDATENOW: paint what is already invalid, add nothing.</summary>
    public const uint RDW_FLUSH_TREE = 0x0080 | 0x0100;

    public const int WM_NCLBUTTONDOWN = 0xA1;
    public const int HT_CAPTION = 0x2;

    public const int WM_HOTKEY = 0x0312;

    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_WIN = 0x0008;

    /// <summary>OR into fsModifiers: holding the keys fires once (Win7+).</summary>
    public const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>RegisterHotKey fails with this when the combination is already taken.</summary>
    public const uint ERROR_HOTKEY_ALREADY_REGISTERED = 1409u;

    public const uint LCMAP_SIMPLIFIED_CHINESE = 0x02000000;
    public const uint LCMAP_TRADITIONAL_CHINESE = 0x04000000;

    /// <summary>Maps characters per flags (simplified/traditional Chinese); returns count written, 0 = failure.</summary>
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern int LCMapStringEx(
        string? lpLocaleName,
        uint dwMapFlags,
        string lpSrcStr,
        int cchSrc,
        [Out] char[]? lpDestStr,
        int cchDest,
        IntPtr lpVersionInformation,
        IntPtr lpReserved,
        IntPtr lpSortHandle);

    private static readonly Guid WinTrustActionGenericVerifyV2 =
        new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

    /// <summary>Checks for a valid Authenticode signature offline (cache only); false = could not verify.</summary>
    public static bool TryVerifySigned(string path, out bool signed)
    {
        signed = false;
        IntPtr pathPtr = IntPtr.Zero;
        IntPtr fileInfoPtr = IntPtr.Zero;
        try
        {
            pathPtr = Marshal.StringToHGlobalUni(path);
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = pathPtr,
            };
            fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,             // WTD_UI_NONE
                fdwRevocationChecks = 0,    // WTD_REVOKE_NONE
                dwUnionChoice = 1,          // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 1,          // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x1000,       // WTD_CACHE_ONLY_URL_RETRIEVAL: no network access
            };

            Guid action = WinTrustActionGenericVerifyV2;
            uint result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            signed = result == 0;

            // Must close the state action to release WinVerifyTrust's internal handle.
            data.dwStateAction = 2;         // WTD_STATEACTION_CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (fileInfoPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(fileInfoPtr);
            }

            if (pathPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pathPtr);
            }
        }
    }

    /// <summary>Opens a volume handle (admin required); device path is \\.\X: with no trailing backslash.</summary>
    public static SafeFileHandle? OpenVolumeHandle(string root, uint extraAccess, out uint error)
    {
        error = 0;
        string cleanRoot = root.TrimEnd('\\');
        string devicePath;
        if (cleanRoot.StartsWith(@"\\.\", StringComparison.OrdinalIgnoreCase) ||
            cleanRoot.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
        {
            devicePath = cleanRoot;
        }
        else
        {
            devicePath = $@"\\.\{cleanRoot}";
        }

        uint shareMode = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
        uint access = GENERIC_READ | extraAccess;

        var handle = CreateFile(
            devicePath,
            access,
            shareMode,
            IntPtr.Zero,
            OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid && extraAccess == 0)
        {
            // Fallback: some systems deny raw sector reads but allow USN FSCTL with FILE_READ_ATTRIBUTES.
            uint fallbackAccess = FILE_READ_ATTRIBUTES;
            var fallbackHandle = CreateFile(
                devicePath,
                fallbackAccess,
                shareMode,
                IntPtr.Zero,
                OPEN_EXISTING,
                0,
                IntPtr.Zero);
            if (!fallbackHandle.IsInvalid)
            {
                return fallbackHandle;
            }
        }

        if (handle.IsInvalid)
        {
            error = LastError;
            return null;
        }
        return handle;
    }

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    public static extern int EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    public static IntPtr PerMonitorAwareV2 => new IntPtr(-4);

    /// <summary>DPI of the window's monitor; the only reliable source under PerMonitorV2.</summary>
    [DllImport("user32.dll")]
    public static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>Relaunches the process elevated; false when the user cancels UAC.</summary>
    public static bool TryElevateSelf(IReadOnlyList<string> arguments)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe))
            {
                return false;
            }
            var psi = new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = AppContext.BaseDirectory,
            };
            foreach (string argument in arguments)
            {
                psi.ArgumentList.Add(argument);
            }
            using var proc = System.Diagnostics.Process.Start(psi);
            return proc is not null;
        }
        catch (Win32Exception ex) when ((uint)ex.NativeErrorCode == 1223u)
        {
            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Output of FSCTL_QUERY_USN_JOURNAL (USN_JOURNAL_DATA_V0, 72 bytes). Field order differs
/// from READ_USN_JOURNAL_DATA_V0, where the journal ID is last.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct UsnJournalData
{
    public ulong UsnJournalId;
    public long FirstUsn;
    public long NextUsn;
    public long LowestValidUsn;

    /// <summary>MaxUsn: highest USN the MFT can reach before the journal wraps.</summary>
    public ulong MaxUsn;

    /// <summary>MaximumByteCount: journal size cap in bytes.</summary>
    public ulong MaximumByteCount;

    public ulong DeltaEntryCount;
    public ulong DeltaVolumeSize;

    /// <summary>JournalState flags: 0x1 = not active, 0x2 = delete in progress.</summary>
    public uint JournalState;
}

/// <summary>Input of FSCTL_READ_USN_JOURNAL (READ_USN_JOURNAL_DATA_V0, 40 bytes); UsnJournalId comes last,
/// and omitting it leaves 32 bytes, which the driver rejects with 87 or 1784.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct ReadUsnJournalData
{
    public long StartUsn;
    public uint ReasonMask;
    public uint ReturnOnlyOnClose;
    public long Timeout;
    public long BytesToWaitFor;
    public long UsnJournalId;
}

/// <summary>FSCTL_ENUM_USN_DATA input (MFT enumeration).</summary>
[StructLayout(LayoutKind.Sequential)]
public struct MftEnumData
{
    public long StartFileReferenceNumber;
    public long LowUsn;
    public long HighUsn;
}

/// <summary>Input parameters for creating a USN journal.</summary>
[StructLayout(LayoutKind.Sequential)]
public struct CreateUsnJournalData
{
    public long MaximumSize;
    public long AllocationDelta;
}
