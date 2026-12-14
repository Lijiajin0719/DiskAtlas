namespace DiskAtlas.Core.Search;

/// <summary>
/// Builds a <see cref="SearchHit"/> from a real path so DetailPreviewPanel also works on pages whose rows are not hits.
/// One FileInfo/DirectoryInfo probe per call; null when the file no longer exists.
/// </summary>
public static class SearchHitFactory
{
    public static SearchHit? FromPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            bool directory = Directory.Exists(path);
            if (!directory && !File.Exists(path))
            {
                return null;
            }

            var attributes = File.GetAttributes(path);
            NodeFlags flags = 0;
            NodeFlags2 flags2 = 0;
            NodeFlagMap.Apply((uint)attributes, ref flags, ref flags2);

            long size = -1;
            long created = 0;
            long modified = 0;
            if (directory)
            {
                var info = new DirectoryInfo(path);
                created = info.CreationTimeUtc.ToFileTimeUtc();
                modified = info.LastWriteTimeUtc.ToFileTimeUtc();
            }
            else
            {
                var info = new FileInfo(path);
                size = info.Length;
                created = info.CreationTimeUtc.ToFileTimeUtc();
                modified = info.LastWriteTimeUtc.ToFileTimeUtc();
                flags |= NodeFlags.SizeKnown;
            }

            string normalized = path.TrimEnd('\\', '/');
            int colon = normalized.IndexOf(':');
            char letter = colon > 0 ? char.ToUpperInvariant(normalized[colon - 1]) : 'C';
            if (!char.IsLetter(letter))
            {
                letter = 'C';
            }

            // NodeIndex must stay >= 0: the panel treats < 0 as an asof history row with unknown data.
            return new SearchHit
            {
                Letter = letter,
                NodeIndex = 0,
                Path = path,
                Name = Path.GetFileName(normalized),
                Node = new FileNode
                {
                    Frn = 0,
                    ParentFrn = 0,
                    Created = created,
                    Modified = modified,
                    Size = size,
                    DirId = -1,
                    Flags = flags,
                    Flags2 = flags2,
                },
            };
        }
        catch
        {
            return null;
        }
    }
}
