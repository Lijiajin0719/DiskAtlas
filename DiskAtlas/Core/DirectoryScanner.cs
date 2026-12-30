using System.IO.Enumeration;

namespace DiskAtlas.Core;

/// <summary>
/// Fallback indexer for non-NTFS volumes, volumes without a USN journal, or restricted mode.
/// FRNs are 64-bit FNV-1a hashes of the full path; <see cref="AddEntry"/> probes extra slots on collision.
/// </summary>
public sealed class DirectoryScanner
{
    private readonly char _letter;
    private readonly string _rootLabel;

    public DirectoryScanner(char letter, string rootLabel)
    {
        _letter = letter;
        _rootLabel = rootLabel;
    }

    public int DeniedDirectories { get; private set; }

    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        // Most folders hold a handful of entries; a 4 KB buffer avoids allocating 64 KB per folder.
        BufferSize = 4096,
    };

    private long _entries;
    private long _lastReport;
    private IProgress<ScanWork>? _work;

    public VolumeIndex Scan(
        IEnumerable<string> roots,
        HashSet<string> excludedDirs,
        IProgress<double>? progress,
        CancellationToken ct,
        IProgress<ScanWork>? work = null)
    {
        DeniedDirectories = 0;
        _entries = 0;
        _lastReport = 0;
        _work = work;
        var index = new VolumeIndex
        {
            Letter = _letter,
            Root = _rootLabel,
            Serial = 0,
            FileSystem = "SCAN",
            // 5 = every node carries full 32-bit attributes; see VolumeIndex.AttributeSchema.
            AttributeSchema = 5,
        };

        var rootList = roots.Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        int done = 0;
        foreach (var root in rootList)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            Walk(root, index, excludedDirs, ct);
            done++;
            progress?.Report(rootList.Count == 0 ? 100 : (double)done / rootList.Count * 100);
        }

        ct.ThrowIfCancellationRequested();
        index.LastFullBuildUtc = DateTime.UtcNow;
        index.LastSyncUtc = DateTime.UtcNow;
        progress?.Report(100);
        work?.Report(new ScanWork(_entries, 0));
        return index;
    }

    private readonly record struct Entry(string Path, FileAttributes Attributes, long Length, long Created, long Modified);

    private void Walk(string directory, VolumeIndex index, HashSet<string> excludedDirs, CancellationToken ct,
        Entry? metadata = null)
    {
        ct.ThrowIfCancellationRequested();
        directory=PathUtil.Normalize(directory);
        if (directory.Length==0) return;
        AddEntry(directory,true,index,metadata);
        try
        {
            var entries=new FileSystemEnumerable<Entry>(directory,static (ref FileSystemEntry e) =>
                new Entry(e.ToFullPath(),e.Attributes,e.Length,e.CreationTimeUtc.ToFileTime(),e.LastWriteTimeUtc.ToFileTime()),
                Options);
            foreach(var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                bool dir=(e.Attributes & FileAttributes.Directory)!=0;
                if(!dir || (e.Attributes & FileAttributes.ReparsePoint)!=0)
                {
                    AddEntry(e.Path,dir,index,e);
                    continue;
                }
                string name=Path.GetFileName(e.Path);
                if(name.Equals("System Volume Information",StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("$Recycle.Bin",StringComparison.OrdinalIgnoreCase) ||
                    excludedDirs.Contains(e.Path)) continue;
                Walk(e.Path,index,excludedDirs,ct,e);
            }
        }
        catch (UnauthorizedAccessException) { DeniedDirectories++; }
        catch (IOException) { DeniedDirectories++; }
    }

    private void AddEntry(string fullPath,bool isDirectory,VolumeIndex index,Entry? metadata)
    {
        if (_work is not null && (++_entries & 1023) == 0 && _entries != _lastReport)
        {
            _lastReport = _entries;
            _work.Report(new ScanWork(_entries, 0));
        }
        uint? attributes = (uint?)metadata?.Attributes;
        // FNV-1a over full paths can collide. On collision re-hash "path#probe" until a free slot;
        // probes depend on scan order, so the same file set and enumeration order reproduce them.
        long frn = HashPath(fullPath);
        for (int probe = 2; index.FrnToIndex.TryGetValue(frn, out int existing); probe++)
        {
            if (existing >= 0 && existing < index.Nodes.Count &&
                string.Equals(index.GetPath(existing), fullPath, StringComparison.OrdinalIgnoreCase))
            {
                return; // Same path again (overlapping roots): dedupe.
            }

            if (probe > 9)
            {
                return; // 8 occupied probes: pathological collision; give up rather than overwrite.
            }

            frn = HashPath(fullPath + "#" + probe);
        }

        var flags = isDirectory ? NodeFlags.IsDirectory : NodeFlags.None;
        var flags2 = NodeFlags2.None;
        // Without attributes (e.g. volume root) set only the directory bit; 0 must not clear flags.
        uint attrs = attributes ?? (isDirectory ? Native.Win32.FILE_ATTRIBUTE_DIRECTORY : 0u);
        if (attributes is not null || isDirectory)
        {
            NodeFlagMap.Apply(attrs, ref flags, ref flags2);
        }
        if (isDirectory)
        {
            flags |= NodeFlags.IsDirectory;
        }

        long size = -1;
        long created = 0;
        long modified = 0;
        try
        {
            if (metadata is Entry e)
            {
                created=e.Created;
                modified=e.Modified;
                if (!isDirectory) { size=e.Length; flags|=NodeFlags.SizeKnown; }
            }
            else if (isDirectory)
            {
                var info = new DirectoryInfo(fullPath);
                created = info.CreationTimeUtc.ToFileTime();
                modified = info.LastWriteTimeUtc.ToFileTime();
            }
            else
            {
                var info = new FileInfo(fullPath);
                size = info.Length;
                created = info.CreationTimeUtc.ToFileTime();
                modified = info.LastWriteTimeUtc.ToFileTime();
                flags |= NodeFlags.SizeKnown;
            }
        }
        catch (Exception)
        {
            // Keep the node with unknown size when metadata cannot be read.
        }

        int dirId;
        string name;
        if (isDirectory)
        {
            dirId = index.GetOrAddDirectory(fullPath);
            name = VolumeIndex.NameOf(fullPath);
        }
        else
        {
            int slash = fullPath.LastIndexOf('\\');
            string dir = slash >= 0 ? fullPath.Substring(0, slash) : index.Root;
            dirId = index.GetOrAddDirectory(dir);
            name = slash >= 0 ? fullPath.Substring(slash + 1) : fullPath;
        }

        var node = new FileNode
        {
            Frn = frn,
            ParentFrn = 0,
            Created = created,
            Modified = modified,
            Size = size,
            DirId = dirId,
            VolumeIndex = (byte)_letter,
            Flags = flags,
            Flags2 = flags2,
        };

        index.FrnToIndex[frn] = index.Nodes.Count;
        index.Nodes.Add(node);
        index.Names.Add(name);
    }

    public static long HashPath(string path)
    {
        ulong hash = 1469598103934665603UL;
        foreach (char raw in path)
        {
            // Lowercase per character: a whole-path ToLowerInvariant copy allocated on every entry.
            char c = raw < 128 ? (raw is >= 'A' and <= 'Z' ? (char)(raw + 32) : raw) : char.ToLowerInvariant(raw);
            hash ^= c;
            hash *= 1099511628211UL;
        }
        return unchecked((long)hash);
    }
}
