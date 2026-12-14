using System.Diagnostics;

namespace DiskAtlas.Infra;

/// <summary>Starts a replacement process that waits for this one to release the single-instance mutex.</summary>
public static class AppRestart
{
    public const string RelaunchArgument = "--relaunch";

    public static bool TryStartReplacement()
    {
        try
        {
            string? executable = Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable))
            {
                return false;
            }

            var info = new ProcessStartInfo(executable)
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            info.ArgumentList.Add(RelaunchArgument);
            Process.Start(info);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
