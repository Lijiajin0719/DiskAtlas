using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using DiskAtlas.Core.Search;
using DiskAtlas.Infra;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;

namespace DiskAtlas.Core.Content;
public static partial class ContentFormats
{
    private const int EmbeddedOfficeRevision = 1;
    private const int MaxOfficeMedia = 32;
    private const long MaxOfficeMediaEntry = 8388608L;
    private const long MaxOfficeOcrInput = 33554432L;
    internal static bool OcrOfficeContainer(ReadOnlySpan<char> ext)
    {
        if (!MemoryExtensions.Equals(ext, "docx", StringComparison.OrdinalIgnoreCase) && !MemoryExtensions.Equals(ext, "docm", StringComparison.OrdinalIgnoreCase) && !MemoryExtensions.Equals(ext, "xlsx", StringComparison.OrdinalIgnoreCase) && !MemoryExtensions.Equals(ext, "xlsm", StringComparison.OrdinalIgnoreCase) && !MemoryExtensions.Equals(ext, "pptx", StringComparison.OrdinalIgnoreCase))
        {
            return MemoryExtensions.Equals(ext, "pptm", StringComparison.OrdinalIgnoreCase);
        }

        return true;
    }

    internal static string? ExtractOfficeForIndex(string path, string ext, CancellationToken token, out bool queue)
    {
        token.ThrowIfCancellationRequested();
        queue = false;
        string text = Extract(path, ext, ocr: false);
        try
        {
            using ZipArchive zipArchive = OpenOfficePackage(path);
            if (zipArchive == null)
            {
                return text;
            }

            queue = OfficeMedia(zipArchive, ext).Any();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
        }

        if (!queue)
        {
            return text;
        }

        return text ?? "";
    }

    private static string? ExtractOfficeMedia(string path, string ext, CancellationToken token)
    {
        string text = Extract(path, ext, ocr: false) ?? "";
        try
        {
            using ZipArchive zipArchive = OpenOfficePackage(path);
            if (zipArchive == null)
            {
                long length = new FileInfo(path).Length;
                RecordOcr((length == 0L) ? QueuedOcrIssue.Invalid : ((length > 67108864) ? QueuedOcrIssue.SizeLimit : QueuedOcrIssue.Retry));
                return text;
            }

            StringBuilder stringBuilder = new StringBuilder(text);
            int num = 0;
            int num2 = 0;
            int num3 = 0;
            long num4 = 0L;
            foreach (ZipArchiveEntry item in OfficeMedia(zipArchive, ext).OrderBy<ZipArchiveEntry, string>((ZipArchiveEntry x) => x.FullName, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (num >= 32 || num4 + item.Length > 33554432 || stringBuilder.Length >= 20000000)
                {
                    break;
                }

                num++;
                num4 += item.Length;
                string value = Path.GetExtension(item.FullName).ToLowerInvariant();
                string text2 = Path.Combine(Path.GetTempPath(), $"da_ocr_media_{Guid.NewGuid():N}{value}");
                IndexDiskSpace.Require(text2, item.Length);
                try
                {
                    using (Stream stream = item.Open())
                    {
                        using FileStream fileStream = CreateOcrScratch(text2);
                        byte[] array = new byte[65536];
                        long num5 = 0L;
                        int num6;
                        while ((num6 = stream.Read(array, 0, array.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            num5 += num6;
                            if (num5 > item.Length || num5 > 8388608)
                            {
                                throw new InvalidDataException("Embedded image exceeded OCR input bounds.");
                            }

                            try
                            {
                                fileStream.Write(array, 0, num6);
                            }
                            catch (Exception ex)when (((ex is IOException || ex is UnauthorizedAccessException) ? 1 : 0) != 0)
                            {
                                throw new OcrScratchFailureException(ex);
                            }
                        }

                        try
                        {
                            fileStream.Flush();
                        }
                        catch (Exception ex2)when (((ex2 is IOException || ex2 is UnauthorizedAccessException) ? 1 : 0) != 0)
                        {
                            throw new OcrScratchFailureException(ex2);
                        }
                    }

                    string text3 = WinOcr.OcrFile(text2, token);
                    if (text3 == null)
                    {
                        num2++;
                        continue;
                    }

                    num3++;
                    string text4 = RemoveAlreadyInPdf(text3, text);
                    if (text4.Length != 0)
                    {
                        string fileName = Path.GetFileName(item.FullName);
                        stringBuilder.AppendLine().AppendLine(L10n.T($"【嵌入图片 {num}：{fileName}】", $"[Embedded image {num}: {fileName}]"));
                        stringBuilder.AppendLine(text4);
                    }
                }
                catch (InvalidDataException)
                {
                    RecordOcr(QueuedOcrIssue.Invalid);
                    num2++;
                }
                catch (Exception ex4)when (IsRetryableSource(ex4))
                {
                    RecordOcr(QueuedOcrIssue.Retry);
                    num2++;
                }
                finally
                {
                    try
                    {
                        File.Delete(text2);
                    }
                    catch
                    {
                    }
                }
            }

            return (num2 > 0 && num3 == 0) ? null : Clean(stringBuilder.ToString());
        }
        catch (InvalidDataException)
        {
            RecordOcr(QueuedOcrIssue.Invalid);
            return text;
        }
        catch (Exception ex6)when (IsRetryableSource(ex6))
        {
            RecordOcr(QueuedOcrIssue.Retry);
            return text;
        }
    }

    private static FileStream CreateOcrScratch(string path)
    {
        try
        {
            return new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (Exception ex)when (((ex is IOException || ex is UnauthorizedAccessException) ? 1 : 0) != 0)
        {
            throw new OcrScratchFailureException(ex);
        }
    }

    private static ZipArchive? OpenOfficePackage(string path)
    {
        FileInfo fileInfo = new FileInfo(path);
        if (fileInfo != null && fileInfo.Exists)
        {
            long length = fileInfo.Length;
            if (length > 0 && length <= 67108864)
            {
                FileStream fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                try
                {
                    return new ZipArchive(fileStream, ZipArchiveMode.Read, leaveOpen: false);
                }
                catch
                {
                    fileStream.Dispose();
                    throw;
                }
            }
        }

        return null;
    }

    internal static IEnumerable<ZipArchiveEntry> OfficeMedia(ZipArchive package, string ext)
    {
        if (package.Entries.Count > 10000)
        {
            yield break;
        }

        string folder = (ext.StartsWith("doc", StringComparison.OrdinalIgnoreCase) ? "word/media/" : (ext.StartsWith("xl", StringComparison.OrdinalIgnoreCase) ? "xl/media/" : "ppt/media/"));
        foreach (ZipArchiveEntry entry in package.Entries)
        {
            if (entry.FullName.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && entry.FullName.AsSpan(folder.Length).IndexOfAny('/', '\\') < 0)
            {
                long length = entry.Length;
                if (length > 0 && length <= 8388608 && ImageExts.Contains(Path.GetExtension(entry.Name).TrimStart('.')))
                {
                    yield return entry;
                }
            }
        }
    }
}