using System.Drawing.Drawing2D;

namespace DiskAtlas.UI;

public enum AppIcon
{
    None,
    Search,
    Clock,
    Chart,
    Broom,
    Copy,
    Gear,
    Doc,
    Folder,
    File,
    Image,
    Video,
    Music,
    Archive,
    Code,
    Download,
    Refresh,
    Trash,
    Info,
    Warning,
    Target,
    Filter,
    Calendar,
    Bolt,
    Disk,
    Star,
    Check,
    Plus,
    Database,
    ChevronRight,
    ChevronDown,
    Open,
    Save,
    AgentStorage,
    BackgroundApps,
    TextSearch,
}

/// <summary>Draws icons on a 24x24 design grid, scaled into the target rectangle.</summary>
public static class Icons
{
    private static readonly Dictionary<(AppIcon, int, int), Bitmap> _bitmapCache = new();

    private static GraphicsPath RoundedRect(float x, float y, float w, float h, float r)
    {
        var path = new GraphicsPath();
        if (r <= 0)
        {
            path.AddRectangle(new Rectangle((int)x, (int)y, (int)w, (int)h));
            return path;
        }
        float d = r * 2;
        path.AddArc(x, y, d, d, 180, 90);
        path.AddArc(x + w - d, y, d, d, 270, 90);
        path.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        path.AddArc(x, y + h - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Draws centered in bounds, inset 1px for antialiasing.</summary>
    public static void Draw(Graphics g, AppIcon icon, Rectangle bounds, Color color, float strokeWidth = 1.8f)    {
        if (icon == AppIcon.None || bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        int size = Math.Min(bounds.Width, bounds.Height);
        var rect = new Rectangle(
            bounds.X + (bounds.Width - size) / 2,
            bounds.Y + (bounds.Height - size) / 2,
            size, size);

        float scale = size / 24f;
        var state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            // Translate the world transform, not just the clip; a moved clip still draws from (0,0) and hides the icon.
            g.SetClip(rect);
            g.TranslateTransform(rect.X, rect.Y);
            g.ScaleTransform(scale, scale);

            using var pen = new Pen(color, strokeWidth / scale)
            {
                LineJoin = LineJoin.Round,
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };

            switch (icon)
            {
                case AppIcon.Search:
                    g.DrawEllipse(pen, 4.5f, 4.5f, 10f, 10f);
                    g.DrawLine(pen, 12.8f, 12.8f, 17.5f, 17.5f);
                    break;
                case AppIcon.TextSearch:
                    g.DrawLines(pen, [
                        new PointF(15.5f, 8f), new PointF(15.5f, 6.7f), new PointF(12f, 3.2f),
                        new PointF(4.6f, 3.2f), new PointF(4.6f, 20.2f), new PointF(11.2f, 20.2f)
                    ]);
                    g.DrawLines(pen, [new PointF(12f, 3.2f), new PointF(12f, 6.7f), new PointF(15.5f, 6.7f)]);
                    g.DrawLine(pen, 7.5f, 9.7f, 11.4f, 9.7f);
                    g.DrawLine(pen, 7.5f, 13f, 9.4f, 13f);
                    g.DrawEllipse(pen, 12.1f, 11f, 7f, 7f);
                    g.DrawLine(pen, 18.2f, 17.1f, 21.3f, 20.2f);
                    break;
                case AppIcon.Clock:
                    g.DrawEllipse(pen, 4f, 4f, 16f, 16f);
                    g.DrawLine(pen, 12f, 12f, 12f, 7.5f);
                    g.DrawLine(pen, 12f, 12f, 15.5f, 13.5f);
                    break;
                case AppIcon.Chart:
                    g.DrawLine(pen, 4f, 20f, 20f, 20f);
                    g.DrawLine(pen, 4f, 20f, 4f, 4f);
                    using (var bar = new SolidBrush(color))
                    {
                        g.FillRectangle(bar, 7f, 12f, 3.4f, 8f);
                        g.FillRectangle(bar, 12f, 8f, 3.4f, 12f);
                        g.FillRectangle(bar, 17f, 14.5f, 3.4f, 5.5f);
                    }
                    break;
                case AppIcon.Broom:
                    g.DrawLine(pen, 15f, 3.5f, 9.5f, 12f);
                    g.DrawLine(pen, 9.5f, 12f, 6f, 15.5f);
                    g.DrawLine(pen, 6f, 15.5f, 3.5f, 20.5f);
                    using (var bristle = new Pen(color, strokeWidth / scale * 0.8f))
                    {
                        g.DrawLine(bristle, 5.2f, 16.8f, 3.2f, 21f);
                        g.DrawLine(bristle, 7.2f, 15.6f, 5.6f, 20.4f);
                    }
                    g.DrawLine(pen, 13.5f, 5f, 17f, 3f);
                    break;
                case AppIcon.Copy:
                    g.DrawPath(pen, RoundedRect(4f, 4f, 11f, 11f, 2f));
                    g.DrawPath(pen, RoundedRect(9f, 9f, 11f, 11f, 2f));
                    break;
                case AppIcon.Gear:
                    using (var gearPath = new GraphicsPath())
                    {
                        for (int i = 0; i < 8; i++)
                        {
                            double a = i * Math.PI / 4;
                            float x1 = 12 + (float)Math.Cos(a) * 5.2f;
                            float y1 = 12 + (float)Math.Sin(a) * 5.2f;
                            float x2 = 12 + (float)Math.Cos(a) * 7.6f;
                            float y2 = 12 + (float)Math.Sin(a) * 7.6f;
                            gearPath.AddLine(x1, y1, x2, y2);
                        }
                        g.DrawPath(pen, gearPath);
                    }
                    g.DrawEllipse(pen, 7.6f, 7.6f, 8.8f, 8.8f);
                    break;
                case AppIcon.Doc:
                case AppIcon.File:
                    using (var docPath = new GraphicsPath())
                    {
                        docPath.AddLine(6f, 3f, 14f, 3f);
                        docPath.AddLine(14f, 3f, 18f, 7f);
                        docPath.AddLine(18f, 7f, 18f, 21f);
                        docPath.AddLine(18f, 21f, 6f, 21f);
                        docPath.CloseFigure();
                        g.DrawPath(pen, docPath);
                    }
                    g.DrawLine(pen, 14f, 3f, 14f, 7f);
                    g.DrawLine(pen, 14f, 7f, 18f, 7f);
                    g.DrawLine(pen, 9f, 12f, 15f, 12f);
                    g.DrawLine(pen, 9f, 15.5f, 15f, 15.5f);
                    break;
                case AppIcon.Folder:
                    using (var folderPath = new GraphicsPath())
                    {
                        folderPath.AddLine(3.5f, 6.5f, 9.5f, 6.5f);
                        folderPath.AddLine(9.5f, 6.5f, 11.5f, 4f);
                        folderPath.AddLine(11.5f, 4f, 20.5f, 4f);
                        folderPath.AddLine(20.5f, 4f, 20.5f, 19.5f);
                        folderPath.AddLine(20.5f, 19.5f, 3.5f, 19.5f);
                        folderPath.CloseFigure();
                        g.DrawPath(pen, folderPath);
                    }
                    break;
                case AppIcon.Image:
                    g.DrawPath(pen, RoundedRect(4f, 5f, 16f, 14f, 2f));
                    g.DrawEllipse(pen, 8.5f, 8.5f, 2.6f, 2.6f);
                    using (var mount = new GraphicsPath())
                    {
                        mount.AddLine(5.5f, 17.5f, 10f, 11.5f);
                        mount.AddLine(10f, 11.5f, 13f, 15f);
                        mount.AddLine(13f, 15f, 15.5f, 12.5f);
                        mount.AddLine(15.5f, 12.5f, 18.5f, 17.5f);
                        g.DrawPath(pen, mount);
                    }
                    break;
                case AppIcon.Video:
                    g.DrawPath(pen, RoundedRect(3.5f, 6f, 12.5f, 12f, 2f));
                    using (var play = new GraphicsPath())
                    {
                        play.AddLine(10.5f, 9.5f, 16.5f, 6.8f);
                        play.AddLine(16.5f, 6.8f, 16.5f, 17.2f);
                        play.AddLine(16.5f, 17.2f, 10.5f, 14.5f);
                        play.CloseFigure();
                        g.DrawPath(pen, play);
                    }
                    break;
                case AppIcon.Music:
                    g.DrawEllipse(pen, 4.5f, 15.5f, 4.5f, 4.5f);
                    g.DrawEllipse(pen, 14.5f, 13.5f, 4.5f, 4.5f);
                    g.DrawLine(pen, 9f, 15.5f, 9f, 5f);
                    g.DrawLine(pen, 19f, 13.5f, 19f, 3.5f);
                    g.DrawLine(pen, 9f, 5f, 19f, 3.5f);
                    break;
                case AppIcon.Archive:
                    g.DrawRectangle(pen, 4f, 6f, 16f, 14.5f);
                    g.DrawLine(pen, 3f, 6f, 21f, 6f);
                    g.DrawRectangle(pen, 10.2f, 3f, 3.6f, 3f);
                    g.DrawLine(pen, 12f, 10.5f, 12f, 15f);
                    break;
                case AppIcon.Code:
                    g.DrawLine(pen, 8.5f, 7f, 4f, 12f);
                    g.DrawLine(pen, 4f, 12f, 8.5f, 17f);
                    g.DrawLine(pen, 15.5f, 7f, 20f, 12f);
                    g.DrawLine(pen, 20f, 12f, 15.5f, 17f);
                    break;
                case AppIcon.Download:
                    g.DrawLine(pen, 12f, 4f, 12f, 14.5f);
                    g.DrawLine(pen, 8f, 10.5f, 12f, 14.5f);
                    g.DrawLine(pen, 16f, 10.5f, 12f, 14.5f);
                    using (var tray = new GraphicsPath())
                    {
                        tray.AddLine(4.5f, 17.5f, 4.5f, 20.5f);
                        tray.AddLine(4.5f, 20.5f, 19.5f, 20.5f);
                        tray.AddLine(19.5f, 20.5f, 19.5f, 17.5f);
                        g.DrawPath(pen, tray);
                    }
                    break;
                case AppIcon.Refresh:
                    using (var arc = new GraphicsPath())
                    {
                        arc.AddArc(5f, 5f, 14f, 14f, 40, 290);
                        g.DrawPath(pen, arc);
                    }
                    using (var head = new GraphicsPath())
                    {
                        head.AddLine(16.6f, 5.4f, 18.4f, 9.6f);
                        head.AddLine(18.4f, 9.6f, 13.9f, 9.9f);
                        head.CloseFigure();
                        using var headBrush = new SolidBrush(color);
                        g.FillPath(headBrush, head);
                    }
                    break;
                case AppIcon.Trash:
                    g.DrawLine(pen, 4.5f, 7f, 19.5f, 7f);
                    g.DrawLine(pen, 9.5f, 7f, 10f, 4.5f);
                    g.DrawLine(pen, 10f, 4.5f, 14f, 4.5f);
                    g.DrawLine(pen, 14f, 4.5f, 14.5f, 7f);
                    using (var can = new GraphicsPath())
                    {
                        can.AddLine(6.5f, 7f, 7.8f, 20f);
                        can.AddLine(7.8f, 20f, 16.2f, 20f);
                        can.AddLine(16.2f, 20f, 17.5f, 7f);
                        g.DrawPath(pen, can);
                    }
                    g.DrawLine(pen, 10.5f, 10.5f, 10.9f, 16.8f);
                    g.DrawLine(pen, 13.5f, 10.5f, 13.1f, 16.8f);
                    break;
                case AppIcon.Info:
                    g.DrawEllipse(pen, 4f, 4f, 16f, 16f);
                    g.DrawLine(pen, 12f, 10.8f, 12f, 16.4f);
                    g.FillEllipse(new SolidBrush(color), 11.2f, 8.2f, 1.6f, 1.6f);
                    break;
                case AppIcon.Warning:
                    using (var tri = new GraphicsPath())
                    {
                        tri.AddLine(12f, 4f, 20.5f, 19.5f);
                        tri.AddLine(20.5f, 19.5f, 3.5f, 19.5f);
                        tri.CloseFigure();
                        g.DrawPath(pen, tri);
                    }
                    g.DrawLine(pen, 12f, 9.5f, 12f, 14.2f);
                    g.FillEllipse(new SolidBrush(color), 11.2f, 15.9f, 1.6f, 1.6f);
                    break;
                case AppIcon.Target:
                    g.DrawEllipse(pen, 3.5f, 3.5f, 17f, 17f);
                    g.DrawEllipse(pen, 8f, 8f, 8f, 8f);
                    g.FillEllipse(new SolidBrush(color), 10.9f, 10.9f, 2.2f, 2.2f);
                    break;
                case AppIcon.Filter:
                    using (var funnel = new GraphicsPath())
                    {
                        funnel.AddLine(4f, 5f, 20f, 5f);
                        funnel.AddLine(20f, 5f, 13.8f, 12.5f);
                        funnel.AddLine(13.8f, 12.5f, 13.8f, 19.5f);
                        funnel.AddLine(13.8f, 19.5f, 10.2f, 19.5f);
                        funnel.AddLine(10.2f, 19.5f, 10.2f, 12.5f);
                        funnel.CloseFigure();
                        g.DrawPath(pen, funnel);
                    }
                    break;
                case AppIcon.Calendar:
                    g.DrawPath(pen, RoundedRect(4f, 5.5f, 16f, 15f, 2f));
                    g.DrawLine(pen, 4f, 10f, 20f, 10f);
                    g.DrawLine(pen, 8.5f, 3.5f, 8.5f, 6.8f);
                    g.DrawLine(pen, 15.5f, 3.5f, 15.5f, 6.8f);
                    using (var dot = new SolidBrush(color))
                    {
                        g.FillEllipse(dot, 7.6f, 12.6f, 1.8f, 1.8f);
                        g.FillEllipse(dot, 11.1f, 12.6f, 1.8f, 1.8f);
                        g.FillEllipse(dot, 14.6f, 12.6f, 1.8f, 1.8f);
                        g.FillEllipse(dot, 7.6f, 16.1f, 1.8f, 1.8f);
                        g.FillEllipse(dot, 11.1f, 16.1f, 1.8f, 1.8f);
                    }
                    break;
                case AppIcon.Bolt:
                    using (var bolt = new GraphicsPath())
                    {
                        bolt.AddLine(13.5f, 3f, 6.5f, 13f);
                        bolt.AddLine(6.5f, 13f, 11f, 13f);
                        bolt.AddLine(11f, 13f, 10.5f, 21f);
                        bolt.AddLine(10.5f, 21f, 17.5f, 11f);
                        bolt.AddLine(17.5f, 11f, 13f, 11f);
                        bolt.AddLine(13f, 11f, 13.5f, 3f);
                        bolt.CloseFigure();
                        g.DrawPath(pen, bolt);
                    }
                    break;
                case AppIcon.Disk:
                    g.DrawPath(pen, RoundedRect(4f, 5f, 16f, 14f, 2f));
                    g.DrawEllipse(pen, 9.6f, 9.6f, 4.8f, 4.8f);
                    g.FillEllipse(new SolidBrush(color), 11.4f, 11.4f, 1.2f, 1.2f);
                    g.DrawLine(pen, 17f, 8.5f, 17f, 15.5f);
                    break;
                case AppIcon.Star:
                    using (var star = new GraphicsPath())
                    {
                        for (int i = 0; i < 10; i++)
                        {
                            double a = -Math.PI / 2 + i * Math.PI / 5;
                            float r = i % 2 == 0 ? 8.5f : 3.6f;
                            float x = 12 + (float)Math.Cos(a) * r;
                            float y = 12 + (float)Math.Sin(a) * r;
                            if (i == 0) star.AddLine(x, y, x, y);
                            else star.AddLine(x, y, x, y);
                        }
                        star.CloseFigure();
                        g.DrawPath(pen, star);
                    }
                    break;
                case AppIcon.Check:
                    g.DrawLine(pen, 5f, 12.8f, 10f, 17.5f);
                    g.DrawLine(pen, 10f, 17.5f, 19f, 6.5f);
                    break;
                case AppIcon.Plus:
                    g.DrawLine(pen, 12f, 5f, 12f, 19f);
                    g.DrawLine(pen, 5f, 12f, 19f, 12f);
                    break;
                case AppIcon.Database:
                    g.DrawEllipse(pen, 4.5f, 4f, 15f, 5.5f);
                    using (var body = new GraphicsPath())
                    {
                        body.AddArc(4.5f, 4f, 15f, 5.5f, 0, 180);
                        body.AddLine(19.5f, 6.75f, 19.5f, 17.25f);
                        body.AddArc(4.5f, 14.5f, 15f, 5.5f, 0, 180);
                        g.DrawPath(pen, body);
                    }
                    g.DrawEllipse(pen, 4.5f, 14.5f, 15f, 5.5f);
                    break;
                case AppIcon.ChevronRight:
                    g.DrawLine(pen, 9.5f, 5.5f, 15.5f, 12f);
                    g.DrawLine(pen, 15.5f, 12f, 9.5f, 18.5f);
                    break;
                case AppIcon.ChevronDown:
                    g.DrawLine(pen, 5.5f, 9.5f, 12f, 15.5f);
                    g.DrawLine(pen, 12f, 15.5f, 18.5f, 9.5f);
                    break;
                case AppIcon.Open:
                    using (var open = new GraphicsPath())
                    {
                        open.AddLine(4f, 12f, 12f, 12f);
                        open.AddLine(12f, 12f, 12f, 4f);
                        open.AddLine(12f, 4f, 20f, 12f);
                        open.AddLine(20f, 12f, 12f, 20f);
                        open.AddLine(12f, 20f, 12f, 12f);
                        g.DrawPath(pen, open);
                    }
                    break;
                case AppIcon.AgentStorage:
                    g.DrawPath(pen, RoundedRect(3.5f, 8f, 17f, 12f, 2.5f));
                    g.DrawLine(pen, 6.5f, 15.5f, 9f, 15.5f);
                    g.DrawLine(pen, 6.5f, 12.5f, 11f, 12.5f);
                    g.DrawLine(pen, 16.5f, 10.5f, 16.5f, 16f);
                    g.DrawLine(pen, 13.75f, 13.25f, 19.25f, 13.25f);
                    g.DrawLine(pen, 7f, 4.5f, 17f, 4.5f);
                    break;
                case AppIcon.BackgroundApps:
                    g.DrawPath(pen, RoundedRect(3.5f, 4.5f, 17f, 13f, 2.5f));
                    g.DrawLine(pen, 7.5f, 20.5f, 16.5f, 20.5f);
                    g.DrawLines(pen, new[] {
                        new PointF(6.5f, 11.5f), new PointF(9f, 11.5f), new PointF(10.5f, 8.5f),
                        new PointF(13f, 14.5f), new PointF(14.5f, 11.5f), new PointF(17.5f, 11.5f),
                    });
                    break;
                case AppIcon.Save:
                    g.DrawPath(pen, RoundedRect(4.5f, 4f, 15f, 16f, 2f));
                    g.DrawRectangle(pen, 8.5f, 4f, 7f, 6f);
                    g.DrawRectangle(pen, 8f, 13.5f, 8f, 6.5f);
                    break;
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    /// <summary>Cached per (icon, size, color); the returned bitmap is shared and must not be disposed.</summary>
    public static Bitmap ToBitmap(AppIcon icon, int size, Color color)
    {
        var key = (icon, size, color.ToArgb());
        lock (_bitmapCache)
        {
            if (_bitmapCache.TryGetValue(key, out var cached) && cached is not null)
            {
                return cached;
            }

            var bmp = new Bitmap(size, size);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                Draw(g, icon, new Rectangle(0, 0, size, size), color, 1.7f);
            }

            _bitmapCache[key] = bmp;
            return bmp;
        }
    }

    public static AppIcon ForPath(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            return AppIcon.Folder;
        }

        string ext = System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "png" or "jpg" or "jpeg" or "gif" or "webp" or "svg" or "bmp" or "ico" or "tif" or "tiff" or "heic" or "psd" or "raw" => AppIcon.Image,
            "mp4" or "mkv" or "avi" or "mov" or "wmv" or "flv" or "webm" or "m4v" or "mpg" or "mpeg" => AppIcon.Video,
            "mp3" or "wav" or "flac" or "aac" or "ogg" or "wma" or "m4a" or "opus" => AppIcon.Music,
            "zip" or "rar" or "7z" or "tar" or "gz" or "bz2" or "xz" or "cab" or "iso" => AppIcon.Archive,
            "exe" or "msi" or "bat" or "cmd" or "com" or "ps1" or "appx" => AppIcon.Gear,
            "cs" or "java" or "py" or "go" or "rs" or "cpp" or "c" or "h" or "ts" or "js" or "html" or "css" or "json" or "xml" or "yaml" or "yml" or "rb" or "php" or "swift" or "kt" or "csproj" or "sln" => AppIcon.Code,
            "sql" or "db" or "sqlite" or "mdb" or "accdb" or "duckdb" => AppIcon.Database,
            _ => AppIcon.File,
        };
    }

    public static AppIcon ForKind(string kindLabel) => kindLabel switch
    {
        "图片" => AppIcon.Image,
        "视频" => AppIcon.Video,
        "音频" => AppIcon.Music,
        "压缩包" => AppIcon.Archive,
        "程序" => AppIcon.Gear,
        "代码" => AppIcon.Code,
        "数据库" => AppIcon.Database,
        "文件夹" => AppIcon.Folder,
        _ => AppIcon.File,
    };
}
