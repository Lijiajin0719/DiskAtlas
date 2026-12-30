using System.Text.Json;

using DiskAtlas.Core.Content;

namespace DiskAtlas.Infra;

/// <summary>Resolves the data directory: %LOCALAPPDATA%\DiskAtlas by default, exe\data in portable mode.</summary>
public static class Paths
{
    private static string _dataDir = string.Empty;
    private static bool _portable;
    private static IDataDirStore _store = new RegistryDataDirStore();

    /// <summary>Registry value holding the user-chosen data directory (absent = default).</summary>
    public const string DataDirValueName = "DataDir";

    public static bool Portable => _portable;

    public static string DataDir => _dataDir;

    public static string InstallDir => AppContext.BaseDirectory;

    public static IDataDirStore Store => _store;

    /// <summary>Where data goes when no custom directory is in effect.</summary>
    public static string DefaultDataDir { get; private set; } = string.Empty;

    /// <summary>Custom directory recorded in the store; may be unusable right now.</summary>
    public static string? CustomDataDir { get; private set; }

    public static bool UsingCustomDir { get; private set; }

    /// <summary>Set when a recorded custom directory is unusable and the default was used instead.</summary>
    private static Func<string>? _fallback;
    public static string? FallbackReason => _fallback?.Invoke();

    public static string IndexFile => Path.Combine(_dataDir, "index.daidx");

    /// <summary>Full-text content index (merged with the file index by volume+FRN).</summary>
    public static string ContentIndexFile => Path.Combine(_dataDir, "content.daidx");

    /// <summary>Bookmarks and view history for full-text search.</summary>
    public static string ContentLibraryFile => Path.Combine(_dataDir, "content-library.json");

    public static string MetaFile => Path.Combine(_dataDir, "volumes.json");

    public static string ConfigFile => Path.Combine(_dataDir, "config.json");

    public static string RulesFile => Path.Combine(_dataDir, "rules.json");

    public static string OperationLogFile => Path.Combine(_dataDir, "operations.log");

    public static string AppLogFile => Path.Combine(_dataDir, "diskatlas.log");

    public static string CrashDir => Path.Combine(_dataDir, "crashes");

    public static void Init(IDataDirStore? store = null) =>
        InitAt(store, AppContext.BaseDirectory, Environment.GetEnvironmentVariable("QUICKFIND_PORTABLE"));

    // Tests supply isolated roots. Both entry points exercise the same directory-selection logic.
    internal static void InitAt(IDataDirStore? store, string exeDirectory, string? forced,
        string? localAppData = null, string? tempDirectory = null)
    {
        if (store is not null)
        {
            _store = store;
        }

        string marker = Path.Combine(exeDirectory, "portable.txt");
        bool portable = (forced is "1" or "true") ||
                        (string.IsNullOrEmpty(forced) && File.Exists(marker));

        localAppData ??= Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(localAppData))
        {
            localAppData = tempDirectory ?? Path.GetTempPath();
        }

        string defaultDir = Path.Combine(localAppData, "DiskAtlas");

        CustomDataDir = NormalizeRooted(_store.Get(DataDirValueName));
        UsingCustomDir = false;
        _fallback = null;

        // An explicit choice outranks portable.txt; the stored value is kept on fallback so an
        // unplugged removable drive recovers on the next start.
        if (CustomDataDir is not null)
        {
            try
            {
                Directory.CreateDirectory(CustomDataDir);
                if (IsWritable(CustomDataDir))
                {
                    // No portable probe here: creating <exe>\data would leave an empty second directory after migration.
                    DefaultDataDir = portable ? Path.Combine(exeDirectory, "data") : defaultDir;
                    _dataDir = CustomDataDir;
                    _portable = false;
                    UsingCustomDir = true;
                    return;
                }

                _fallback = () => L10n.T($"上次选择的数据目录不可写：{CustomDataDir}",
                    $"Cannot write to the selected data folder: {CustomDataDir}");
            }
            catch (Exception ex)
            {
                string reason = ex.Message;
                _fallback = () => L10n.T($"上次选择的数据目录无法使用（{reason}）：{CustomDataDir}",
                    $"The selected data folder is unavailable ({reason}): {CustomDataDir}");
            }
        }

        if (portable)
        {
            string candidate = Path.Combine(exeDirectory, "data");
            try
            {
                Directory.CreateDirectory(candidate);
                if (IsWritable(candidate))
                {
                    defaultDir = candidate;
                }
                else
                {
                    portable = false;
                }
            }
            catch
            {
                portable = false;
            }
        }

        DefaultDataDir = defaultDir;
        _portable = portable;
        _dataDir = defaultDir;
        try
        {
            Directory.CreateDirectory(_dataDir);
        }
        catch (Exception)
        {
            _dataDir = Path.Combine(tempDirectory ?? Path.GetTempPath(), "DiskAtlas");
            Directory.CreateDirectory(_dataDir);
        }
    }

    private static string? NormalizeRooted(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        string trimmed = directory.Trim();
        if (!Path.IsPathRooted(trimmed))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
        }
        catch
        {
            return null;
        }
    }

    public static void EnsureDirectories()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            Directory.CreateDirectory(CrashDir);
        }
        catch
        {
        }
    }

    public static bool InstallDirIsWritable() => IsWritable(InstallDir);

    private static bool IsWritable(string directory)
    {
        try
        {
            string probe = Path.Combine(directory, ".qf-probe");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Result grid column definition.</summary>
public sealed class ColumnLayout
{
    public string Name { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayTitle
    {
        get
        {
            var (zh, en) = Name.ToLowerInvariant() switch
            {
                "name" => ("名称", "Name"),
                "path" => ("路径", "Path"),
                "size" => ("大小", "Size"),
                "modified" => ("修改时间", "Modified"),
                "created" => ("创建时间", "Created"),
                "type" => ("类型", "Type"),
                "ext" => ("扩展名", "Extension"),
                "drive" => ("分区", "Drive"),
                "attributes" => ("属性", "Attributes"),
                _ => (Title, Title),
            };
            return string.IsNullOrEmpty(Title) || Title == zh || Title == en ? L10n.T(zh, en) : Title;
        }
    }

    public bool Visible { get; set; } = true;

    public int Width { get; set; } = 120;

    public int Order { get; set; }
}

public sealed class AppConfig
{
    public const int MinMaxResults = 1_000;

    public const int MaxMaxResults = 10_000_000;

    public static int NormalizeMaxResults(int value) =>
        Math.Clamp(value, MinMaxResults, MaxMaxResults);

    public int EffectiveMaxResults => NormalizeMaxResults(MaxResults);

    public int Version { get; set; } = 1;

    public List<string> Volumes { get; set; } = new();

    public bool IndexUserProfile { get; set; } = true;

    public List<string> IncludeDirectories { get; set; } = new();

    public List<string> ExcludedDirectories { get; set; } = new();

    public List<string> IgnorePaths { get; set; } = new();

    public bool AutoStart { get; set; }

    public string Theme { get; set; } = "System";

    private string _uiLanguage = "zh-CN";

    public string UiLanguage
    {
        get => _uiLanguage;
        set => _uiLanguage = string.Equals(value, "en", StringComparison.OrdinalIgnoreCase) ||
                             value?.StartsWith("en-", StringComparison.OrdinalIgnoreCase) == true
            ? "en-US" : "zh-CN";
    }

    public int MaxResults { get; set; } = 100_000;

    public int DebounceMs { get; set; } = 120;

    public bool FloatingWindowEnabled { get; set; } = true;

    public int FloatingWindowX { get; set; } = 60;

    public int FloatingWindowY { get; set; } = 60;

    public int FloatingWindowWidth { get; set; } = 420;

    public int FloatingWindowHeight { get; set; } = 320;

    public int FloatingWindowOpacity { get; set; } = 90;

    public bool FloatingWindowTopMost { get; set; } = true;

    public bool FloatingBadgeEnabled { get; set; } = true;

    /// <summary>Global hotkey in canonical text form (e.g. <c>Ctrl+Alt+Q</c>); empty disables it.</summary>
    public string GlobalHotkey { get; set; } = string.Empty;

    // Restore geometry in logical pixels; -1 / 0 = not saved (UI falls back to the centered default).

    public int WindowX { get; set; } = -1;

    public int WindowY { get; set; } = -1;

    public int WindowWidth { get; set; } = 0;

    public int WindowHeight { get; set; } = 0;

    /// <summary>Monitor DPI when Width/Height were saved; 0 = legacy, interpret at current DPI.</summary>
    public int WindowDpi { get; set; }

    /// <summary>Start maximized; the restore rectangle is saved separately.</summary>
    public bool WindowMaximized { get; set; }

    /// <summary>Column names in display order; null = default order.</summary>
    public List<string>? ColumnOrder { get; set; }

    /// <summary>User-resized widths keyed by column name; null or missing = auto-fit.</summary>
    public Dictionary<string, int>? ColumnWidths { get; set; }

    /// <summary>DPI when ColumnWidths were saved; 0 = legacy, interpret at current DPI.</summary>
    public int ColumnWidthsDpi { get; set; }

    public bool MinimizeToTray { get; set; } = true;

    public bool AiSearchOtherFixedDrives { get; set; } = true;

    public bool BackgroundAutoRefresh { get; set; } = true;

    public bool ShowHiddenFiles { get; set; }

    public bool ShowSystemFiles { get; set; } = true;

    public bool ChineseSearchAssist { get; set; } = true;

    /// <summary>Enable the full-text content index used by the Full-text Search page.</summary>
    public bool ContentIndexEnabled { get; set; } = true;

    /// <summary>Automatically keep the content index in sync with the file index.</summary>
    public bool ContentIndexAutoSync { get; set; } = true;

    /// <summary>Run OCR on image files and scanned PDFs locally.</summary>
    public bool ContentOcrEnabled { get; set; } = true;

    private bool _legacyContentAll;
    private ContentIndexTypeMode? _contentMode;
    private string[] _contentCustomTypes = Array.Empty<string>();

    public bool ContentIndexAllExtensions
    {
        get => ContentIndexTypeMode == ContentIndexTypeMode.All;
        set => _legacyContentAll = value;
    }

    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter))]
    public ContentIndexTypeMode ContentIndexTypeMode
    {
        get => _contentMode ?? (_legacyContentAll ? ContentIndexTypeMode.All : ContentIndexTypeMode.Default);
        set => _contentMode = Enum.IsDefined(value) ? value : ContentIndexTypeMode.Default;
    }

    public string[] ContentIndexCustomExtensions
    {
        get => (string[])_contentCustomTypes.Clone();
        set => _contentCustomTypes = ContentIndexService.NormalizeExtensions(value);
    }

    public bool ContentIndexScopePending { get; set; }

    public bool RowColoring { get; set; }

    public int MaxMftRecords { get; set; } = 4_000_000;

    /// <summary>Background USN sync; restricted (non-admin) mode cannot read the journal, so first-run defaults follow elevation.</summary>
    public bool EnableUsnSync { get; set; } = true;

    public int SyncIntervalMs { get; set; } = 2000;

    public int RecentRefreshMs { get; set; } = 3000;

    public bool RecentAutoRefresh { get; set; } = true;

    public long DuplicateMinSize { get; set; } = 1024 * 1024;

    /// <summary>Keep strategy for duplicate sets; 0 = path order.</summary>
    public int DuplicateKeepStrategy { get; set; }

    /// <summary>Max images compared for near-duplicates; 0 disables it.</summary>
    public int DuplicateSimilarLimit { get; set; }

    /// <summary>dHash Hamming distance threshold (0-16); larger is looser.</summary>
    public int SimilarImageDistance { get; set; } = 6;

    /// <summary>Enables the app's only permanent-delete path; off by default.</summary>
    public bool AllowPermanentRecyclePurge { get; set; }

    public bool OnboardingSeen { get; set; }

    // Older profiles may not contain OnboardingSeen. Only a missing configuration is new.
    internal bool IsFirstLaunch { get; private set; }

    /// <summary>Age threshold in days; only used when <see cref="AllowPermanentRecyclePurge"/> is set.</summary>
    public int RecyclePurgeAgeDays { get; set; } = 90;

    /// <summary>Path prefixes the self-check stops reporting; separate from the search ignore list.</summary>
    public List<string> PrivacyIgnored { get; set; } = new();

    public string RecentRange { get; set; } = "week";

    public DateTime RecentCustomFrom { get; set; } = DateTime.Now.AddDays(-7);

    public DateTime RecentCustomTo { get; set; } = DateTime.Now;

    public int PreviewPanelWidth { get; set; } = 320;
    public int FullTextPreviewWidth { get; set; } = 420;
    /// <summary>Height of the in-document find area in logical pixels; 0 uses the default layout.</summary>
    public int FullTextFindHeight { get; set; }
    public bool FullTextColumnFiltersVisible { get; set; } = true;

    /// <summary>Expanded rail width in 96-dpi logical pixels, independent of collapse state.</summary>
    public int NavigationWidth { get; set; } = 178;
    public bool NavigationCollapsed { get; set; }

    public string SortColumn { get; set; } = "name";

    public bool SortDescending { get; set; }

    public bool SmartRanking { get; set; } = true;

    public bool SortModeExplicit { get; set; }

    public string SecondarySortColumn { get; set; } = "modified";

    public bool SecondarySortDescending { get; set; } = true;

    public List<ColumnLayout> Columns { get; set; } = DefaultColumns();

    public static List<ColumnLayout> DefaultColumns() => new()
    {
        new() { Name = "name", Title = "名称", Visible = true, Width = 260, Order = 0 },
        new() { Name = "path", Title = "路径", Visible = true, Width = 420, Order = 1 },
        new() { Name = "size", Title = "大小", Visible = true, Width = 96, Order = 2 },
        new() { Name = "modified", Title = "修改时间", Visible = true, Width = 140, Order = 3 },
        new() { Name = "created", Title = "创建时间", Visible = true, Width = 140, Order = 4 },
        new() { Name = "type", Title = "类型", Visible = true, Width = 80, Order = 5 },
        new() { Name = "ext", Title = "扩展名", Visible = true, Width = 72, Order = 6 },
        new() { Name = "drive", Title = "分区", Visible = false, Width = 56, Order = 7 },
        new() { Name = "attributes", Title = "属性", Visible = false, Width = 130, Order = 8 },
    };

    public ColumnLayout? Column(string name) => Columns.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public AppConfig Clone()
    {
        var clone = new AppConfig
        {
            Version = Version,
            IndexUserProfile = IndexUserProfile,
            AutoStart = AutoStart,
            Theme = Theme,
            UiLanguage = UiLanguage,
            MaxResults = MaxResults,
            DebounceMs = DebounceMs,
            FloatingWindowEnabled = FloatingWindowEnabled,
            FloatingWindowX = FloatingWindowX,
            FloatingWindowY = FloatingWindowY,
            FloatingWindowWidth = FloatingWindowWidth,
            FloatingWindowHeight = FloatingWindowHeight,
            FloatingWindowOpacity = FloatingWindowOpacity,
            FloatingWindowTopMost = FloatingWindowTopMost,
            FloatingBadgeEnabled = FloatingBadgeEnabled,
            GlobalHotkey = GlobalHotkey,
            WindowX = WindowX,
            WindowY = WindowY,
            WindowWidth = WindowWidth,
            WindowHeight = WindowHeight,
            WindowMaximized = WindowMaximized,
            MinimizeToTray = MinimizeToTray,
            AiSearchOtherFixedDrives = AiSearchOtherFixedDrives,
            BackgroundAutoRefresh = BackgroundAutoRefresh,
            ShowHiddenFiles = ShowHiddenFiles,
            ShowSystemFiles = ShowSystemFiles,
            ChineseSearchAssist = ChineseSearchAssist,
            ContentIndexEnabled = ContentIndexEnabled,
            ContentIndexAutoSync = ContentIndexAutoSync,
            ContentOcrEnabled = ContentOcrEnabled,
            ContentIndexTypeMode = ContentIndexTypeMode,
            ContentIndexCustomExtensions = ContentIndexCustomExtensions,
            ContentIndexScopePending = ContentIndexScopePending,
            MaxMftRecords = MaxMftRecords,
            EnableUsnSync = EnableUsnSync,
            SyncIntervalMs = SyncIntervalMs,
            RecentRefreshMs = RecentRefreshMs,
            RecentAutoRefresh = RecentAutoRefresh,
            PreviewPanelWidth = PreviewPanelWidth,
            FullTextPreviewWidth = FullTextPreviewWidth,
            FullTextFindHeight = FullTextFindHeight,
            FullTextColumnFiltersVisible = FullTextColumnFiltersVisible,
            NavigationWidth = NavigationWidth, NavigationCollapsed = NavigationCollapsed,
            DuplicateMinSize = DuplicateMinSize,
            RecentRange = RecentRange,
            RecentCustomFrom = RecentCustomFrom,
            RecentCustomTo = RecentCustomTo,
            SortColumn = SortColumn,
            SortDescending = SortDescending,
            SmartRanking = SmartRanking,
            SortModeExplicit = SortModeExplicit,
            SecondarySortColumn = SecondarySortColumn,
            SecondarySortDescending = SecondarySortDescending,
            DuplicateKeepStrategy = DuplicateKeepStrategy,
            DuplicateSimilarLimit = DuplicateSimilarLimit,
            SimilarImageDistance = SimilarImageDistance,
            RowColoring = RowColoring,
            AllowPermanentRecyclePurge = AllowPermanentRecyclePurge,
            RecyclePurgeAgeDays = RecyclePurgeAgeDays,
            OnboardingSeen = OnboardingSeen,
        };
        clone.Volumes.AddRange(Volumes);
        clone.IncludeDirectories.AddRange(IncludeDirectories);
        clone.ExcludedDirectories.AddRange(ExcludedDirectories);
        clone.IgnorePaths.AddRange(IgnorePaths);
        clone.Columns = Columns.Select(c => new ColumnLayout
        {
            Name = c.Name, Title = c.Title, Visible = c.Visible, Width = c.Width, Order = c.Order,
        }).ToList();
        clone.PrivacyIgnored.AddRange(PrivacyIgnored);
        if (ColumnOrder is not null)
        {
            clone.ColumnOrder = new List<string>(ColumnOrder);
        }
        if (ColumnWidths is not null)
        {
            clone.ColumnWidths = new Dictionary<string, int>(ColumnWidths);
        }
        return clone;
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    /// <summary>Serializes config IO; concurrent saves to the same temp file would throw IOException.</summary>
    private static readonly object ConfigFileGate = new();

    public static AppConfig Load(string path)
    {
        lock (ConfigFileGate)
        {
            return LoadCore(path);
        }
    }

    private static AppConfig LoadCore(string path)
    {
        if (!File.Exists(path))
        {
            var fresh = FreshDefaults();
            fresh.IsFirstLaunch = true;
            return fresh;
        }

        try
        {
            string json = File.ReadAllText(path);
            var config = JsonSerializer.Deserialize<AppConfig>(json, Options) ?? FreshDefaults();
            if (config.Version < 1)
            {
                config.Version = 1;
            }
            config.NormalizePaths();
            config.EnsureColumns();
            config.MaxResults = NormalizeMaxResults(config.MaxResults);
            return config;
        }
        catch (Exception)
        {
            return FreshDefaults();
        }
    }

    /// <summary>Fresh install defaults: USN sync follows elevation, since restricted mode cannot read the journal.</summary>
    private static AppConfig FreshDefaults()
    {
        var fresh = new AppConfig();
        try
        {
            fresh.EnableUsnSync = CrashHandler.IsAdministrator();
        }
        catch
        {
            // Identity probe failed; keep USN sync off.
            fresh.EnableUsnSync = false;
        }
        return fresh;
    }

    /// <summary>Canonicalizes separators in stored paths (hand-edited config may use / or //).</summary>
    public void NormalizePaths()
    {
        NormalizeList(Volumes);
        NormalizeList(IncludeDirectories);
        NormalizeList(ExcludedDirectories);
        NormalizeList(IgnorePaths);
    }

    private static void NormalizeList(List<string> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            list[i] = Core.PathUtil.Normalize(list[i]);
        }
    }

    public void Save(string path)
    {
        EnsureColumns();
        string json = JsonSerializer.Serialize(this, Options);
        lock (ConfigFileGate)
        {
            // Temp name carries pid and sequence so concurrent or leftover files never collide.
            string temp = $"{path}.{Environment.ProcessId}.{Interlocked.Increment(ref _saveSeq)}.tmp";
            try
            {
                File.WriteAllText(temp, json);
                File.Move(temp, path, overwrite: true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch
                {
                    // A leftover temp file is harmless.
                }
            }
        }
    }

    private static int _saveSeq;

    private void EnsureColumns()
    {
        var defaults = DefaultColumns();
        foreach (var column in defaults)
        {
            if (!Columns.Any(c => c.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase)))
            {
                Columns.Add(column);
            }
        }
    }

    public static AppConfig Import(string path)
    {
        string json = File.ReadAllText(path);
        var config = JsonSerializer.Deserialize<AppConfig>(json, Options) ?? new AppConfig();
        config.EnsureColumns();
        return config;
    }

    public void Export(string path)
    {
        Save(path);
    }

    /// <summary>Copies another config's values into this instance in place.</summary>
    public void ApplyFrom(AppConfig other)
    {
        Version = other.Version;
        IndexUserProfile = other.IndexUserProfile;
        AutoStart = other.AutoStart;
        Theme = other.Theme;
        UiLanguage = other.UiLanguage;
        MaxResults = other.MaxResults;
        DebounceMs = other.DebounceMs;
        FloatingWindowEnabled = other.FloatingWindowEnabled;
        FloatingWindowX = other.FloatingWindowX;
        FloatingWindowY = other.FloatingWindowY;
        FloatingWindowWidth = other.FloatingWindowWidth;
        FloatingWindowHeight = other.FloatingWindowHeight;
        FloatingWindowOpacity = other.FloatingWindowOpacity;
        FloatingWindowTopMost = other.FloatingWindowTopMost;
        FloatingBadgeEnabled = other.FloatingBadgeEnabled;
        GlobalHotkey = other.GlobalHotkey;
        WindowX = other.WindowX;
        WindowY = other.WindowY;
        WindowWidth = other.WindowWidth;
        WindowHeight = other.WindowHeight;
        WindowMaximized = other.WindowMaximized;
        ColumnOrder = other.ColumnOrder is null ? null : new List<string>(other.ColumnOrder);
        ColumnWidths = other.ColumnWidths is null ? null : new Dictionary<string, int>(other.ColumnWidths);
        MinimizeToTray = other.MinimizeToTray;
        AiSearchOtherFixedDrives = other.AiSearchOtherFixedDrives;
        BackgroundAutoRefresh = other.BackgroundAutoRefresh;
        ShowHiddenFiles = other.ShowHiddenFiles;
        ShowSystemFiles = other.ShowSystemFiles;
        ChineseSearchAssist = other.ChineseSearchAssist;
        ContentIndexEnabled = other.ContentIndexEnabled;
        ContentIndexAutoSync = other.ContentIndexAutoSync;
        ContentOcrEnabled = other.ContentOcrEnabled;
        ContentIndexTypeMode = other.ContentIndexTypeMode;
        ContentIndexCustomExtensions = other.ContentIndexCustomExtensions;
        ContentIndexScopePending = other.ContentIndexScopePending;
        MaxMftRecords = other.MaxMftRecords;
        EnableUsnSync = other.EnableUsnSync;
        SyncIntervalMs = other.SyncIntervalMs;
        RecentRefreshMs = other.RecentRefreshMs;
        RecentAutoRefresh = other.RecentAutoRefresh;
        PreviewPanelWidth = other.PreviewPanelWidth;
        FullTextPreviewWidth = other.FullTextPreviewWidth;
        FullTextFindHeight = other.FullTextFindHeight;
        FullTextColumnFiltersVisible = other.FullTextColumnFiltersVisible;
        NavigationWidth = other.NavigationWidth; NavigationCollapsed = other.NavigationCollapsed;
        DuplicateMinSize = other.DuplicateMinSize;
        RecentRange = other.RecentRange;
        RecentCustomFrom = other.RecentCustomFrom;
        RecentCustomTo = other.RecentCustomTo;
        SortColumn = other.SortColumn;
        SortDescending = other.SortDescending;
        SmartRanking = other.SmartRanking;
        SortModeExplicit = other.SortModeExplicit;
        SecondarySortColumn = other.SecondarySortColumn;
        SecondarySortDescending = other.SecondarySortDescending;
        DuplicateKeepStrategy = other.DuplicateKeepStrategy;
        DuplicateSimilarLimit = other.DuplicateSimilarLimit;
        SimilarImageDistance = other.SimilarImageDistance;

        RowColoring = other.RowColoring;
        AllowPermanentRecyclePurge = other.AllowPermanentRecyclePurge;
        RecyclePurgeAgeDays = other.RecyclePurgeAgeDays;
        OnboardingSeen |= other.OnboardingSeen;
        CopyList(PrivacyIgnored, other.PrivacyIgnored);

        CopyList(Volumes, other.Volumes);
        CopyList(IncludeDirectories, other.IncludeDirectories);
        CopyList(ExcludedDirectories, other.ExcludedDirectories);
        CopyList(IgnorePaths, other.IgnorePaths);
        Columns.Clear();
        Columns.AddRange(other.Columns);
    }

    private static void CopyList(List<string> target, List<string> source)
    {
        target.Clear();
        target.AddRange(source);
    }
}
