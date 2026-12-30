namespace DiskAtlas.Core;

internal static class FilenameIndexMaintenance
{
    [ThreadStatic] private static HashSet<VolumeIndex>? _replayVolumes;
    [ThreadStatic] private static DirectoryChanges? _changes;
    [ThreadStatic] private static Dictionary<VolumeIndex, DirectoryChanges>? _replayDirectories;

    private sealed class DirectoryChanges
    {
        internal readonly VolumeIndex Volume;
        internal readonly DirectoryTable Directories;
        internal int Revision;
        internal readonly SortedSet<(string Path, int Id)> Paths = new(Comparer<(string Path, int Id)>.Create((a, b) =>
        {
            int order = StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
            return order != 0 ? order : a.Id.CompareTo(b.Id);
        }));

        internal DirectoryChanges(VolumeIndex volume)
        {
            Volume = volume;
            Directories = volume.Directories;
            Revision = volume.Revision;
            // Expand once; every rename in this batch shares these full-path strings.
            if (Directories.Count != 0) Directories[0] = Directories[0];
            for (int i = 0; i < Directories.Count; i++) Paths.Add((Directories[i], i));
        }

        internal bool Matches(VolumeIndex volume) => ReferenceEquals(Volume, volume) &&
            Revision == volume.Revision && ReferenceEquals(Directories, volume.Directories) && Paths.Count == Directories.Count;
    }

    private static DirectoryChanges? CurrentChanges(VolumeIndex volume)
    {
        if (_changes is { } active && active.Matches(volume)) return active;
        if (_replayDirectories != null && _replayDirectories.TryGetValue(volume, out var replay) &&
            ReferenceEquals(replay.Directories, volume.Directories) && replay.Paths.Count == volume.Directories.Count)
        {
            replay.Revision = volume.Revision;
            return _changes = replay;
        }
        return null;
    }

    internal static bool TryGetDirectory(VolumeIndex volume, string path, out int id)
    {
        id = -1;
        if (CurrentChanges(volume) is not { } changes) return false;
        if (string.IsNullOrEmpty(path)) path = volume.Root;
        using var found = changes.Paths.GetViewBetween((path, int.MinValue), (path, int.MaxValue)).Reverse().GetEnumerator();
        if (found.MoveNext()) id = found.Current.Id;
        else
        {
            id = volume.Directories.Count;
            volume.Directories.Add(path);
            changes.Paths.Add((path, id));
        }
        return true;
    }

    internal static void MoveSubtree(VolumeIndex volume, int id, string next)
    {
        var directories = volume.Directories;
        string old = directories[id];
        if (old.Length == 0 || old == next) return;
        var changes = CurrentChanges(volume);
        if (changes == null)
        {
            _changes = changes = new DirectoryChanges(volume);
            if (_replayDirectories != null) _replayDirectories[volume] = changes;
        }
        string prefix = old + "\\";
        var descendants = changes.Paths.GetViewBetween((prefix, int.MinValue), (old + "]", int.MinValue))
            .Where(entry => entry.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToArray();
        Replace(id, old, next);
        foreach (var entry in descendants) Replace(entry.Id, entry.Path, next + entry.Path[old.Length..]);
        volume.InvalidateDirectories();

        void Replace(int row, string before, string after)
        {
            changes.Paths.Remove((before, row));
            directories[row] = after;
            changes.Paths.Add((after, row));
        }
    }

    internal static void FinishBatch(IndexEngine index, char letter)
    {
        _changes = null;
        var volume = index.GetVolume(letter);
        if (volume == null) return;
        if (_replayVolumes != null) _replayVolumes.Add(volume);
        else Pack(volume);
    }

    internal static bool ReplayChanges(IndexEngine index, string path, Func<IndexEngine, string, bool> replay)
    {
        if (_replayVolumes != null) return replay(index, path);
        _replayVolumes = new();
        _replayDirectories = new();
        try { return replay(index, path); }
        finally
        {
            var volumes = _replayVolumes;
            _replayVolumes = null;
            _replayDirectories = null;
            _changes = null;
            foreach (var volume in volumes) Pack(volume);
        }
    }

    private static void Pack(VolumeIndex volume)
    {
        lock (volume.MutationGate)
        lock (volume) volume.PackDirectories();
    }
}
