using System.Text;
using System.Text.Json;
using DiskAtlas.Core.Volume;
using DiskAtlas.Infra;

namespace DiskAtlas.Core.Insights;

/// <summary>Tag name and color; an empty color means the UI derives one.</summary>
public sealed class TagDefinition
{
    public string Name { get; set; } = string.Empty;

    public string Color { get; set; } = string.Empty;
}

public sealed class TaggedItem
{
    public string Path { get; set; } = string.Empty;

    public List<string> Tags { get; set; } = new();
}

/// <summary>A tag with its usage count.</summary>
public sealed class TagInfo
{
    public string Name { get; set; } = string.Empty;

    public string Color { get; set; } = string.Empty;

    public int Count { get; set; }
}

/// <summary>
/// Tag store persisted to data/tags.json; paths are normalized before storing.
/// USN renames/moves migrate tags before ApplyUsnBatch, while old paths still resolve.
/// </summary>
public static class TagStore
{
    public const int MaxTags = 200;
    public const int MaxItems = 50_000;
    public const int MaxTagsPerItem = 20;

    private static readonly object Gate = new();
    private static readonly string FilePath = Path.Combine(Paths.DataDir, "tags.json");

    private static TagFile? _cache;
    private static readonly Dictionary<string, long> LastTouched = new(StringComparer.OrdinalIgnoreCase);
    private static long _touchSequence;

    // Path and color indexes are rebuilt lazily whenever the revision changes.
    private static int _revision;
    private static Dictionary<string, TaggedItem>? _itemIndex;
    private static int _itemIndexRevision;
    private static Dictionary<string, string>? _colorIndex;
    private static int _colorIndexRevision;

    /// <summary>Increments on every persist so downstream caches can detect changes.</summary>
    public static long Revision => _revision;

    public static List<string> ListByPath(string path)
    {
        string key = NormalizePath(path);
        if (key.Length == 0)
        {
            return new List<string>();
        }

        lock (Gate)
        {
            var item = FindItem(Data, key);
            return item is null ? new List<string>() : new List<string>(item.Tags);
        }
    }

    public static List<TagInfo> AllTags()
    {
        lock (Gate)
        {
            var counts = CountUsage(Data);
            return Data.Tags
                .Select(definition => new TagInfo
                {
                    Name = definition.Name,
                    Color = definition.Color,
                    Count = counts.TryGetValue(definition.Name, out int count) ? count : 0,
                })
                .OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public static List<TagInfo> AllUsedTags()
    {
        lock (Gate)
        {
            var colors = Data.Tags.ToDictionary(
                definition => definition.Name, definition => definition.Color,
                StringComparer.OrdinalIgnoreCase);

            return CountUsage(Data)
                .Select(pair => new TagInfo
                {
                    Name = pair.Key,
                    Color = colors.TryGetValue(pair.Key, out string? color) ? color : string.Empty,
                    Count = pair.Value,
                })
                .OrderByDescending(info => info.Count)
                .ThenBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>Creates the tag if missing; existing tags keep their color.</summary>
    public static bool EnsureTag(string name, string color = "")
    {
        string tag = NormalizeTag(name);
        if (tag.Length == 0)
        {
            return false;
        }

        lock (Gate)
        {
            var data = Data;
            foreach (var definition in data.Tags)
            {
                if (string.Equals(definition.Name, tag, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (data.Tags.Count >= MaxTags)
            {
                Log.Current.Warn((L10n.IsEnglish ? $"Tag limit reached ({MaxTags}). Skipped: {tag}" : $"标签定义已达上限 {MaxTags}，忽略新标签：{tag}"));
                return false;
            }

            data.Tags.Add(new TagDefinition { Name = tag, Color = color ?? string.Empty });
            Persist(data);
            return true;
        }
    }

    /// <summary>Replaces the path's tags; an empty set removes them.</summary>
    public static void SetTags(string path, IEnumerable<string>? tags)
    {
        string key = NormalizePath(path);
        if (key.Length == 0)
        {
            return;
        }

        var cleaned = CleanTagList(tags);
        lock (Gate)
        {
            var data = Data;
            var item = FindItem(data, key);
            if (cleaned.Count == 0)
            {
                if (item is not null)
                {
                    data.Items.Remove(item);
                    LastTouched.Remove(key);
                    Persist(data);
                }

                return;
            }

            if (item is null)
            {
                item = new TaggedItem { Path = key };
                data.Items.Add(item);
                EvictItemsIfNeeded(data);
            }

            item.Tags = cleaned;
            LastTouched[key] = ++_touchSequence;

            // Free-form tags need a definition, or rename/delete cannot find them.
            foreach (string tag in cleaned)
            {
                bool defined = false;
                foreach (var definition in data.Tags)
                {
                    if (string.Equals(definition.Name, tag, StringComparison.OrdinalIgnoreCase))
                    {
                        defined = true;
                        break;
                    }
                }

                if (!defined && data.Tags.Count < MaxTags)
                {
                    data.Tags.Add(new TagDefinition { Name = tag, Color = string.Empty });
                }
            }

            Persist(data);
        }
    }

    public static bool AddTag(string path, string tag)
    {
        string normalizedTag = NormalizeTag(tag);
        if (normalizedTag.Length == 0)
        {
            return false;
        }

        var current = ListByPath(path);
        if (current.Contains(normalizedTag, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        if (current.Count >= MaxTagsPerItem)
        {
            return false;
        }

        current.Add(normalizedTag);
        SetTags(path, current);
        return true;
    }

    public static bool RemoveTag(string path, string tag)
    {
        string normalizedTag = NormalizeTag(tag);
        if (normalizedTag.Length == 0)
        {
            return false;
        }

        var current = ListByPath(path);
        int removed = current.RemoveAll(value =>
            string.Equals(value, normalizedTag, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
        {
            return false;
        }

        SetTags(path, current);
        return true;
    }

    /// <summary>Renames a tag everywhere; merges when the new name already exists.</summary>
    public static bool RenameTag(string oldName, string newName)
    {
        string from = NormalizeTag(oldName);
        string to = NormalizeTag(newName);
        if (from.Length == 0 || to.Length == 0 || string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        lock (Gate)
        {
            var data = Data;
            var source = data.Tags.FirstOrDefault(definition =>
                string.Equals(definition.Name, from, StringComparison.OrdinalIgnoreCase));
            var target = data.Tags.FirstOrDefault(definition =>
                string.Equals(definition.Name, to, StringComparison.OrdinalIgnoreCase));

            if (source is null && target is null)
            {
                return false;
            }

            if (target is null)
            {
                if (source is not null)
                {
                    source.Name = to;
                }
                else
                {
                    data.Tags.Add(new TagDefinition { Name = to });
                }
            }
            else if (source is not null)
            {
                data.Tags.Remove(source);
            }

            foreach (var item in data.Items)
            {
                for (int i = 0; i < item.Tags.Count; i++)
                {
                    if (string.Equals(item.Tags[i], from, StringComparison.OrdinalIgnoreCase))
                    {
                        item.Tags[i] = to;
                    }
                }

                item.Tags = item.Tags.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }

            Persist(data);
            return true;
        }
    }

    public static bool SetTagColor(string name, string color)
    {
        string tag = NormalizeTag(name);
        if (tag.Length == 0)
        {
            return false;
        }

        lock (Gate)
        {
            var data = Data;
            foreach (var definition in data.Tags)
            {
                if (string.Equals(definition.Name, tag, StringComparison.OrdinalIgnoreCase))
                {
                    definition.Color = color ?? string.Empty;
                    Persist(data);
                    return true;
                }
            }

            data.Tags.Add(new TagDefinition { Name = tag, Color = color ?? string.Empty });
            Persist(data);
            return true;
        }
    }

    /// <summary>Removes the tag everywhere; returns the number of affected items.</summary>
    public static int DeleteTag(string name)
    {
        string tag = NormalizeTag(name);
        if (tag.Length == 0)
        {
            return 0;
        }

        lock (Gate)
        {
            var data = Data;
            data.Tags.RemoveAll(definition =>
                string.Equals(definition.Name, tag, StringComparison.OrdinalIgnoreCase));

            int affected = 0;
            foreach (var item in data.Items)
            {
                int removed = item.Tags.RemoveAll(value =>
                    string.Equals(value, tag, StringComparison.OrdinalIgnoreCase));
                if (removed > 0)
                {
                    affected++;
                }
            }

            data.Items.RemoveAll(item => item.Tags.Count == 0);
            Persist(data);
            return affected;
        }
    }

    public static bool IsTagged(string path, IReadOnlyList<string> requiredTags)
    {
        if (requiredTags.Count == 0)
        {
            return true;
        }

        string key = NormalizePath(path);
        if (key.Length == 0)
        {
            return false;
        }

        lock (Gate)
        {
            var item = FindItem(Data, key);
            if (item is null)
            {
                return false;
            }

            foreach (string required in requiredTags)
            {
                if (!item.Tags.Contains(required, StringComparer.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
    }

    internal static void ResetForTest()
    {
        lock (Gate)
        {
            _cache = null;
            _itemIndex = null;
            _colorIndex = null;
            _itemIndexRevision = _revision;
            _colorIndexRevision = _revision;
            LastTouched.Clear();
            _touchSequence = 0;
        }
    }


    /// <summary>Migrates tags on renames/moves; must run before ApplyUsnBatch while parents still resolve.</summary>
    public static void OnUsnBatch(VolumeIndex volume, IReadOnlyList<UsnRecord> records)
    {
        if (volume is null || records is null || records.Count == 0)
        {
            return;
        }

        lock (Gate)
        {
            var data = Data;
            if (data.Items.Count == 0)
            {
                return;
            }
        }

        try
        {
            // A rename/move produces paired OLD/NEW_NAME records.
            Dictionary<long, (string? OldPath, string? NewPath, bool IsDirectory)>? pairs = null;
            foreach (var record in records)
            {
                bool isOld = (record.Reason & 0x00001000u) != 0;
                bool isNew = (record.Reason & 0x00002000u) != 0;
                if (!isOld && !isNew)
                {
                    continue;
                }

                string? path = ResolvePath(volume, record.ParentFrn, record.Name);
                if (path is null)
                {
                    continue;
                }

                pairs ??= new Dictionary<long, (string?, string?, bool)>();
                pairs.TryGetValue(record.Frn, out var pair);
                bool isDirectory = (record.Attributes & 0x0010) != 0 || pair.IsDirectory;
                if (isOld)
                {
                    pair.OldPath = path;
                }
                if (isNew)
                {
                    pair.NewPath = path;
                }

                pairs[record.Frn] = (pair.OldPath, pair.NewPath, isDirectory);
            }

            if (pairs is null || pairs.Count == 0)
            {
                return;
            }

            lock (Gate)
            {
                var data = Data;
                if (data.Items.Count == 0)
                {
                    return;
                }

                int migrated = MigrateLocked(data, pairs.Values);
                if (migrated > 0)
                {
                    Persist(data);
                }
            }
        }
        catch (Exception ex)
        {
            // Tag follow failures must not break index sync.
            Log.Current.Warn(L10n.T("标签路径跟随失败：", "Could not update tagged path: ") + ex.Message);
        }
    }

    /// <summary>Applies old-to-new path moves to tag items and returns the migrated count.</summary>
    private static int MigrateLocked(TagFile data, IEnumerable<(string? OldPath, string? NewPath, bool IsDirectory)> moves)
    {
        var byPath = new Dictionary<string, TaggedItem>(data.Items.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in data.Items)
        {
            byPath.TryAdd(item.Path, item);
        }

        var dirMoves = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var exactMoves = new List<(string OldPath, string NewPath)>();
        foreach (var (oldPath, newPath, isDirectory) in moves)
        {
            if (oldPath is null || newPath is null ||
                string.Equals(oldPath, newPath, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            exactMoves.Add((oldPath, newPath));
            if (isDirectory)
            {
                dirMoves[TrimRoot(oldPath)] = TrimRoot(newPath);
            }
        }

        if (exactMoves.Count == 0)
        {
            return 0;
        }

        // At most one moved ancestor is applied; ambiguous cases are left untouched.
        var exactTargets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (oldPath, newPath) in exactMoves)
        {
            exactTargets.TryAdd(TrimRoot(oldPath), newPath);
        }

        var updates = new List<(TaggedItem Item, string OldPath, string NewPath)>();
        foreach (var item in data.Items)
        {
            int movedAncestorCount = 0;
            string? nearestMoved = null;
            string? ancestor = TrimRoot(ParentOf(item.Path));
            while (ancestor.Length > 0)
            {
                if (dirMoves.TryGetValue(ancestor, out string? _))
                {
                    movedAncestorCount++;
                    nearestMoved ??= ancestor;   // Walk deepest to shallowest
                }

                string? next = ParentOf(ancestor);
                if (next is null || next == ancestor)
                {
                    break;
                }

                ancestor = TrimRoot(next);
            }

            string selfKey = TrimRoot(item.Path);
            if (movedAncestorCount == 0)
            {
                if (exactTargets.TryGetValue(selfKey, out string? selfTarget) &&
                    !string.Equals(selfTarget, item.Path, StringComparison.OrdinalIgnoreCase))
                {
                    updates.Add((item, item.Path, selfTarget));
                }

                continue;
            }

            if (movedAncestorCount > 1 || exactTargets.ContainsKey(selfKey) || nearestMoved is null)
            {
                continue;
            }

            string newRoot = dirMoves[nearestMoved];
            string tail = item.Path.Length > nearestMoved.Length
                ? item.Path[(nearestMoved.Length + 1)..]
                : string.Empty;
            string newPath = tail.Length == 0
                ? PathUtil.Normalize(newRoot)
                : PathUtil.Normalize(newRoot + "\\" + tail);
            if (!string.Equals(newPath, item.Path, StringComparison.OrdinalIgnoreCase))
            {
                updates.Add((item, item.Path, newPath));
            }
        }

        int migrated = 0;
        foreach (var (item, oldPath, newPath) in updates)
        {
            if (byPath.TryGetValue(newPath, out var existing) && !ReferenceEquals(existing, item))
            {
                // Target already tagged: merge into it and drop this item.
                foreach (string tag in item.Tags)
                {
                    if (!existing.Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                    {
                        existing.Tags.Add(tag);
                    }
                }

                data.Items.Remove(item);
                LastTouched.Remove(oldPath);
                LastTouched[existing.Path] = ++_touchSequence;
            }
            else
            {
                byPath.Remove(oldPath);
                item.Path = newPath;
                byPath[newPath] = item;
                LastTouched.Remove(oldPath);
                LastTouched[newPath] = ++_touchSequence;
            }

            migrated++;
        }

        return migrated;
    }

    private static string TrimRoot(string? path)
    {
        string value = path ?? string.Empty;
        if (value.Length > 1 && value[^1] == '\\')
        {
            value = value[..^1];
        }

        return value;
    }

    private static string ParentOf(string path)
    {
        try
        {
            return Path.GetDirectoryName(path) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string? ResolvePath(VolumeIndex volume, long parentFrn, string? name)
    {
        if (parentFrn == 0 || string.IsNullOrEmpty(name))
        {
            return null;
        }

        if (!volume.TryGetIndex(parentFrn, out int parentIndex))
        {
            return null;
        }

        var nodes = volume.Nodes;
        if ((uint)parentIndex >= (uint)nodes.Count)
        {
            return null;
        }

        var parent = nodes[parentIndex];
        if (parent.Frn == 0 || !parent.IsDirectory)
        {
            return null;
        }

        string directory = volume.GetPath(parentIndex);
        if (directory.Length == 0)
        {
            return null;
        }

        string path = directory.EndsWith('\\') ? directory + name : directory + "\\" + name;
        return PathUtil.Normalize(path);
    }


    private sealed class TagFile
    {
        public List<TagDefinition> Tags { get; set; } = new();

        public List<TaggedItem> Items { get; set; } = new();
    }

    private static TagFile Data
    {
        get
        {
            if (_cache is not null)
            {
                return _cache;
            }

            try
            {
                if (File.Exists(FilePath))
                {
                    var loaded = JsonSerializer.Deserialize<TagFile>(
                        File.ReadAllText(FilePath, Encoding.UTF8), JsonOptions);
                    if (loaded is not null)
                    {
                        Sanitize(loaded);
                        _cache = loaded;
                        return _cache;
                    }
                }
            }
            catch
            {
                // Corrupt or unreadable file is treated as an empty store.
            }

            return _cache ??= new TagFile();
        }
    }

    private static void Sanitize(TagFile data)
    {
        data.Tags ??= new List<TagDefinition>();
        data.Items ??= new List<TaggedItem>();

        var seenTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanTags = new List<TagDefinition>(Math.Min(data.Tags.Count, MaxTags));
        foreach (var definition in data.Tags)
        {
            string name = NormalizeTag(definition?.Name);
            if (name.Length == 0 || !seenTags.Add(name))
            {
                continue;
            }

            cleanTags.Add(new TagDefinition { Name = name, Color = definition!.Color ?? string.Empty });
            if (cleanTags.Count >= MaxTags)
            {
                break;
            }
        }

        data.Tags = cleanTags;

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cleanItems = new List<TaggedItem>(Math.Min(data.Items.Count, MaxItems));
        foreach (var item in data.Items)
        {
            string path = NormalizePath(item?.Path);
            if (path.Length == 0 || !seenPaths.Add(path))
            {
                continue;
            }

            var tags = CleanTagList(item!.Tags);
            if (tags.Count == 0)
            {
                continue;
            }

            cleanItems.Add(new TaggedItem { Path = path, Tags = tags });
            if (cleanItems.Count >= MaxItems)
            {
                break;
            }
        }

        data.Items = cleanItems;
    }

    private static List<string> CleanTagList(IEnumerable<string>? tags)
    {
        var result = new List<string>();
        if (tags is null)
        {
            return result;
        }

        foreach (string raw in tags)
        {
            string tag = NormalizeTag(raw);
            if (tag.Length == 0 || result.Contains(tag, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            result.Add(tag);
            if (result.Count >= MaxTagsPerItem)
            {
                break;
            }
        }

        return result;
    }

    private static Dictionary<string, int> CountUsage(TagFile data)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in data.Items)
        {
            foreach (string tag in item.Tags)
            {
                counts[tag] = counts.TryGetValue(tag, out int count) ? count + 1 : 1;
            }
        }

        return counts;
    }

    private static TaggedItem? FindItem(TagFile data, string normalizedPath)
    {
        var index = EnsureItemIndex(data);
        return index.TryGetValue(normalizedPath, out var item) ? item : null;
    }

    /// <summary>Caller must hold Gate.</summary>
    private static Dictionary<string, TaggedItem> EnsureItemIndex(TagFile data)
    {
        if (_itemIndex is not null && _itemIndexRevision == _revision)
        {
            return _itemIndex;
        }

        var map = new Dictionary<string, TaggedItem>(data.Items.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in data.Items)
        {
            map.TryAdd(item.Path, item);
        }

        _itemIndex = map;
        _itemIndexRevision = _revision;
        return map;
    }

    /// <summary>O(1): called for every rendered row.</summary>
    public static string ColorOf(string tag)
    {
        if (string.IsNullOrEmpty(tag))
        {
            return string.Empty;
        }

        lock (Gate)
        {
            var map = EnsureColorIndex(Data);
            return map.TryGetValue(tag, out string? color) ? color : string.Empty;
        }
    }

    private static Dictionary<string, string> EnsureColorIndex(TagFile data)
    {
        if (_colorIndex is not null && _colorIndexRevision == _revision)
        {
            return _colorIndex;
        }

        var map = new Dictionary<string, string>(data.Tags.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var definition in data.Tags)
        {
            map[definition.Name] = definition.Color ?? string.Empty;
        }

        _colorIndex = map;
        _colorIndexRevision = _revision;
        return map;
    }

    private static void EvictItemsIfNeeded(TagFile data)
    {
        if (data.Items.Count <= MaxItems)
        {
            return;
        }

        int removeCount = Math.Max(1, data.Items.Count - MaxItems);
        var stale = data.Items
            .OrderBy(item => LastTouched.TryGetValue(item.Path, out long touched) ? touched : 0)
            .Take(removeCount)
            .ToList();

        foreach (var item in stale)
        {
            data.Items.Remove(item);
            LastTouched.Remove(item.Path);
        }
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return PathUtil.Normalize(path.Trim().Trim('"'));
    }

    private static string NormalizeTag(string? tag)
    {
        string value = (tag ?? string.Empty).Trim();
        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (value.Length > 64)
        {
            value = value[..64];
        }

        return value;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static void Persist(TagFile data)
    {
        // Any persist may change items or definitions, so indexes are invalidated first.
        _revision++;
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data, JsonOptions), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Log.Current.Warn(L10n.T("保存标签失败：", "Could not save tags: ") + ex.Message);
        }
    }
}
