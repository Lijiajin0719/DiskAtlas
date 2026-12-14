using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO.Compression;
using System.Text;

namespace DiskAtlas.UI;

/// <summary>Space-bar preview overlay; must not lock files, block the UI thread, or throw.</summary>
public sealed class QuickLookOverlay : DeskDialog
{
    private const int PreviewWidth = 860;
    private const int PreviewHeight = 620;
    private const int TextLimit = 64 * 1024;
    private const int HexLimit = 2 * 1024;
    private const int MaxHighlightLines = 800;

    private readonly AppShell? _shell;
    private readonly string _path;
    private readonly string _name;

    private readonly Panel _body = new();
    private readonly Label _statusLabel = new();
    private readonly Label _hintLabel = new();
    private bool _everActivated;
    private bool _closed;
    private bool _returnOnClose;
    private bool _dismissQueued;
    private DateTime _shownAtUtc;
    private readonly List<IDisposable> _owned = new();
    private CancellationTokenSource? _loadCts;
    private Image? _image;
    private Font? _monoFont;

    // Focus returns here on close, so typing and arrow keys continue where they were.
    private readonly Control? _returnFocus;

    private QuickLookOverlay(AppShell? shell, string path, Control? returnFocus)
    {
        _shell = shell;
        _path = path;
        _name = Path.GetFileName(path);
        _returnFocus = returnFocus;

        // Kept for Alt+Tab and screen readers; the borderless frame never shows it.
        Text = _name;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        DoubleBuffered = true;
        KeyPreview = true;
        BackColor = Theme.Current.Background;
        InstallSheet();
        PopupChrome.Attach(this, () => PopupChrome.Desk(Theme.Current));

        var owner = returnFocus?.FindForm();
        var size = FitToScreen(owner, PreviewWidth, PreviewHeight);
        ClientSize = size;
        Location = CenterOn(owner, size);

        BuildChrome();
        KeyDown += OnKeyDown;
        Shown += (_, _) =>
        {
            _shownAtUtc = DateTime.UtcNow;
            StartLoad();
        };

        // Deactivate means focus left this window, so no mouse hook is needed;
        // _everActivated skips the false Deactivate delivered before Show() activates.
        Activated += (_, _) =>
        {
            _everActivated = true;
            _shownAtUtc = DateTime.UtcNow;
        };

        Deactivate += (_, _) =>
        {
            if (!_everActivated || _closed || Disposing || IsDisposed)
            {
                return;
            }

            // Ignore deactivation within 260ms of showing (the foreground lock refights focus),
            // and while the pointer is still over the overlay.
            if ((DateTime.UtcNow - _shownAtUtc).TotalMilliseconds < 260)
            {
                return;
            }

            if (Bounds.Contains(Cursor.Position))
            {
                return;
            }

            // Synchronous Close from WM_ACTIVATE can redirect the pending click to
            // the owner. Let Windows finish switching before destroying this HWND.
            if (_dismissQueued || !IsHandleCreated || !Visible) return;
            _dismissQueued = true;
            BeginInvoke(new Action(() =>
            {
                _dismissQueued = false;
                if (_closed || Disposing || IsDisposed || !Visible || ContainsFocus) return;
                Close();
            }));
        };
    }

    /// <summary>Closes any existing overlay first, so only one preview exists at a time.</summary>
    public static QuickLookOverlay? ShowFor(AppShell? shell, string path, Control? returnFocus)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        var overlay = new QuickLookOverlay(shell, path, returnFocus);
        var owner = returnFocus?.FindForm();
        if (owner is not null && owner.Visible && owner != overlay)
        {
            overlay.Show(owner);
        }
        else
        {
            overlay.Show();
        }

        // Activate after the message loop starts; Activate inside Show() loses foreground focus
        // and the window then gets a Deactivate, which looks like a flash.
        overlay.BeginInvoke(new Action(() =>
        {
            if (overlay.IsDisposed)
            {
                return;
            }

            overlay.Activate();
            overlay.Focus();
        }));

        return overlay;
    }

    private static Size FitToScreen(Form? owner, int width, int height)
    {
        var area = owner is { Visible: true } ? Screen.FromControl(owner).WorkingArea :
            Screen.FromPoint(Cursor.Position).WorkingArea;
        int Scale(int n) => owner?.LogicalToDeviceUnits(n) ?? n;
        int w = Math.Min(Scale(width), (int)(area.Width * .72));
        int h = Math.Min(Scale(height), (int)(area.Height * .78));
        return new Size(Math.Min(area.Width, Math.Max(Scale(420), w)),
            Math.Min(area.Height, Math.Max(Scale(300), h)));
    }

    private static Point CenterOn(Form? owner, Size size)
    {
        var area = owner is not null && owner.Visible
            ? Screen.FromControl(owner).WorkingArea
            : Screen.FromPoint(Cursor.Position).WorkingArea;

        int x = area.Left + (area.Width - size.Width) / 2;
        int y = area.Top + (int)(area.Height * 0.16);
        y = Math.Min(y, area.Bottom - size.Height - 12);
        return new Point(x, Math.Max(area.Top + 12, y));
    }

    private int D(int n) => Math.Max(1, LogicalToDeviceUnits(n));

    private void BuildChrome()
    {
        var theme = Theme.Current;
        var header = new Panel { Name = "PreviewHeader", BackColor = theme.Surface };
        var footer = new Panel { Name = "PreviewFooter", BackColor = theme.Background };

        // Preview paths are already known files. Never touch the file system in a paint callback.
        var glyph = Icons.ForPath(_path, false);
        var icon = new PictureBox { Name = "PreviewIcon", Parent = header, BackColor = theme.Surface };
        icon.Paint += (_, e) =>
        {
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            DialogStyle.Badge(e.Graphics, icon.ClientRectangle, glyph, theme.Primary, theme.PrimarySubtle);
        };

        Label Line(string name, string value, Font font, Color ink) => new()
        {
            Name = name, Parent = header, Text = value, AutoSize = false, Font = font, ForeColor = ink,
            UseMnemonic = false, BackColor = theme.Surface, AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft
        };
        var title = Line("PreviewTitle", _name, theme.FontTitle, theme.TextPrimary);
        var subtitle = Line("PreviewPath", Path.GetDirectoryName(_path) ?? "", theme.FontCaption, theme.TextMuted);
        var close = new FluentButton
        {
            Name = "PreviewClose", Text = L10n.T("关闭", "Close"), Parent = footer, AutoFit = false
        };
        DialogStyle.Command(close);
        close.Click += (_, _) => CloseAndReturn();

        _body.BackColor = theme.SecondarySurface;
        foreach (var line in new[] { _statusLabel, _hintLabel })
        {
            line.UseMnemonic = false;
            line.AutoEllipsis = true;
            line.Font = theme.FontCaption;
            line.ForeColor = theme.TextMuted;
            line.BackColor = theme.Background;
            line.Parent = footer;
        }
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.Text = L10n.T("正在读取…", "Reading…");
        _hintLabel.Text = L10n.T("Esc / 空格 关闭", "Esc / Space to close");
        _hintLabel.TextAlign = ContentAlignment.MiddleRight;

        void Arrange()
        {
            if (ClientSize.Width < D(200) || ClientSize.Height < D(180) || IsDisposed || Disposing) return;
            var d = new DialogStyle.Sheet(DeviceDpi, ClientSize.Width, 0, false);
            int h = d.Row;
            int titleH = Ui.MeasureHeight(title.Font), subH = Ui.MeasureHeight(subtitle.Font);
            int stack = titleH + D(4) + subH;
            int content = Math.Max(stack, h);
            int footerH = h + 2 * d.FooterGap;
            int cardBottom = ClientSize.Height - footerH;
            header.SetBounds(d.Left, d.Top, d.Span, content);
            icon.SetBounds(0, (content - h) / 2, h, h);
            int left = icon.Right + D(12);
            int space = Math.Max(1, header.Width - left);
            title.SetBounds(left, (content - stack) / 2, space, titleH);
            subtitle.SetBounds(left, title.Bottom + D(4), space, subH);
            footer.SetBounds(0, cardBottom, d.Width, footerH);
            d.Buttons(0, true, close);
            SetSheetBounds(d.Card(ClientSize.Height));
            int bodyTop = header.Bottom + D(14);
            _body.SetBounds(d.Left, bodyTop, d.Span, Math.Max(1, cardBottom - bodyTop - D(16)));

            int available = close.Left - d.Outer - D(12);
            int hint = _hintLabel.GetPreferredSize(Size.Empty).Width + D(14);
            if (hint + D(138) <= available)
            {
                _hintLabel.TextAlign = ContentAlignment.MiddleRight;
                int line = Math.Min(footer.Height, Ui.MeasureHeight(_hintLabel.Font) + D(4));
                int y = (footer.Height - line) / 2;
                _hintLabel.SetBounds(close.Left - D(12) - hint, y, hint, line);
                _statusLabel.SetBounds(d.Outer, y, Math.Max(1, _hintLabel.Left - d.Outer - D(12)), line);
            }
            else
            {
                _hintLabel.TextAlign = ContentAlignment.MiddleLeft;
                int line = Math.Min(footer.Height / 2, Ui.MeasureHeight(_hintLabel.Font) + D(2));
                _statusLabel.SetBounds(d.Outer, footer.Height / 2 - line, available, line);
                _hintLabel.SetBounds(d.Outer, footer.Height / 2, available, line);
            }
        }
        Controls.Add(_body);
        Controls.Add(footer);
        Controls.Add(header);
        ClientSizeChanged += (_, _) => Arrange();
        HandleCreated += (_, _) => Arrange();
        _hintLabel.TextChanged += (_, _) => Arrange();
        DialogStyle.BindFonts(this);
        DpiChanged += (_, _) => Arrange();
        base.Load += (_, _) =>
        {
            close.Font = theme.FontBody;
            Arrange();
        };
        Arrange();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        NativeScrollbars.AttachTree(this);
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Escape or Keys.Space)
        {
            e.Handled = true;
            CloseAndReturn();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint hwnd);

    private void CloseAndReturn()
    {
        _returnOnClose = true;
        Close();
    }

    private void StopLoad()
    {
        var pending = _loadCts;
        _loadCts = null;
        if (pending is null) return;
        try { pending.Cancel(); }
        finally { pending.Dispose(); }
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        // Deactivation during teardown must not re-enter Close.
        if (_closed) return;
        _closed = true;
        StopLoad();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        bool restoreFocus = disposing && _closed && _returnOnClose;
        _returnOnClose = false;
        if (disposing)
        {
            _closed = true;
            StopLoad();
        }
        // On a DPI transition, WinForms can resize the image canvas while destroying
        // its HWND, after FormClosed. Keep everything it paints alive until then.
        base.Dispose(disposing);
        if (!disposing) return;

        _image?.Dispose();
        _image = null;

        foreach (var item in _owned)
        {
            try
            {
                item.Dispose();
            }
            catch
            {
            }
        }

        _owned.Clear();
        _monoFont?.Dispose();
        _monoFont = null;

        // Destroying the owned window normally restores focus itself. Only fill in
        // a missed return; never reactivate a window the user has left.
        if (restoreFocus && _returnFocus is { CanFocus: true, ContainsFocus: false } target &&
            target.FindForm() is { Visible: true, Disposing: false, IsDisposed: false } owner)
        {
            // Activating the container restores its active child. Going straight to
            // the child on an inactive form sends it WM_SETFOCUS twice.
            if (!owner.ContainsFocus && owner.IsHandleCreated) SetActiveWindow(owner.Handle);
            if (!target.ContainsFocus && target.CanFocus) target.Focus();
        }
    }


    private async void StartLoad()
    {
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;

        PreviewContent content;
        try
        {
            content = await Task.Run(() => Load(_path, token), token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            content = PreviewContent.Fail(ex.Message);
        }

        if (token.IsCancellationRequested || IsDisposed || _closed)
        {
            content.Image?.Dispose();
            content.OwnedStream?.Dispose();
            return;
        }

        Render(content);
    }

    /// <summary>All IO and parsing on a background thread; the UI thread only places controls.</summary>
    internal static PreviewContent Load(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        if (Directory.Exists(path))
        {
            return PreviewContent.AsText(L10n.T("文件夹", "Folder"), DescribeDirectory(path));
        }

        string ext = Path.GetExtension(path).ToLowerInvariant();
        long length = new FileInfo(path).Length;

        return ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".ico" or ".tif" or ".tiff"
                => LoadImage(path, length, token),

            ".zip" or ".jar" or ".nupkg" or ".docx" or ".xlsx" or ".pptx" or ".apk"
                => LoadArchive(path, token),

            ".exe" or ".dll" or ".sys" or ".ocx"
                => LoadPortableExecutable(path, length),

            _ => LooksBinary(path)
                ? PreviewContent.AsHex(ReadBytes(path, HexLimit), length)
                : PreviewContent.AsText(ext, ReadText(path, token)),
        };
    }

    private static string DescribeDirectory(string path)
    {
        try
        {
            int files = Directory.EnumerateFiles(path).Take(200).Count();
            int dirs = Directory.EnumerateDirectories(path).Take(200).Count();
            return (L10n.IsEnglish ? $"This folder contains about {files} files and {dirs} subfolders.\n\nDouble-click the result to open its location." : $"这是一个文件夹：直接子项约 {files} 个文件、{dirs} 个文件夹。\n\n双击结果可以进入所在位置。");
        }
        catch (Exception ex)
        {
            return L10n.T("无法读取文件夹内容：", "Could not read the folder: ") + ex.Message;
        }
    }

    private static PreviewContent LoadImage(string path, long length, CancellationToken token)
    {
        // Decode from memory: Image.FromStream holds the stream and keeps the file locked.
        byte[] bytes = ReadBytes(path, 64L * 1024 * 1024);
        token.ThrowIfCancellationRequested();

        var stream = new MemoryStream(bytes, writable: false);
        Image image;
        try
        {
            image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
        }
        catch
        {
            stream.Dispose();
            return PreviewContent.AsHex(bytes.AsSpan(0, Math.Min(bytes.Length, HexLimit)).ToArray(), length);
        }

        // GDI+ ignores EXIF Orientation, so portrait phone photos would render sideways.
        ApplyExifOrientation(image);

        return PreviewContent.AsImage(image, stream,
            $"{image.Width} × {image.Height} px　·　{Path.GetExtension(path).TrimStart('.').ToUpperInvariant()}　·　{Ui.FormatSize(length)}");
    }

    /// <summary>Applies EXIF Orientation to the decoded image; the file is not touched.</summary>
    private static void ApplyExifOrientation(Image image)
    {
        const int OrientationId = 0x0112;
        try
        {
            if (!image.PropertyIdList.Contains(OrientationId))
            {
                return;
            }

            var item = image.GetPropertyItem(OrientationId);
            if (item?.Value is not { Length: >= 2 })
            {
                return;
            }

            switch (item.Value[0])
            {
                case 2:
                    image.RotateFlip(RotateFlipType.RotateNoneFlipX);
                    break;
                case 3:
                    image.RotateFlip(RotateFlipType.Rotate180FlipNone);
                    break;
                case 4:
                    image.RotateFlip(RotateFlipType.Rotate180FlipX);
                    break;
                case 5:
                    image.RotateFlip(RotateFlipType.Rotate90FlipX);
                    break;
                case 6:
                    image.RotateFlip(RotateFlipType.Rotate90FlipNone);
                    break;
                case 7:
                    image.RotateFlip(RotateFlipType.Rotate270FlipX);
                    break;
                case 8:
                    image.RotateFlip(RotateFlipType.Rotate270FlipNone);
                    break;
            }

            // Clear the tag so a later pass does not rotate again.
            item.Value[0] = 1;
            image.SetPropertyItem(item);
        }
        catch
        {
            // No orientation property: keep the image as decoded.
        }
    }

    private static PreviewContent LoadArchive(string path, CancellationToken token)
    {
        var entries = new List<(string Name, long Size, bool IsDir)>();
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            foreach (var entry in archive.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (entries.Count >= 500)
                {
                    break;
                }

                entries.Add((entry.FullName, entry.Length, entry.FullName.EndsWith('/')));
            }
        }

        return PreviewContent.AsArchive(entries);
    }

    private static PreviewContent LoadPortableExecutable(string path, long length)
    {
        var lines = new List<string>();
        string machine = L10n.T("未知", "Unknown");
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> head = stackalloc byte[4096];
            int read = stream.Read(head);
            head = head.Slice(0, read);

            if (read > 0x40)
            {
                int peOffset = BitConverter.ToInt32(head.Slice(0x3C, 4));
                if (peOffset > 0 && peOffset + 6 < read)
                {
                    ushort magic = BitConverter.ToUInt16(head.Slice(peOffset + 4, 2));
                    machine = magic switch
                    {
                        0x8664 => "x64",
                        0x14C => "x86",
                        0xAA64 => "ARM64",
                        0x1C4 => "ARM",
                        _ => $"0x{magic:X4}",
                    };
                }
            }
        }
        catch
        {
        }

        string version = "—";
        try
        {
            version = System.Reflection.AssemblyName.GetAssemblyName(path).Version?.ToString() ?? "—";
        }
        catch
        {
            // Native binaries carry no managed metadata; a missing version is expected.
        }

        lines.Add((L10n.IsEnglish ? $"Architecture: {machine}" : $"架构：{machine}"));
        lines.Add((L10n.IsEnglish ? $"Size: {Ui.FormatSize(length)}" : $"大小：{Ui.FormatSize(length)}"));
        lines.Add((L10n.IsEnglish ? $"Managed version: {version}" : $"托管版本：{version}"));
        lines.Add((L10n.IsEnglish ? $"Extension: {Path.GetExtension(path)}" : $"扩展名：{Path.GetExtension(path)}"));
        return PreviewContent.AsText(L10n.T("可执行文件", "Executable"), string.Join(Environment.NewLine, lines));
    }

    private static string ReadText(string path, CancellationToken token)
    {
        byte[] buffer;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                   FileShare.ReadWrite | FileShare.Delete))
        {
            int take = (int)Math.Min(stream.Length, TextLimit);
            buffer = new byte[take];
            int read = 0;
            while (read < take)
            {
                int n = stream.Read(buffer, read, take - read);
                if (n <= 0)
                {
                    break;
                }

                read += n;
            }

            if (read < take)
            {
                Array.Resize(ref buffer, read);
            }
        }

        token.ThrowIfCancellationRequested();

        // BOM first, then UTF-8; decode failures fall back instead of throwing.
        if (buffer.Length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE)
        {
            return Encoding.Unicode.GetString(buffer, 2, buffer.Length - 2);
        }

        if (buffer.Length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
        {
            return Encoding.UTF8.GetString(buffer, 3, buffer.Length - 3);
        }

        return Encoding.UTF8.GetString(buffer);
    }

    /// <summary>Samples for NUL or control bytes; binary content switches to the hex view.</summary>
    private static bool LooksBinary(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            Span<byte> sample = stackalloc byte[512];
            int read = stream.Read(sample);
            int control = 0;
            for (int i = 0; i < read; i++)
            {
                byte b = sample[i];
                if (b == 0)
                {
                    return true;
                }

                if (b < 0x09 || (b > 0x0D && b < 0x20))
                {
                    control++;
                }
            }

            return read > 0 && control > read / 10;
        }
        catch
        {
            return true;
        }
    }

    private static byte[] ReadBytes(string path, long limit)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        int take = (int)Math.Min(stream.Length, limit);
        var buffer = new byte[take];
        int read = 0;
        while (read < take)
        {
            int n = stream.Read(buffer, read, take - read);
            if (n <= 0)
            {
                break;
            }

            read += n;
        }

        if (read < take)
        {
            Array.Resize(ref buffer, read);
        }

        return buffer;
    }


    private void Render(PreviewContent content)
    {
        _body.SuspendLayout();
        try
        {
            foreach (Control child in _body.Controls)
            {
                child.Dispose();
            }

            _body.Controls.Clear();

            switch (content.Kind)
            {
                case PreviewKind.Image when content.Image is not null:
                    RenderImage(content);
                    break;
                case PreviewKind.Archive:
                    RenderArchive(content);
                    break;
                case PreviewKind.Hex:
                    RenderHex(content);
                    break;
                default:
                    RenderText(content);
                    break;
            }

            _statusLabel.Text = content.Caption;
            if (content.Kind is not (PreviewKind.Image or PreviewKind.Archive))
            {
                _hintLabel.Text = L10n.T("Esc / 空格 关闭", "Esc / Space to close");
            }
        }
        catch (Exception ex)
        {
            _statusLabel.Text = L10n.T("预览失败：", "Preview failed: ") + ex.Message;
        }
        finally
        {
            _body.ResumeLayout();
        }
    }

    private void RenderText(PreviewContent content)
    {
        var theme = Theme.Current;
        _body.Padding = new Padding(D(16), D(12), D(16), D(12));
        _monoFont ??= new Font("Consolas", 9f, FontStyle.Regular, GraphicsUnit.Point);

        // Keep line numbers in sync with the text scroll.
        int totalLines = content.Text.Split('\n').Length;
        var gutter = new Panel
        {
            Dock = DockStyle.Left,
            Width = D(46),
            BackColor = theme.SecondarySurface,
        };

        var box = new RichTextBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = theme.Surface,
            ForeColor = theme.TextPrimary,
            Font = _monoFont,
            ReadOnly = true,
            WordWrap = false,
            ScrollBars = RichTextBoxScrollBars.Both,
            DetectUrls = false,
            Text = string.Empty,
        };

        var gutterFont = theme.FontMicro;
        gutter.Paint += (_, e) =>
        {
            e.Graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

            // First visible line via char position; more accurate than accumulating scroll deltas.
            int firstLine = box.GetLineFromCharIndex(box.GetCharIndexFromPosition(new Point(1, 1)));
            int row = box.GetFirstCharIndexFromLine(firstLine);
            int next = box.GetFirstCharIndexFromLine(firstLine + 1);
            int lineHeight = row >= 0 && next > row
                ? box.GetPositionFromCharIndex(next).Y - box.GetPositionFromCharIndex(row).Y : 0;
            if (lineHeight <= 0) lineHeight = Math.Max(1, (int)Math.Ceiling(box.Font.GetHeight(box.DeviceDpi)));
            int visible = gutter.Height / Math.Max(1, lineHeight) + 1;

            using var brush = new SolidBrush(theme.TextMuted);
            for (int i = 0; i < visible; i++)
            {
                int number = firstLine + i + 1;
                if (number > totalLines)
                {
                    break;
                }

                var text = number.ToString();
                var size = e.Graphics.MeasureString(text, gutterFont);
                e.Graphics.DrawString(text, gutterFont, brush,
                    gutter.Width - size.Width - D(8), i * lineHeight + 1f);
            }
        };

        box.VScroll += (_, _) => gutter.Invalidate();
        box.HScroll += (_, _) => gutter.Invalidate();
        box.TextChanged += (_, _) => gutter.Invalidate();

        _body.Controls.Add(box);
        _body.Controls.Add(gutter);

        string[] lines = content.Text.Replace("\r\n", "\n").Split('\n');
        bool truncated = lines.Length > MaxHighlightLines;
        int count = Math.Min(lines.Length, MaxHighlightLines);

        var builder = new StringBuilder(content.Text.Length + 256);
        for (int i = 0; i < count; i++)
        {
            builder.Append(lines[i]);
            builder.Append('\n');
        }

        if (truncated)
        {
            builder.Append((L10n.IsEnglish ? $"… (first {MaxHighlightLines} lines only; open in an editor to read the rest)" : $"…（仅预览前 {MaxHighlightLines} 行，完整内容请用编辑器打开）"));
        }

        box.Text = builder.ToString();
        box.Select(0, 0);

        if (content.Kind == PreviewKind.Text && LooksLikeCode(content.Subtitle))
        {
            Highlight(box, theme);
        }
    }

    private static bool LooksLikeCode(string extension) => extension switch
    {
        ".cs" or ".py" or ".js" or ".ts" or ".tsx" or ".jsx" or ".java" or ".kt" or ".go" or ".rs"
            or ".c" or ".h" or ".cpp" or ".hpp" or ".php" or ".rb" or ".swift" or ".sql"
            or ".json" or ".xml" or ".yaml" or ".yml" or ".toml" or ".ps1" or ".bat" or ".sh" => true,
        _ => false,
    };

    /// <summary>Single pass over the first 800 lines; on failure the text stays uncolored.</summary>
    private static void Highlight(RichTextBox box, Theme theme)
    {
        string[] keywords =
        {
            "class", "public", "private", "protected", "internal", "static", "void", "return",
            "new", "if", "else", "for", "foreach", "while", "switch", "case", "break", "continue",
            "using", "namespace", "var", "readonly", "const", "async", "await", "try", "catch",
            "function", "def", "import", "from", "let", "export", "default", "struct", "enum",
            "interface", "record", "in", "is", "null", "true", "false", "this", "base",
        };

        Color keywordColor = theme.Danger;
        Color stringColor = theme.Success;

        int originalStart = box.SelectionStart;
        try
        {
            string text = box.Text;

            foreach (string keyword in keywords)
            {
                int index = 0;
                while (index < text.Length)
                {
                    index = text.IndexOf(keyword, index, StringComparison.Ordinal);
                    if (index < 0)
                    {
                        break;
                    }

                    bool leftOk = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
                    bool rightOk = index + keyword.Length >= text.Length ||
                                   !char.IsLetterOrDigit(text[index + keyword.Length]);

                    if (leftOk && rightOk)
                    {
                        box.Select(index, keyword.Length);
                        box.SelectionColor = keywordColor;
                    }

                    index += keyword.Length;
                }
            }

            // Literals pair within one line, so an unbalanced quote cannot tint the rest.
            int lineStart = 0;
            while (lineStart < text.Length)
            {
                int lineEnd = text.IndexOf('\n', lineStart);
                if (lineEnd < 0)
                {
                    lineEnd = text.Length;
                }

                int quote = text.IndexOf('"', lineStart, Math.Max(0, lineEnd - lineStart));
                if (quote >= 0)
                {
                    int close = text.IndexOf('"', quote + 1, Math.Max(0, lineEnd - quote - 1));
                    if (close > quote)
                    {
                        box.Select(quote, close - quote + 1);
                        box.SelectionColor = stringColor;
                    }
                }

                lineStart = lineEnd + 1;
            }
        }
        catch
        {
        }
        finally
        {
            box.Select(Math.Min(originalStart, box.TextLength), 0);
            box.SelectionColor = theme.TextPrimary;
        }
    }

    private void RenderImage(PreviewContent content)
    {
        _image = content.Image;
        if (content.OwnedStream is not null)
        {
            _owned.Add(content.OwnedStream);
        }

        if (_image is null)
        {
            return;
        }

        _body.Padding = Padding.Empty;
        var canvas = new ImageCanvas(_image)
        {
            Dock = DockStyle.Fill,
        };
        canvas.ZoomChanged += (scale, fit) =>
        {
            _hintLabel.Text = L10n.T("滚轮缩放　·　双击切换　·　Esc 关闭", "Wheel to zoom · Double-click to toggle · Esc to close");
        };
        canvas.ResetZoom();

        _body.Controls.Add(canvas);
        _hintLabel.Text = L10n.T("滚轮缩放　·　双击切换　·　Esc 关闭", "Wheel to zoom · Double-click to toggle · Esc to close");
    }

    private void RenderArchive(PreviewContent content)
    {
        var theme = Theme.Current;
        _body.Padding = new Padding(D(16), D(12), D(16), D(12));
        var grid = new BufferedGrid { Name = "PreviewArchive", Dock = DockStyle.Fill, TabStop = true };
        _body.Controls.Add(grid);
        var name = new DataGridViewTextBoxColumn { Name = "entry", HeaderText = L10n.T("名称", "Name"), Width = D(520) };
        var size = new DataGridViewTextBoxColumn { Name = "size", HeaderText = L10n.T("大小", "Size"), Width = D(128) };
        grid.Columns.AddRange(name, size);
        Ui.StyleGrid(grid, theme);
        grid.AlternatingRowsDefaultCellStyle.Alignment = DataGridViewContentAlignment.NotSet;
        grid.MultiSelect = false;
        size.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
        size.Width = D(138);
        size.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleRight;
        name.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        grid.VirtualMode = true;
        grid.CellValueNeeded += (_, e) =>
        {
            if ((uint)e.RowIndex >= (uint)content.Archive.Count) return;
            var entry = content.Archive[e.RowIndex];
            e.Value = e.ColumnIndex == 0 ? entry.Name : entry.IsDir ? "—" : Ui.FormatSize(entry.Size);
        };
        grid.RowCount = content.Archive.Count;
        grid.AccessibleName = L10n.T("压缩包目录", "Archive contents");
        _hintLabel.Text = content.Archive.Count >= 500 ? L10n.T("显示前 500 项 · Esc 关闭", "First 500 entries · Esc to close") : L10n.T("Esc / 空格 关闭", "Esc / Space to close");
    }

    private void RenderHex(PreviewContent content)
    {
        var theme = Theme.Current;
        _body.Padding = new Padding(D(16), D(12), D(16), D(12));
        _monoFont ??= new Font("Consolas", 9f, FontStyle.Regular, GraphicsUnit.Point);

        var box = new RichTextBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = theme.Surface,
            ForeColor = theme.TextMuted,
            Font = _monoFont,
            ReadOnly = true,
            WordWrap = false,
            ScrollBars = RichTextBoxScrollBars.Both,
            Text = FormatHex(content.Bytes),
        };
        _body.Controls.Add(box);
    }

    private static string FormatHex(byte[] bytes)
    {
        var builder = new StringBuilder(bytes.Length * 4);
        for (int i = 0; i < bytes.Length; i += 16)
        {
            builder.Append(i.ToString("X8")).Append("  ");
            int count = Math.Min(16, bytes.Length - i);
            for (int j = 0; j < 16; j++)
            {
                builder.Append(j < count ? bytes[i + j].ToString("X2") : "  ");
                builder.Append(j == 7 ? "  " : ' ');
            }

            builder.Append(" |");
            for (int j = 0; j < count; j++)
            {
                byte b = bytes[i + j];
                builder.Append(b >= 0x20 && b < 0x7F ? (char)b : '.');
            }

            builder.AppendLine("|");
        }

        return builder.ToString();
    }

    /// <summary>Fit / 1:1 / free zoom and pan; zoom anchors at the pointer, range 10%–800%.</summary>
    private sealed class ImageCanvas : Control
    {
        private const float MinZoom = 0.1f;
        private const float MaxZoom = 8f;
        private const int CheckerCell = 12;
        private const int EdgeMargin = 26;

        private readonly Image _image;
        private float _fitScale = 1f;
        private float _zoom = 1f;
        private bool _fitMode = true;
        private PointF _offset;
        private bool _dragging;
        private Point _dragStart;
        private PointF _dragOffsetStart;
        private bool _hover;

        public ImageCanvas(Image image)
        {
            _image = image;
            DoubleBuffered = true;
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = Theme.Current.ImageCanvas;
            TabStop = true;
        }

        /// <summary>Raised on zoom changes; drives the percentage badge.</summary>
        public event Action<float, bool>? ZoomChanged;

        private float Scale => _fitMode ? _fitScale : _zoom;

        private RectangleF DrawRect()
        {
            float w = _image.Width * Scale;
            float h = _image.Height * Scale;
            return new RectangleF(
                Width / 2f + _offset.X - w / 2f,
                Height / 2f + _offset.Y - h / 2f,
                w, h);
        }

        public void ResetZoom()
        {
            _fitMode = true;
            _offset = PointF.Empty;
            RecalculateFit();
            Invalidate();
            ZoomChanged?.Invoke(_fitScale, true);
        }

        private void RecalculateFit()
        {
            float availableW = Math.Max(32, Width - EdgeMargin * 2);
            float availableH = Math.Max(32, Height - EdgeMargin * 2);
            _fitScale = Math.Min(availableW / _image.Width, availableH / _image.Height);

            // Never upscale: a 22px icon stretched across the canvas is just blur.
            _fitScale = Math.Min(_fitScale, 1f);
            _fitScale = Math.Max(_fitScale, 0.01f);

            if (_fitMode)
            {
                _zoom = _fitScale;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            RecalculateFit();
            ClampOffset();
        }

        private void ClampOffset()
        {
            float halfW = _image.Width * Scale / 2f;
            float halfH = _image.Height * Scale / 2f;

            // Oversized images pan 60px past the edges; smaller ones stay centered.
            float limitX = halfW > Width / 2f ? halfW - Width / 2f + 60 : 0;
            float limitY = halfH > Height / 2f ? halfH - Height / 2f + 60 : 0;

            _offset.X = Math.Clamp(_offset.X, -limitX, limitX);
            _offset.Y = Math.Clamp(_offset.Y, -limitY, limitY);
        }

        private PointF ImagePointAt(Point screen)
        {
            var rect = DrawRect();
            float scale = Math.Max(0.0001f, Scale);
            return new PointF((screen.X - rect.X) / scale, (screen.Y - rect.Y) / scale);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (e.Delta == 0)
            {
                return;
            }

            var anchor = ImagePointAt(e.Location);
            float factor = e.Delta > 0 ? 1.15f : 1f / 1.15f;
            float minZoom = Math.Min(MinZoom, _fitScale);
            float target = Math.Clamp(Scale * factor, minZoom, MaxZoom);

            if (Math.Abs(target - Scale) < 0.0005f)
            {
                return;
            }

            _fitMode = false;
            _zoom = target;

            // Keep the pixel under the pointer fixed while zooming.
            _offset = new PointF(
                e.X - Width / 2f + _image.Width * target / 2f - anchor.X * target,
                e.Y - Height / 2f + _image.Height * target / 2f - anchor.Y * target);

            ClampOffset();
            UpdateCursor();
            Invalidate();
            ZoomChanged?.Invoke(_zoom, false);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();

            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            _dragging = true;
            _dragStart = e.Location;
            _dragOffsetStart = _offset;
            Cursor = Cursors.SizeAll;
            Capture = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (_dragging)
            {
                _offset = new PointF(
                    _dragOffsetStart.X + (e.X - _dragStart.X),
                    _dragOffsetStart.Y + (e.Y - _dragStart.Y));
                ClampOffset();
                Invalidate();
                return;
            }

            if (!_hover)
            {
                _hover = true;
                UpdateCursor();
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_dragging)
            {
                _dragging = false;
                Capture = false;
                UpdateCursor();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            _hover = false;
            if (!_dragging)
            {
                Cursor = Cursors.Default;
            }
        }

        protected override void OnDoubleClick(EventArgs e)
        {
            base.OnDoubleClick(e);

            if (_fitMode)
            {
                _fitMode = false;
                _zoom = 1f;
                _offset = PointF.Empty;
                ClampOffset();
                ZoomChanged?.Invoke(1f, false);
            }
            else
            {
                ResetZoom();
            }

            Invalidate();
        }

        private void UpdateCursor()
        {
            Cursor = _dragging
                ? Cursors.SizeAll
                : (_image.Width * Scale > Width + 1 || _image.Height * Scale > Height + 1
                    ? Cursors.Hand
                    : Cursors.Default);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var theme = Theme.Current;
            var g = e.Graphics;
            g.Clear(theme.ImageCanvas);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            var rect = DrawRect();
            if (rect.Width < 1 || rect.Height < 1)
            {
                return;
            }

            var visible = RectangleF.Intersect(rect, ClientRectangle);

            // Checkerboard only under the image, so transparent areas read as empty.
            if (!visible.IsEmpty)
            {
                DrawChecker(g, visible);
            }

            using (var shadow = new SolidBrush(Color.FromArgb(38, 15, 23, 42)))
            {
                g.FillRectangle(shadow, rect.X + 2, rect.Y + 5, rect.Width, rect.Height);
            }

            // Draw only the visible part: at 8x GDI+ would otherwise rasterize a huge rectangle.
            g.InterpolationMode = Scale >= 3f ? InterpolationMode.NearestNeighbor : InterpolationMode.HighQualityBicubic;
            if (!visible.IsEmpty)
            {
                var source = new RectangleF(
                    (visible.X - rect.X) / Scale,
                    (visible.Y - rect.Y) / Scale,
                    visible.Width / Scale,
                    visible.Height / Scale);

                source.Intersect(new RectangleF(0, 0, _image.Width, _image.Height));
                if (source.Width > 0 && source.Height > 0)
                {
                    g.DrawImage(_image, visible, source, GraphicsUnit.Pixel);
                }
            }

            // 1px outline keeps white images visible on a light canvas.
            using (var pen = new Pen(Color.FromArgb(46, 15, 23, 42), 1f))
            {
                g.DrawRectangle(pen, rect.X, rect.Y, rect.Width, rect.Height);
            }

            DrawZoomBadge(g, theme);
        }

        private static void DrawChecker(Graphics g, RectangleF area)
        {
            var t = Theme.Current;
            using var light = new SolidBrush(t.Surface);
            using var dark = new SolidBrush(Theme.Blend(t.Surface, t.BorderStrong, .36));

            g.FillRectangle(light, area);

            int firstCol = (int)Math.Floor(area.Left / CheckerCell);
            int lastCol = (int)Math.Ceiling(area.Right / CheckerCell);
            int firstRow = (int)Math.Floor(area.Top / CheckerCell);
            int lastRow = (int)Math.Ceiling(area.Bottom / CheckerCell);

            for (int row = firstRow; row < lastRow; row++)
            {
                for (int col = firstCol; col < lastCol; col++)
                {
                    if (((row + col) & 1) == 0)
                    {
                        continue;
                    }

                    var cell = new RectangleF(col * CheckerCell, row * CheckerCell, CheckerCell, CheckerCell);
                    var paint = RectangleF.Intersect(cell, area);
                    if (!paint.IsEmpty)
                    {
                        g.FillRectangle(dark, paint);
                    }
                }
            }
        }

        private void DrawZoomBadge(Graphics g, Theme theme)
        {
            string text = _fitMode ? L10n.T("适应窗口", "Fit to window") : $"{Scale * 100:0}%";
            var font = theme.FontMicro;
            var size = g.MeasureString(text, font);
            int w = (int)Math.Ceiling(size.Width) + LogicalToDeviceUnits(18);
            int h = (int)Math.Ceiling(size.Height) + LogicalToDeviceUnits(8);
            var badge = new Rectangle(Width - w - LogicalToDeviceUnits(16), Height - h - LogicalToDeviceUnits(14), w, h);

            using (var back = new SolidBrush(Color.FromArgb(160, 15, 23, 42)))
            {
                Theme.FillRoundedRectangle(g, back, badge, h / 2);
            }

            TextRenderer.DrawText(g, text, font, badge, Color.White,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter |
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }
    }


    internal enum PreviewKind
    {
        Text,
        Image,
        Archive,
        Hex,
    }

    internal sealed class PreviewContent
    {
        public PreviewKind Kind { get; private init; }
        public string Text { get; private init; } = string.Empty;
        public string Subtitle { get; private init; } = string.Empty;
        public string Caption { get; private init; } = string.Empty;
        public Image? Image { get; private init; }
        public Stream? OwnedStream { get; private init; }
        public List<(string Name, long Size, bool IsDir)> Archive { get; private init; } = new();
        public byte[] Bytes { get; private init; } = Array.Empty<byte>();

        public static PreviewContent AsText(string extension, string text) => new()
        {
            Kind = PreviewKind.Text,
            Subtitle = extension,
            Text = text,
            Caption = (L10n.IsEnglish ? $"{text.Length:N0} characters · {(text.Length >= TextLimit ? "first 64 KB only" : "full content")}" : $"{text.Length:N0} 字符　·　{(text.Length >= TextLimit ? "仅预览前 64 KB" : "完整内容")}"),
        };

        public static PreviewContent AsImage(Image image, Stream stream, string caption) => new()
        {
            Kind = PreviewKind.Image,
            Image = image,
            OwnedStream = stream,
            Caption = caption,
        };

        public static PreviewContent AsArchive(List<(string Name, long Size, bool IsDir)> entries) => new()
        {
            Kind = PreviewKind.Archive,
            Archive = entries,
            Caption = (L10n.IsEnglish ? $"{entries.Count} entries · Read-only listing; nothing is extracted" : $"共 {entries.Count} 项　·　只读目录，不解压"),
        };

        public static PreviewContent AsHex(byte[] bytes, long length) => new()
        {
            Kind = PreviewKind.Hex,
            Bytes = bytes,
            Caption = (L10n.IsEnglish ? $"Binary file · {Ui.FormatSize(length)} · First {bytes.Length:N0} bytes" : $"二进制文件　·　{Ui.FormatSize(length)}　·　显示前 {bytes.Length:N0} 字节"),
        };

        public static PreviewContent Fail(string message) => new()
        {
            Kind = PreviewKind.Text,
            Subtitle = string.Empty,
            Text = L10n.T("无法预览：", "Preview unavailable: ") + message,
            Caption = L10n.T("读取失败", "Read failed"),
        };
    }
}