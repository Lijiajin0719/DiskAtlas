using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskAtlas.Core;

public static class LongPaths
{
    public static string Normalize(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (path.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
            path.StartsWith("\\\\.\\", StringComparison.Ordinal))
        {
            return path;
        }

        if (path.Length < 240)
        {
            return path;
        }

        if (path.StartsWith("\\\\", StringComparison.Ordinal))
        {
            return "\\\\?\\UNC\\" + path.Substring(2);
        }

        return "\\\\?\\" + path;
    }

    public static string Display(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        if (path.StartsWith("\\\\?\\UNC\\", StringComparison.Ordinal))
        {
            return "\\\\" + path.Substring(8);
        }

        if (path.StartsWith("\\\\?\\", StringComparison.Ordinal))
        {
            return path.Substring(4);
        }

        return path;
    }
}

/// <summary>Win32 stat probe used when MFT size/timestamps are unavailable.</summary>
public sealed class WinFileProbe : IFileSystemProbe
{
    /// <summary><c>attributes</c> is uint: 16-bit truncation would drop cloud-placeholder bits 0x40000 and 0x400000.</summary>
    public bool TryStat(string fullPath, out long size, out long created, out long modified, out uint attributes)
    {
        size = -1;
        created = 0;
        modified = 0;
        attributes = 0;

        if (string.IsNullOrEmpty(fullPath))
        {
            return false;
        }

        string path = LongPaths.Normalize(fullPath);
        try
        {
            uint attr = Native.Win32.GetFileAttributes(path);
            if (attr == 0xFFFFFFFF)
            {
                return false;
            }
            attributes = attr;

            if ((attr & Native.Win32.FILE_ATTRIBUTE_DIRECTORY) != 0)
            {
                var info = new DirectoryInfo(path);
                created = info.CreationTimeUtc.ToFileTime();
                modified = info.LastWriteTimeUtc.ToFileTime();
                size = -1;
            }
            else
            {
                var info = new FileInfo(path);
                size = info.Length;
                created = info.CreationTimeUtc.ToFileTime();
                modified = info.LastWriteTimeUtc.ToFileTime();
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

public sealed class OpResult
{
    public bool Success { get; set; }

    public string Message { get; set; } = string.Empty;

    public List<string> Failed { get; } = new();

    public static OpResult Ok() => new() { Success = true };

    public static OpResult Fail(string message) => new() { Success = false, Message = message };
}

public static class FileOps
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    /// <summary>Strips \\?\ and trailing backslashes; explorer /select and ShellExecute mishandle both, so never re-add them.</summary>
    public static string ToShellPath(string path)
    {
        string value = LongPaths.Display(path ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return value;
        }

        value = value.Replace('/', '\\');

        while (value.Length > 3 && value[^1] == '\\')
        {
            value = value.TrimEnd('\\');
        }

        return value;
    }

    public static bool ExistsOnDisk(string path, out uint win32Error)
    {
        win32Error = 0;
        string target = ToShellPath(path);
        if (target.Length == 0 || !Path.IsPathRooted(target))
        {
            win32Error = target.Length == 0 ? 2u : 3u;
            return false;
        }

        uint attr = Native.Win32.GetFileAttributes(LongPaths.Normalize(target));
        if (attr != 0xFFFFFFFF)
        {
            return true;
        }

        win32Error = Native.Win32.LastError;

        // Access denied is not proof of absence; let the shell try.
        return win32Error == 5;
    }

    private static string MissingReason(string path, uint win32Error)
    {
        string target = ToShellPath(path);
        if (target.Length == 0)
        {
            return L10n.T("路径为空", "The path is empty.");
        }

        if (!Path.IsPathRooted(target))
        {
            if (L10n.IsEnglish) return $"The index has only the file name “{target}”. Rebuild the index in Settings to restore its parent path.";
            return $"索引里这条记录缺少父目录（只有裸文件名 “{target}”）。" +
                   "在“索引与设置”里重新索引即可修复。";
        }

        if (L10n.IsEnglish)
        {
            return win32Error switch
            {
                2 => $"File no longer found: {target}\nIt may have been deleted, renamed, or moved. Wait for sync or rebuild the index in Settings.",
                3 => $"Path no longer found: {target}\nThe parent folder may have moved or been deleted. Rebuild the index in Settings.",
                5 => $"Access denied: {target}\nRun DiskAtlas as administrator and try again.",
                _ => $"Not found on disk: {target}\nThe index may be out of date. Rebuild it in Settings.",
            };
        }

        return win32Error switch
        {
            2 => $"文件已不存在：{target}\n它多半已被删除、改名或移动，但索引还没同步到这一步。" +
                 "可在“索引与设置”点“重新索引”，或等增量同步完成。",
            3 => $"路径已不存在：{target}\n上级目录已被删除或移动，索引尚未同步。" +
                 "可在“索引与设置”点“重新索引”。",
            5 => $"没有权限访问：{target}\n请以管理员身份运行本软件后再试。",
            _ => $"磁盘上找不到：{target}\n索引可能已过期，请在“索引与设置”点“重新索引”。",
        };
    }

    public static OpResult Open(string path)
    {
        string target = ToShellPath(path);
        if (target.Length == 0)
        {
            return OpResult.Fail(L10n.T("路径为空", "The path is empty."));
        }

        if (!ExistsOnDisk(target, out uint missingError))
        {
            return OpResult.Fail(MissingReason(target, missingError));
        }

        if (Directory.Exists(target))
        {
            try
            {
                using var viaShell = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
                {
                    Arguments = "\"" + target + "\"",
                    UseShellExecute = true,
                });
                return OpResult.Ok();
            }
            catch (Exception ex)
            {
                return OpResult.Fail(Decorate(ex, L10n.T("打开文件夹失败", "Could not open the folder")));
            }
        }

        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target)
            {
                UseShellExecute = true,
            });
            return OpResult.Ok();
        }
        catch (Exception first)
        {
            // Integrity-level blocks or missing associations: route through explorer.
            try
            {
                using var viaShell = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
                {
                    Arguments = "\"" + target + "\"",
                    UseShellExecute = true,
                });
                return OpResult.Ok();
            }
            catch
            {
                return OpResult.Fail(Decorate(first, L10n.T("打开失败", "Could not open the item")));
            }
        }
    }

    /// <summary>Resolves the path itself, else its parent directory, else an error, without launching anything.</summary>
    public static bool TryResolveLocation(
        string path,
        out string target,
        out bool openDirectory,
        out string note,
        out string error)
    {
        target = ToShellPath(path);
        openDirectory = false;
        note = string.Empty;
        error = string.Empty;

        if (target.Length == 0)
        {
            error = L10n.T("路径为空", "The path is empty.");
            return false;
        }

        if (ExistsOnDisk(target, out uint missingError))
        {
            return true;
        }

        string? directory = System.IO.Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(directory) && directory.Length > 3 && ExistsOnDisk(directory, out _))
        {
            target = ToShellPath(directory);
            openDirectory = true;
            note = L10n.IsEnglish ? $"The item is missing: {ToShellPath(path)}. Opened the parent folder instead." :
                $"文件已不在：{ToShellPath(path)}（上级目录仍存在，已打开它所在的目录）";
            return true;
        }

        error = MissingReason(target, missingError);
        return false;
    }

    /// <summary>Opens the containing folder with the file selected, falling back to the folder, then an error.</summary>
    public static OpResult OpenLocation(string path)
    {
        if (!TryResolveLocation(path, out string target, out bool openDirectory, out string note, out string error))
        {
            return OpResult.Fail(error);
        }

        string? directory = System.IO.Path.GetDirectoryName(target);
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe")
            {
                // explorer /select needs a backslash absolute path; one trailing \ voids the switch
                Arguments = openDirectory ? "\"" + target + "\"" : $"/select,\"{target}\"",
                UseShellExecute = true,
            });
            return new OpResult { Success = true, Message = note };
        }
        catch (Exception ex)
        {
            try
            {
                if (!string.IsNullOrEmpty(directory))
                {
                    using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(ToShellPath(directory))
                    {
                        UseShellExecute = true,
                    });
                    return new OpResult
                    {
                        Success = true,
                        Message = L10n.T("已打开所在目录：", "Opened folder: ") + ToShellPath(directory),
                    };
                }
            }
            catch
            {
            }

            return OpResult.Fail(Decorate(ex, L10n.T("定位失败", "Could not locate the item")));
        }
    }

    /// <summary>SHOpenWithDialog; ERROR_CANCELLED counts as success, then falls back to the openas verb and rundll32.</summary>
    public static OpResult OpenWith(string path, IntPtr owner = default)
    {
        if (!File.Exists(path))
        {
            return OpResult.Fail(Directory.Exists(path)
                ? L10n.T("文件夹不能用其他程序打开", "Open with is unavailable for folders.")
                : L10n.T("文件已不存在（索引可能过期）", "The file is missing. The index may be out of date."));
        }

        string target = ToShellPath(path);

        try
        {
            var info = new OPENASINFO
            {
                pcszFile = target,
                pcszClass = null,
                oaifInFlags = OpenAsFlags.AllowRegistration | OpenAsFlags.Exec,
            };

            int hr = SHOpenWithDialog(owner, ref info);
            if (hr >= 0)
            {
                return OpResult.Ok();
            }

            const int Cancelled = unchecked((int)0x800704C7);
            if (hr == Cancelled)
            {
                return OpResult.Ok();
            }
        }
        catch
        {
            // Entry point missing on older systems; fall through to the legacy path.
        }

        try
        {
            using var viaVerb = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target)
            {
                Verb = "openas",
                UseShellExecute = true,
            });

            if (viaVerb is not null)
            {
                return OpResult.Ok();
            }
        }
        catch
        {
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("rundll32.exe")
            {
                Arguments = $"shell32.dll,OpenAs_RunDLL \"{target}\"",
                UseShellExecute = true,
            });
            return OpResult.Ok();
        }
        catch (Exception ex)
        {
            return OpResult.Fail(Decorate(ex, L10n.T("打开方式失败", "Could not show the Open with dialog"), path));
        }
    }

    public static OpResult ShowProperties(string path)
    {
        string target = ToShellPath(path);
        int hr = SHObjectProperties(IntPtr.Zero, 0x00000002, target, null);
        return hr == 0 ? OpResult.Ok() : OpResult.Fail(L10n.T("显示属性失败", "Could not open Properties") + $" (HRESULT 0x{hr:X8})");
    }

    public static OpResult CopyText(System.Windows.Forms.IWin32Window owner, string text)
    {
        try
        {
            System.Windows.Forms.Clipboard.SetText(text);
            return OpResult.Ok();
        }
        catch (Exception ex)
        {
            return OpResult.Fail(Decorate(ex, L10n.T("复制失败", "Copy failed")));
        }
    }

    public static OpResult Rename(string path, string newName)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(newName))
            {
                return OpResult.Fail(L10n.T("新名称不能为空", "Enter a new name."));
            }

            if (newName.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
            {
                return OpResult.Fail(L10n.T("新名称包含非法字符", "The new name contains invalid characters."));
            }

            string directory = System.IO.Path.GetDirectoryName(LongPaths.Display(path)) ?? string.Empty;
            string destination = System.IO.Path.Combine(directory, newName);
            bool isDirectory = (Native.Win32.GetFileAttributes(LongPaths.Normalize(path)) & 0x10) != 0;
            if (isDirectory)
            {
                Directory.Move(LongPaths.Normalize(path), LongPaths.Normalize(destination));
            }
            else
            {
                File.Move(LongPaths.Normalize(path), LongPaths.Normalize(destination));
            }
            return OpResult.Ok();
        }
        catch (Exception ex)
        {
            return OpResult.Fail(Decorate(ex, L10n.T("重命名失败", "Rename failed"), path));
        }
    }

    /// <summary>Recycles via SHFileOperation; on failure retries per item to explain each one.</summary>
    public static OpResult RecycleToBin(IReadOnlyList<string> paths)
    {
        var result = new OpResult();
        if (paths.Count == 0)
        {
            result.Success = true;
            return result;
        }

        if (TryShellDelete(paths, out int aborted) && aborted == 0)
        {
            result.Success = true;
            return result;
        }

        result.Success = false;
        result.Message = L10n.T("部分条目无法删除（未被永久删除）",
            "Some items could not be moved to the Recycle Bin. They were not permanently deleted.");
        foreach (var path in paths)
        {
            if (!TryShellDelete(new[] { path }, out var single) || single != 0)
            {
                result.Failed.Add($"{LongPaths.Display(path)} — {Explain(path)}");
            }
        }

        if (result.Failed.Count == 0)
        {
            result.Success = true;
            result.Message = string.Empty;
        }

        return result;
    }

    private static bool TryShellDelete(IReadOnlyList<string> paths, out int aborted)
    {
        aborted = 0;
        if (paths.Count == 0)
        {
            return true;
        }

        var builder = new StringBuilder();
        foreach (var path in paths)
        {
            builder.Append(LongPaths.Normalize(path));
            builder.Append('\0');
        }
        builder.Append('\0');

        IntPtr fromPtr = IntPtr.Zero;
        try
        {
            fromPtr = Marshal.StringToHGlobalUni(builder.ToString());
            var operation = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = fromPtr,
                fFlags = (ushort)(FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI),
            };
            int rc = SHFileOperation(ref operation);
            aborted = operation.fAnyOperationsAborted;
            return rc == 0;
        }
        finally
        {
            if (fromPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(fromPtr);
            }
        }
    }

    private static string Explain(string path)
    {
        try
        {
            uint attributes = Native.Win32.GetFileAttributes(LongPaths.Normalize(path));
            if (attributes == 0xFFFFFFFF)
            {
                return L10n.T("路径不存在（可能已被删除或移动）", "The path does not exist. It may have been deleted or moved.");
            }

            bool isDirectory = (attributes & 0x10) != 0;
            using (var handle = Native.Win32.CreateFile(
                       LongPaths.Normalize(path),
                       Native.Win32.GENERIC_READ,
                       0,
                       IntPtr.Zero,
                       3u,
                       isDirectory ? 0x02000000u : 0u,
                       IntPtr.Zero))
            {
                if (handle.IsInvalid)
                {
                    uint error = Native.Win32.LastError;
                    if (error == 32)
                    {
                        // Sharing violation: name the holder via Restart Manager.
                        string? who = LockFinder.Describe(path);
                        return who ?? L10n.T("文件被占用（可能有程序正在使用）", "The file is in use by another app.");
                    }

                    return error switch
                    {
                        5 => L10n.T("权限不足（需要管理员权限）", "Access denied. Administrator rights are required."),
                        3 => L10n.T("路径不存在", "The path does not exist."),
                        _ => Native.Win32.Message(error),
                    };
                }
            }

            return L10n.T("系统拒绝删除（受保护或正在使用）", "Windows blocked deletion. The item may be protected or in use.");
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>On sharing violations, names the holding process via Restart Manager.</summary>
    private static string Decorate(Exception ex, string prefix, string? path = null)
    {
        if (ex is Win32Exception win32)
        {
            string reason = win32.NativeErrorCode switch
            {
                32 => L10n.T("文件被占用（可能有程序正在使用）", "The file is in use by another app."),
                5 => L10n.T("权限不足", "Access denied."),
                3 => L10n.T("路径不存在", "The path does not exist."),
                206 => L10n.T("文件名或路径过长", "The file name or path is too long."),
                _ => win32.Message,
            };

            if (win32.NativeErrorCode == 32 && !string.IsNullOrEmpty(path))
            {
                string? who = LockFinder.Describe(path);
                if (!string.IsNullOrEmpty(who))
                {
                    reason = who;
                }
            }

            return prefix + L10n.T("：", ": ") + reason;
        }

        // File.Move/Directory.Move throw IOException (HResult 32) on sharing violations, not Win32Exception.
        if (ex is IOException && (ex.HResult & 0xFFFF) == 32 && !string.IsNullOrEmpty(path))
        {
            string? who = LockFinder.Describe(path);
            if (!string.IsNullOrEmpty(who))
            {
                return prefix + L10n.T("：", ": ") + who;
            }
        }

        return prefix + L10n.T("：", ": ") + ex.Message;
    }

    private enum OpenAsFlags : uint
    {
        None = 0,
        AllowRegistration = 0x00000001,
        RegisterExt = 0x00000002,
        Exec = 0x00000004,
        ForceRegistration = 0x00000008,
        HideRegistration = 0x00000020,
        UrlProtocol = 0x00000040,
        FileIsUri = 0x00000080,
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OPENASINFO
    {
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pcszFile;

        [MarshalAs(UnmanagedType.LPWStr)]
        public string? pcszClass;

        public OpenAsFlags oaifInFlags;
    }

    /// <summary>HRESULT &gt;= 0 means shown; 0x800704C7 means cancelled.</summary>
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHOpenWithDialog(IntPtr hwndParent, ref OPENASINFO poainfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT fileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHObjectProperties(IntPtr hwnd, int shopObjectType, string pszObjectName, string? pszPropertyPage);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }
}
