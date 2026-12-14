using System.Drawing.Drawing2D;

namespace DiskAtlas.UI;

internal static class AgentBrandIcons
{
    private static readonly Dictionary<string, Bitmap> Loaded = new();

    internal static bool Draw(Graphics g, string id, Rectangle box)
    {
        string? key = id switch
        {
            "trae" or "trae-cn" or "trae-solo" or "trae-solo-cn" => "trae-color",
            "workbuddy" or "workbuddy-ai" => "workbuddy-color",
            "qoder" or "qoder-cn" or "qoderwork" or "qoderwork-cn" => "qoder-color",
            "claude" or "claude-desktop" => "claude-color",
            "deepseek-harness" => "deepseek-color",
            "copilot-cli" or "code" => "githubcopilot",
            "chatgpt" => "openai",
            "hermes" => "hermesagent",
            "cline" or "opencode" or "cursor" or "windsurf" => id,
            "kiro" or "gemini" or "codex" or "codebuddy" or "antigravity" or "openclaw" or "qwen" => id + "-color",
            _ => null
        };
        if (key is null) return false;

        lock (Loaded)
        {
            if (!Loaded.TryGetValue(key, out var bitmap))
            {
                using var resource = typeof(AgentBrandIcons).Assembly.GetManifestResourceStream($"DiskAtlas.Assets.AgentIcons.{key}.png");
                if (resource == null) return false;
                using var original = Image.FromStream(resource);
                bitmap = new Bitmap(96, 96, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
                using var surface = Graphics.FromImage(bitmap);
                surface.InterpolationMode = InterpolationMode.HighQualityBicubic;
                surface.PixelOffsetMode = PixelOffsetMode.HighQuality;
                surface.DrawImage(original, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
                Loaded.Add(key, bitmap);
            }

            var state = g.Save();
            try
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                Theme.FillRoundedRectangle(g, Brushes.White, box, Math.Max(2, box.Width / 4));
                int inset = Math.Max(1, box.Width / 10);
                g.DrawImage(bitmap, Rectangle.Inflate(box, -inset, -inset));
            }
            finally { g.Restore(state); }
        }
        return true;
    }
}
