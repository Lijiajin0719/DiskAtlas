namespace DiskAtlas.Infra;

/// <summary>Data-directory change recorded by settings and applied at startup, before any store captures paths.</summary>
public sealed class PendingDataDirSwitch
{
    public const string TargetValueName = "PendingDataDir";
    public const string ModeValueName = "PendingDataDirMode";
    public const string DeleteSourceValueName = "PendingDataDirDeleteSource";
    public const string ErrorValueName = "LastDataDirSwitchError";

    public string Target { get; init; } = string.Empty;

    public DataDirSwitchMode Mode { get; init; }

    public bool DeleteSource { get; init; }

    public static PendingDataDirSwitch? Read(IDataDirStore store)
    {
        string? target = store.Get(TargetValueName);
        if (string.IsNullOrWhiteSpace(target))
        {
            return null;
        }

        DataDirSwitchMode mode = string.Equals(
            store.Get(ModeValueName),
            nameof(DataDirSwitchMode.FreshIndex),
            StringComparison.OrdinalIgnoreCase)
            ? DataDirSwitchMode.FreshIndex
            : DataDirSwitchMode.Migrate;

        bool deleteSource = string.Equals(store.Get(DeleteSourceValueName), "1", StringComparison.Ordinal);

        return new PendingDataDirSwitch
        {
            Target = target,
            Mode = mode,
            DeleteSource = deleteSource,
        };
    }

    public static void Write(IDataDirStore store, string target, DataDirSwitchMode mode, bool deleteSource)
    {
        store.Set(TargetValueName, target);
        store.Set(ModeValueName, mode.ToString());
        store.Set(DeleteSourceValueName, deleteSource ? "1" : "0");
        store.Set(ErrorValueName, null);
    }

    public static void Clear(IDataDirStore store)
    {
        store.Set(TargetValueName, null);
        store.Set(ModeValueName, null);
        store.Set(DeleteSourceValueName, null);
    }

    public static string? ReadError(IDataDirStore store) => store.Get(ErrorValueName);

    public static void RecordError(IDataDirStore store, string? message) => store.Set(ErrorValueName, message);
}

public static class DataDirSwitchApplier
{
    public sealed class Result
    {
        public bool Applied { get; init; }

        public bool Failed { get; init; }

        public string? Message { get; init; }

        public int FileCount { get; init; }

        public long Bytes { get; init; }
    }

    /// <summary>Performs the recorded switch; on failure the pending record is dropped and the old directory kept.</summary>
    public static Result Apply(
        PendingDataDirSwitch pending,
        IDataDirStore store,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        string source = Paths.DataDir;
        string target = pending.Target;

        string? invalid = DataDirMigrator.Validate(source, target, out _);
        if (invalid is not null)
        {
            return Fail(store, invalid);
        }

        long needed = DataDirMigrator.MeasureBytes(source, pending.Mode);
        if (!DataDirMigrator.HasEnoughSpace(target, needed, out long free))
        {
            return Fail(store, (L10n.IsEnglish ? $"Not enough space: about {needed / (1024 * 1024)} MB required; {free / (1024 * 1024)} MB available." : $"目标位置可用空间不足：需要约 {needed / (1024 * 1024)} MB，可用 {free / (1024 * 1024)} MB。"));
        }

        int fileCount = DataDirMigrator.CollectFiles(source, pending.Mode).Count;

        try
        {
            DataDirMigrator.Execute(source, target, pending.Mode, progress, cancellationToken);
        }
        catch (Exception ex)
        {
            return Fail(store, (L10n.IsEnglish ? $"Could not move the data: {ex.Message}" : $"迁移失败：{ex.Message}"));
        }

        bool targetIsDefault = SamePath(target, Paths.DefaultDataDir);
        store.Set(Paths.DataDirValueName, targetIsDefault ? null : target);
        PendingDataDirSwitch.Clear(store);
        PendingDataDirSwitch.RecordError(store, null);

        string? note = null;
        if (pending.DeleteSource && !SamePath(source, target) &&
            !DataDirMigrator.TryDeleteDirectory(source, out string deleteError))
        {
            note = (L10n.IsEnglish ? $"Could not remove the old folder ({deleteError}). You may delete it manually later: {source}" : $"旧目录未能删除（{deleteError}），可稍后手动删除：{source}");
        }

        return new Result
        {
            Applied = true,
            Message = note,
            FileCount = fileCount,
            Bytes = needed,
        };
    }

    private static Result Fail(IDataDirStore store, string message)
    {
        PendingDataDirSwitch.Clear(store);
        PendingDataDirSwitch.RecordError(store, message);
        return new Result { Failed = true, Message = message };
    }

    private static bool SamePath(string left, string right)
    {
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }
}
