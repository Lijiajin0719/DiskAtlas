using DiskAtlas.Core.Search;

namespace DiskAtlas.Core.Insights;

/// <summary>A build output directory inside a project that can be reclaimed.</summary>
public sealed class BuildArtifactDir
{
    public string Path = string.Empty;

    public string Label = string.Empty;

    public long Bytes;

    public int Items;

    public int NodeIndex = -1;

    public char Letter;

    /// <summary>Node snapshot for building a SearchHit.</summary>
    public FileNode Node;
}

public sealed class ProjectInfo
{
    public string RootPath = string.Empty;

    public string Name = string.Empty;

    public string Kind = string.Empty;

    public long TotalBytes;

    public long TotalItems;

    public long BuildArtifactBytes;

    public long BuildArtifactItems;

    public DateTime LastActivityLocal = DateTime.MinValue;

    public int RootNodeIndex = -1;

    public char Letter;

    public FileNode RootNode;

    public List<BuildArtifactDir> BuildDirs { get; } = new();

    /// <summary>Build dirs sorted by size, largest first.</summary>
    public IReadOnlyList<BuildArtifactDir> CleanupCandidates =>
        BuildDirs.OrderByDescending(dir => dir.Bytes).ThenBy(dir => dir.Path, StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>
/// Finds project roots by marker files/dirs and aggregates size, build output and last activity.
/// Only outermost roots are kept, so monorepo subprojects are not double counted.
/// </summary>
public static class ProjectLens
{
    public const int MaxProjects = 5000;

    /// <summary>A marker directory's parent is treated as a project root.</summary>
    public static readonly string[] MarkerDirectories = { ".git", ".svn", ".hg" };

    /// <summary>A marker file's directory is treated as a project root.</summary>
    public static readonly string[] MarkerFiles =
    {
        "package.json", "pom.xml", "build.gradle", "build.gradle.kts", "Cargo.toml", "go.mod",
        "pyproject.toml", "requirements.txt", "CMakeLists.txt", "Makefile",
    };

    public static readonly string[] BuildArtifactNames =
    {
        "node_modules", "obj", "bin", "dist", "target", ".gradle", ".next", "__pycache__",
        ".venv", ".idea", "build", "out", "coverage", ".nuxt", ".parcel-cache", ".turbo", ".vs",
    };

    public static bool LastScanTruncated { get; private set; }

    public static List<ProjectInfo> Scan(
        IndexEngine engine,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        LastScanTruncated = false;
        var projects = new List<ProjectInfo>();
        int totalVolumes = Math.Max(1, engine.Letters.Count);
        int processed = 0;

        foreach (char letter in engine.Letters)
        {
            ct.ThrowIfCancellationRequested();
            var volume = engine.GetVolume(letter);
            if (volume is not null && volume.Count > 0)
            {
                ScanVolume(volume, letter, projects, ct);
            }

            processed++;
            progress?.Report((double)processed / totalVolumes);
        }

        projects.Sort((a, b) =>
        {
            int byBytes = b.TotalBytes.CompareTo(a.TotalBytes);
            return byBytes != 0 ? byBytes : string.Compare(a.RootPath, b.RootPath, StringComparison.OrdinalIgnoreCase);
        });
        progress?.Report(1);
        return projects;
    }

    public static List<BuildArtifactDir> CleanupCandidates(ProjectInfo project) =>
        project?.CleanupCandidates.ToList() ?? new List<BuildArtifactDir>();

    /// <summary>Build dirs as SearchHits for BatchOperation; invalid node indices are skipped.</summary>
    public static List<SearchHit> ToDeleteHits(ProjectInfo project, IEnumerable<BuildArtifactDir>? dirs = null)
    {
        var hits = new List<SearchHit>();
        if (project is null)
        {
            return hits;
        }

        foreach (var dir in dirs ?? project.CleanupCandidates)
        {
            if (dir.NodeIndex < 0 || dir.Node.Frn == 0)
            {
                continue;
            }

            hits.Add(new SearchHit
            {
                Letter = dir.Letter,
                NodeIndex = dir.NodeIndex,
                Path = dir.Path,
                Name = VolumeIndex.NameOf(dir.Path),
                Node = dir.Node,
            });
        }

        return hits;
    }


    private static void ScanVolume(VolumeIndex volume, char letter, List<ProjectInfo> projects, CancellationToken ct)
    {
        var nodes = volume.Nodes;
        var directories = volume.Directories;
        if (nodes.Count == 0 || directories.Count == 0)
        {
            return;
        }

        // Keys are pooled directory strings; no copies.
        var dirIdByPath = new Dictionary<string, int>(directories.Count, StringComparer.OrdinalIgnoreCase);
        for (int id = 1; id < directories.Count; id++)
        {
            string path = directories[id];
            if (path.Length > 0)
            {
                dirIdByPath[path] = id;
            }
        }

        var candidateRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < nodes.Count; i++)
        {
            if ((i & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var node = nodes[i];
            if (node.Frn == 0)
            {
                continue;
            }

            string name = volume.GetName(i);
            if (node.IsDirectory)
            {
                if (IsMarkerDirectory(name))
                {
                    string parent = ParentOf(volume.GetPath(i));
                    if (parent.Length > 3)
                    {
                        candidateRoots.Add(parent);
                    }
                }
            }
            else if (IsMarkerFile(name))
            {
                string directory = volume.GetDirectory(i);
                if (directory.Length > 3)
                {
                    candidateRoots.Add(directory);
                }
            }
        }

        if (candidateRoots.Count == 0)
        {
            return;
        }

        // Keep outermost roots only, then assign project ids.
        var keptRoots = new List<string>();
        foreach (string candidate in candidateRoots.OrderBy(path => path.Length))
        {
            if (keptRoots.Any(root => IsSameOrInside(candidate, root)))
            {
                continue;
            }

            if (projects.Count >= MaxProjects)
            {
                LastScanTruncated = true;
                break;
            }

            keptRoots.Add(candidate);
        }

        if (keptRoots.Count == 0)
        {
            return;
        }

        var projectIndexByRoot = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var kindSets = new Dictionary<int, HashSet<string>>();
        var projectRoots = new List<(int ProjectId, string Root)>();
        foreach (string root in keptRoots)
        {
            int projectId = projects.Count;
            projects.Add(new ProjectInfo
            {
                RootPath = root,
                Name = VolumeIndex.NameOf(root),
                Letter = letter,
            });
            projectIndexByRoot[root] = projectId;
            kindSets[projectId] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            projectRoots.Add((projectId, root));
        }

        int dirCount = directories.Count;
        var dirProject = new int[dirCount];
        var dirArtifact = new int[dirCount];
        var dirParent = new int[dirCount];
        for (int id = 0; id < dirCount; id++)
        {
            dirProject[id] = -2;
            dirArtifact[id] = -2;
            dirParent[id] = -2;
        }

        foreach (var (projectId, root) in projectRoots)
        {
            if (dirIdByPath.TryGetValue(root, out int rootId))
            {
                dirProject[rootId] = projectId;
                dirParent[rootId] = -1;
            }
        }

        int ResolveParent(int dirId)
        {
            if ((uint)dirId >= (uint)dirCount)
            {
                return -1;
            }

            if (dirParent[dirId] != -2)
            {
                return dirParent[dirId];
            }

            string path = directories[dirId];
            int slash = path.LastIndexOf('\\');
            int parentId = -1;
            if (slash > 2)
            {
                string parentPath = path[..slash];
                if (dirIdByPath.TryGetValue(parentPath, out int found))
                {
                    parentId = found;
                }
            }

            dirParent[dirId] = parentId;
            return parentId;
        }

        int ResolveProject(int dirId)
        {
            if ((uint)dirId >= (uint)dirCount)
            {
                return -1;
            }

            if (dirProject[dirId] != -2)
            {
                return dirProject[dirId];
            }

            int parent = ResolveParent(dirId);
            int project = parent < 0 ? -1 : ResolveProject(parent);
            dirProject[dirId] = project;
            return project;
        }

        int ResolveArtifact(int dirId)
        {
            if ((uint)dirId >= (uint)dirCount)
            {
                return -1;
            }

            if (dirArtifact[dirId] != -2)
            {
                return dirArtifact[dirId];
            }

            if (ResolveProject(dirId) < 0)
            {
                dirArtifact[dirId] = -1;
                return -1;
            }

            int parent = ResolveParent(dirId);
            int parentArtifact = parent >= 0 ? ResolveArtifact(parent) : -1;
            int artifactRoot = IsArtifactName(directories[dirId]) && parentArtifact < 0
                ? dirId
                : parentArtifact;
            dirArtifact[dirId] = artifactRoot;
            return artifactRoot;
        }

        var artifactsByRootId = new Dictionary<int, BuildArtifactDir>();
        var rootPaths = new Dictionary<string, int>(projectIndexByRoot, StringComparer.OrdinalIgnoreCase);

        // Accumulate size, activity, build output, kind markers and root node.
        for (int i = 0; i < nodes.Count; i++)
        {
            if ((i & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var node = nodes[i];
            if (node.Frn == 0 || node.DirId < 0 || node.DirId >= dirCount)
            {
                continue;
            }

            int projectId = ResolveProject(node.DirId);
            if (projectId < 0 || projectId >= projects.Count)
            {
                continue;
            }

            var project = projects[projectId];
            string name = volume.GetName(i);

            // A directory node's GetPath is its own full path.
            if (node.IsDirectory)
            {
                string ownPath = volume.GetPath(i);
                if (projectIndexByRoot.TryGetValue(ownPath, out int rootProject) && rootProject == projectId)
                {
                    project.RootNodeIndex = i;
                    project.RootNode = node;
                }
            }

            project.TotalItems++;
            long size = 0;
            if (!node.IsDirectory)
            {
                size = Math.Max(0, node.Size);
                project.TotalBytes += size;
            }

            if (node.Modified != 0)
            {
                DateTime modified = node.ModifiedUtc.ToLocalTime();
                if (modified > project.LastActivityLocal)
                {
                    project.LastActivityLocal = modified;
                }
            }

            int artifactRoot = ResolveArtifact(node.DirId);
            if (artifactRoot >= 0)
            {
                if (!artifactsByRootId.TryGetValue(artifactRoot, out var artifact))
                {
                    string artifactPath = directories[artifactRoot];
                    artifact = new BuildArtifactDir
                    {
                        Path = artifactPath,
                        Label = VolumeIndex.NameOf(artifactPath),
                        Letter = letter,
                    };
                    artifactsByRootId[artifactRoot] = artifact;
                    projects[projectId].BuildDirs.Add(artifact);
                }

                if (node.IsDirectory)
                {
                    if (artifactRoot == node.DirId)
                    {
                        artifact.NodeIndex = i;
                        artifact.Node = node;
                    }
                }
                else
                {
                    artifact.Items++;
                    artifact.Bytes += size;
                    project.BuildArtifactItems++;
                    project.BuildArtifactBytes += size;
                }
            }

            var kinds = kindSets[projectId];
            if (node.IsDirectory)
            {
                if (IsMarkerDirectory(name))
                {
                    int parentId = ResolveParent(node.DirId);
                    int ownerProject = parentId >= 0 ? ResolveProject(parentId) : -1;
                    if (ownerProject >= 0 && ownerProject < projects.Count)
                    {
                        AddKind(kinds, name);
                    }
                }
            }
            else if (IsMarkerFile(name))
            {
                AddKind(kinds, name);
            }
        }

        foreach (var (projectId, _) in projectRoots)
        {
            var project = projects[projectId];
            project.Kind = FormatKinds(kindSets[projectId]);
            if (project.Kind.Length == 0)
            {
                project.Kind = L10n.T("项目", "Project");
            }
        }
    }


    private static bool IsMarkerDirectory(string name) =>
        MarkerDirectories.Contains(name, StringComparer.OrdinalIgnoreCase);

    private static bool IsMarkerFile(string name)
    {
        if (MarkerFiles.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsArtifactName(string directoryPath) =>
        BuildArtifactNames.Contains(VolumeIndex.NameOf(directoryPath), StringComparer.OrdinalIgnoreCase);

    private static void AddKind(HashSet<string> kinds, string marker)
    {
        switch (marker.ToLowerInvariant())
        {
            case ".git": kinds.Add("Git"); break;
            case ".svn": kinds.Add("SVN"); break;
            case ".hg": kinds.Add("Mercurial"); break;
            case "package.json": kinds.Add("Node"); break;
            case "pom.xml": kinds.Add("Maven"); break;
            case "build.gradle":
            case "build.gradle.kts": kinds.Add("Gradle"); break;
            case "cargo.toml": kinds.Add("Rust"); break;
            case "go.mod": kinds.Add("Go"); break;
            case "pyproject.toml":
            case "requirements.txt": kinds.Add("Python"); break;
            case "cmakelists.txt": kinds.Add("CMake"); break;
            case "makefile": kinds.Add("Make"); break;
            default:
                if (marker.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) ||
                    marker.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    kinds.Add("Visual Studio");
                }
                break;
        }
    }

    private static string FormatKinds(HashSet<string> kinds)
    {
        string[] priority = { "Git", "SVN", "Mercurial", "Visual Studio", "Node", "Maven", "Gradle", "Rust", "Go", "Python", "CMake", "Make" };
        var ordered = priority.Where(kinds.Contains).ToList();
        ordered.AddRange(kinds.Where(kind => !priority.Contains(kind)).OrderBy(kind => kind, StringComparer.OrdinalIgnoreCase));
        return string.Join("/", ordered);
    }

    private static string ParentOf(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return string.Empty;
        }

        int slash = path.LastIndexOf('\\');
        return slash <= 2 ? string.Empty : path[..slash];
    }

    private static bool IsSameOrInside(string path, string root)
    {
        if (string.Equals(path, root, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return path.Length > root.Length &&
               path[root.Length] == '\\' &&
               path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }
}
