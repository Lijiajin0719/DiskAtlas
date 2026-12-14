using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Numerics;

namespace DiskAtlas.Core;

/// <summary>Image candidate that keeps NodeIndex and volume letter so a deleted copy can be removed from the index.</summary>
public sealed class ImageCandidate
{
    public string Path = string.Empty;

    public char Letter;

    public int NodeIndex;

    public long Size;

    public long Modified;
}

/// <summary>A group of visually similar images.</summary>
public sealed class SimilarImageGroup
{
    public List<string> Items { get; } = new();

    /// <summary>Index of the representative in <see cref="Items"/>; 0 at grouping time.</summary>
    public int RepresentativeIndex;

    public ulong RepresentativeHash;

    /// <summary>Max Hamming distance to the representative.</summary>
    public int MaxDistance;

    /// <summary>maxDistance used for this grouping, shown in the UI as the threshold.</summary>
    public int DistanceThreshold;
}

/// <summary>
/// Perceptual near-duplicate detection: dHash from a 9x8 grayscale thumbnail, grouped by Hamming distance.
/// Read-only; at most <see cref="MaxImages"/> images per call, read failures are counted, never thrown.
/// </summary>
public static class ImageSimilarity
{
    public static readonly string[] SupportedExtensions =
    {
        "jpg", "jpeg", "png", "bmp", "gif", "webp", "tiff", "tif",
    };

    public const int MaxImages = 2000;

    private static int _lastFailureCount;
    private static readonly List<(string Path, string Reason)> LastFailureList = new();

    /// <summary>Read failures from the last <see cref="GroupSimilar"/> call.</summary>
    public static int LastFailureCount => _lastFailureCount;

    /// <summary>Details of the last read failures (a copy).</summary>
    public static List<(string Path, string Reason)> LastFailures()
    {
        lock (LastFailureList)
        {
            return new List<(string, string)>(LastFailureList);
        }
    }

    public static bool IsSupportedImage(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        string extension = VolumeIndex.ExtensionOf(path);
        return Array.IndexOf(SupportedExtensions, extension) >= 0;
    }

    /// <summary>dHash of one image; null on failure, never throws.</summary>
    public static ulong? Compute(string path, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var image = Image.FromFile(path);
            using var bitmap = new Bitmap(9, 8, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.InterpolationMode = InterpolationMode.Bilinear;
                graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                graphics.CompositingQuality = CompositingQuality.HighSpeed;
                graphics.DrawImage(image, new Rectangle(0, 0, 9, 8));
            }

            ulong hash = 0;
            int bit = 0;
            for (int y = 0; y < 8; y++)
            {
                int previous = Luminance(bitmap, 0, y);
                for (int x = 1; x < 9; x++)
                {
                    int current = Luminance(bitmap, x, y);
                    if (previous > current)
                    {
                        hash |= 1UL << bit;
                    }

                    previous = current;
                    bit++;
                }
            }

            return hash;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Groups images whose dHash distance to the group's first image is at most maxDistance.</summary>
    public static List<SimilarImageGroup> GroupSimilar(
        IReadOnlyList<string> paths,
        int maxDistance = 6,
        int maxImages = MaxImages,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        var result = new List<SimilarImageGroup>();
        _lastFailureCount = 0;
        lock (LastFailureList)
        {
            LastFailureList.Clear();
        }

        if (paths is null || paths.Count == 0)
        {
            return result;
        }

        int limit = maxImages <= 0 ? MaxImages : Math.Min(maxImages, MaxImages);
        maxDistance = Math.Clamp(maxDistance, 0, 64);

        var candidates = new List<string>(Math.Min(paths.Count, limit));
        foreach (string path in paths)
        {
            if (candidates.Count >= limit)
            {
                break;
            }

            if (IsSupportedImage(path))
            {
                candidates.Add(path);
            }
        }

        var hashes = new List<(string Path, ulong Hash)>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            ulong? hash = Compute(candidates[i], ct);
            if (hash is null)
            {
                _lastFailureCount++;
                lock (LastFailureList)
                {
                    LastFailureList.Add((candidates[i], L10n.T("读取图片失败（损坏/无权限/格式不支持）",
                        "Cannot read the image. The file may be damaged, inaccessible, or in an unsupported format.")));
                }
            }
            else
            {
                hashes.Add((candidates[i], hash.Value));
            }

            progress?.Report((double)(i + 1) / candidates.Count * 0.7);
        }

        var used = new bool[hashes.Count];
        for (int i = 0; i < hashes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (used[i])
            {
                continue;
            }

            used[i] = true;
            var group = new SimilarImageGroup { RepresentativeIndex = 0, RepresentativeHash = hashes[i].Hash };
            group.Items.Add(hashes[i].Path);

            if (maxDistance > 0)
            {
                for (int j = i + 1; j < hashes.Count; j++)
                {
                    if (used[j])
                    {
                        continue;
                    }

                    int distance = BitOperations.PopCount(hashes[i].Hash ^ hashes[j].Hash);
                    if (distance <= maxDistance)
                    {
                        used[j] = true;
                        group.Items.Add(hashes[j].Path);
                        group.MaxDistance = Math.Max(group.MaxDistance, distance);
                    }
                }
            }

            group.DistanceThreshold = maxDistance;

            if (group.Items.Count > 1)
            {
                result.Add(group);
            }

            progress?.Report(0.7 + (double)(i + 1) / hashes.Count * 0.3);
        }

        return result;
    }

    /// <summary>
    /// Collects image candidates from the index by extension and size; truncation is by full path order,
    /// which keeps photo folders together and makes the candidate set reproducible.
    /// </summary>
    public static List<ImageCandidate> CollectCandidates(IndexEngine index, long minSize, int limit,
        CancellationToken ct, out bool truncated)
    {
        truncated = false;
        var all = new List<ImageCandidate>();
        foreach (char letter in index.Letters)
        {
            ct.ThrowIfCancellationRequested();
            var volume = index.GetVolume(letter);
            if (volume is null)
            {
                continue;
            }

            var nodes = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(volume.Nodes);
            var names = volume.Names;
            var paths = volume.Paths;
            for (int i = 0; i < nodes.Length; i++)
            {
                ref var node = ref nodes[i];
                if (node.Frn == 0 || node.IsDirectory || node.Size < minSize)
                {
                    continue;
                }

                if (IsSupportedImage(names[i]))
                {
                    // Keep the volume letter and NodeIndex so a deleted copy can be removed from the index.
                    all.Add(new ImageCandidate
                    {
                        Path = paths[i],
                        Letter = letter,
                        NodeIndex = i,
                        Size = node.Size,
                        Modified = node.Modified,
                    });
                }
            }
        }

        // Sort by full path: same-folder photos stay adjacent and the candidate set is deterministic.
        all.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        if (all.Count > limit)
        {
            truncated = true;
            all = all.GetRange(0, Math.Max(1, limit));
        }

        return all;
    }

    private static int Luminance(Bitmap bitmap, int x, int y)
    {
        Color color = bitmap.GetPixel(x, y);
        return (color.R * 299 + color.G * 587 + color.B * 114) / 1000;
    }
}
