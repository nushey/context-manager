namespace ContextManager.Analysis.Graph;

internal sealed class GraphFreshnessWatcher : IDisposable
{
    private const int BufferSizeBytes = 65_536;

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly List<FileSystemWatcher> _watchers;
    private int _dirty;
    private int _scanning;
    private int _disposed;
    private string? _revision;

    private GraphFreshnessWatcher(List<FileSystemWatcher> watchers, string rootsSignature, bool isActive)
    {
        _watchers = watchers;
        RootsSignature = rootsSignature;
        IsActive = isActive;
        _dirty = isActive ? 0 : 1;
    }

    public bool IsActive { get; }
    public string RootsSignature { get; }
    public string? Revision => Volatile.Read(ref _revision);
    public bool IsDirty => !IsActive || Volatile.Read(ref _dirty) != 0;

    public bool IsCleanFor(string? revision) =>
        IsActive &&
        Volatile.Read(ref _scanning) == 0 &&
        Volatile.Read(ref _dirty) == 0 &&
        revision is not null &&
        string.Equals(Volatile.Read(ref _revision), revision, StringComparison.Ordinal);

    public void BeginScan()
    {
        Volatile.Write(ref _scanning, 1);
        if (IsActive)
            Interlocked.Exchange(ref _dirty, 0);
    }

    public void CompleteScan(string? revision, bool forceDirty = false)
    {
        if (forceDirty || !IsActive)
            Interlocked.Exchange(ref _dirty, 1);

        Volatile.Write(ref _revision, revision);
        Volatile.Write(ref _scanning, 0);
    }

    public void AbortScan()
    {
        Interlocked.Exchange(ref _dirty, 1);
        Volatile.Write(ref _scanning, 0);
    }

    public void MarkDirty() => Interlocked.Exchange(ref _dirty, 1);

    public static GraphFreshnessWatcher CreateForBaseline(
        GraphBaseline baseline,
        Func<string, bool, FileSystemWatcher>? watcherFactory = null)
    {
        var (recursiveRoots, externalFileDirs, ancestorDirs, signature) = ComputeWatchRoots(baseline);
        return Create(recursiveRoots, externalFileDirs, ancestorDirs, signature, watcherFactory);
    }

    public static GraphFreshnessWatcher CreateForSolutionDirectory(
        string solutionPath,
        Func<string, bool, FileSystemWatcher>? watcherFactory = null)
    {
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(solutionPath));
        var recursiveRoots = !string.IsNullOrEmpty(solutionDir) && Directory.Exists(solutionDir)
            ? new List<string> { TrimDirectorySeparator(solutionDir) }
            : new List<string>();
        var signature = BuildSignature(recursiveRoots, [], []);
        return Create(recursiveRoots, [], [], signature, watcherFactory);
    }

    public static string ComputeRootsSignature(GraphBaseline baseline) =>
        ComputeWatchRoots(baseline).Signature;

    internal static bool IsContextManagerPath(string? fullPath)
    {
        if (string.IsNullOrEmpty(fullPath))
            return false;

        var normalized = fullPath.Replace('\\', '/');
        return normalized.Contains("/.context-manager/", StringComparison.OrdinalIgnoreCase) ||
               normalized.EndsWith("/.context-manager", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAncestorConfigFile(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return false;

        var fileName = Path.GetFileName(name.AsSpan());
        return fileName.Equals(".editorconfig", PathComparison) ||
               fileName.EndsWith(".globalconfig", PathComparison) ||
               fileName.EndsWith(".props", PathComparison) ||
               fileName.EndsWith(".targets", PathComparison) ||
               fileName.Equals("global.json", PathComparison);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var watcher in _watchers)
        {
            try
            {
                watcher.EnableRaisingEvents = false;
            }
            catch
            {
            }

            watcher.Dispose();
        }

        _watchers.Clear();
    }

    private static GraphFreshnessWatcher Create(
        IReadOnlyList<string> recursiveRoots,
        IReadOnlyList<string> externalFileDirs,
        IReadOnlyList<string> ancestorDirs,
        string signature,
        Func<string, bool, FileSystemWatcher>? watcherFactory)
    {
        if (recursiveRoots.Count == 0 && externalFileDirs.Count == 0 && ancestorDirs.Count == 0)
            return new GraphFreshnessWatcher([], signature, isActive: false);

        var watchers = new List<FileSystemWatcher>(recursiveRoots.Count + externalFileDirs.Count + ancestorDirs.Count);
        var instance = new GraphFreshnessWatcher(watchers, signature, isActive: true);

        try
        {
            foreach (var root in recursiveRoots)
                watchers.Add(instance.Attach(root, includeSubdirectories: true, ancestorConfigOnly: false, watcherFactory));

            foreach (var dir in externalFileDirs)
                watchers.Add(instance.Attach(dir, includeSubdirectories: false, ancestorConfigOnly: false, watcherFactory));

            foreach (var dir in ancestorDirs)
                watchers.Add(instance.Attach(dir, includeSubdirectories: false, ancestorConfigOnly: true, watcherFactory));

            return instance;
        }
        catch
        {
            instance.Dispose();
            return new GraphFreshnessWatcher([], signature, isActive: false);
        }
    }

    private FileSystemWatcher Attach(
        string directory,
        bool includeSubdirectories,
        bool ancestorConfigOnly,
        Func<string, bool, FileSystemWatcher>? watcherFactory)
    {
        var watcher = watcherFactory is not null
            ? watcherFactory(directory, includeSubdirectories)
            : new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = includeSubdirectories,
                InternalBufferSize = BufferSizeBytes,
                NotifyFilter = NotifyFilters.FileName |
                               NotifyFilters.DirectoryName |
                               NotifyFilters.LastWrite |
                               NotifyFilters.Size |
                               NotifyFilters.CreationTime
            };

        if (ancestorConfigOnly)
        {
            watcher.Changed += OnAncestorEvent;
            watcher.Created += OnAncestorEvent;
            watcher.Deleted += OnAncestorEvent;
            watcher.Renamed += OnAncestorRenamed;
        }
        else
        {
            watcher.Changed += OnEvent;
            watcher.Created += OnEvent;
            watcher.Deleted += OnEvent;
            watcher.Renamed += OnRenamed;
        }

        watcher.Error += OnError;
        watcher.EnableRaisingEvents = true;
        return watcher;
    }

    private void OnEvent(object sender, FileSystemEventArgs e)
    {
        if (IsContextManagerPath(e.FullPath))
            return;

        if (e.ChangeType == WatcherChangeTypes.Changed && Directory.Exists(e.FullPath))
            return;

        MarkDirty();
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        if (!IsContextManagerPath(e.FullPath) || !IsContextManagerPath(e.OldFullPath))
            MarkDirty();
    }

    private void OnAncestorEvent(object sender, FileSystemEventArgs e)
    {
        if (!IsContextManagerPath(e.FullPath) && IsAncestorConfigFile(e.Name))
            MarkDirty();
    }

    private void OnAncestorRenamed(object sender, RenamedEventArgs e)
    {
        if ((!IsContextManagerPath(e.FullPath) && IsAncestorConfigFile(e.Name)) ||
            (!IsContextManagerPath(e.OldFullPath) && IsAncestorConfigFile(e.OldName)))
            MarkDirty();
    }

    private void OnError(object sender, ErrorEventArgs e) => MarkDirty();

    private static (
        IReadOnlyList<string> RecursiveRoots,
        IReadOnlyList<string> ExternalFileDirs,
        IReadOnlyList<string> AncestorDirs,
        string Signature) ComputeWatchRoots(GraphBaseline baseline)
    {
        var rawRecursive = new List<string>();
        var solutionDir = Path.GetDirectoryName(Path.GetFullPath(baseline.SolutionPath));
        if (!string.IsNullOrEmpty(solutionDir))
            rawRecursive.Add(solutionDir);

        foreach (var project in baseline.Projects)
        {
            var projectDir = Path.GetDirectoryName(Path.GetFullPath(project.FilePath));
            if (!string.IsNullOrEmpty(projectDir))
                rawRecursive.Add(projectDir);
        }

        if (baseline.SourceRoots is not null)
            rawRecursive.AddRange(baseline.SourceRoots);

        var recursiveRoots = GraphWorkspaceSession.CollapseNestedDirectories(rawRecursive);

        var externalFileDirSet = new HashSet<string>(PathComparer);
        void AddIfExternal(string? filePath)
        {
            if (string.IsNullOrEmpty(filePath))
                return;

            var dir = Path.GetDirectoryName(Path.GetFullPath(filePath));
            if (string.IsNullOrEmpty(dir))
                return;

            dir = TrimDirectorySeparator(dir);
            if (!Directory.Exists(dir) || IsCoveredByRecursive(dir, recursiveRoots))
                return;

            externalFileDirSet.Add(dir);
        }

        foreach (var input in baseline.Inputs)
            AddIfExternal(input.Path);

        foreach (var project in baseline.Projects)
        {
            foreach (var doc in project.Documents)
                AddIfExternal(doc.Path);

            foreach (var additional in project.AdditionalFiles)
                AddIfExternal(additional.Path);
        }

        var ancestorDirSet = new HashSet<string>(PathComparer);
        void AddAncestors(string? startDirectory)
        {
            for (var dir = startDirectory; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
            {
                var normalized = TrimDirectorySeparator(dir);
                if (!Directory.Exists(normalized) ||
                    IsCoveredByRecursive(normalized, recursiveRoots) ||
                    externalFileDirSet.Contains(normalized))
                    continue;

                ancestorDirSet.Add(normalized);
            }
        }

        AddAncestors(solutionDir);
        foreach (var project in baseline.Projects)
        {
            AddAncestors(Path.GetDirectoryName(Path.GetFullPath(project.FilePath)));
            foreach (var doc in project.Documents)
                AddAncestors(Path.GetDirectoryName(Path.GetFullPath(doc.Path)));
        }

        var externalFileDirs = externalFileDirSet.Order(PathComparer).ToList();
        var ancestorDirs = ancestorDirSet.Order(PathComparer).ToList();
        var signature = BuildSignature(recursiveRoots, externalFileDirs, ancestorDirs);
        return (recursiveRoots, externalFileDirs, ancestorDirs, signature);
    }

    private static bool IsCoveredByRecursive(string directory, IReadOnlyList<string> recursiveRoots)
    {
        foreach (var root in recursiveRoots)
            if (GraphWorkspaceSession.IsSameOrSubdirectory(directory, root))
                return true;

        return false;
    }

    private static string TrimDirectorySeparator(string directory)
    {
        var root = Path.GetPathRoot(directory);
        if (string.Equals(directory, root, PathComparison))
            return directory;

        return directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string BuildSignature(
        IReadOnlyList<string> recursiveRoots,
        IReadOnlyList<string> externalFileDirs,
        IReadOnlyList<string> ancestorDirs) =>
        $"R:{string.Join("|", recursiveRoots)}\nE:{string.Join("|", externalFileDirs)}\nA:{string.Join("|", ancestorDirs)}";
}
