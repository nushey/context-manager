using System.IO.Enumeration;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.MSBuild;
using Microsoft.CodeAnalysis.Text;

namespace ContextManager.Analysis.Graph;

public sealed class GraphWorkspaceSession : IDisposable
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly MSBuildWorkspace _workspace;

    private GraphWorkspaceSession(
        MSBuildWorkspace workspace,
        string solutionPath,
        Solution solution,
        bool hasWorkspaceFailures,
        IReadOnlyList<GraphTrackedFile> inputs,
        IReadOnlyList<string> candidateFiles,
        IReadOnlyList<string> sourceRoots,
        DateTime evaluationStartedUtc)
    {
        _workspace = workspace;
        SolutionPath = solutionPath;
        Solution = solution;
        HasWorkspaceFailures = hasWorkspaceFailures;
        Inputs = inputs;
        CandidateFiles = candidateFiles;
        SourceRoots = sourceRoots;
        EvaluationStartedUtc = evaluationStartedUtc;
    }

    public string SolutionPath { get; }
    public Solution Solution { get; private set; }
    public bool HasWorkspaceFailures { get; }
    public IReadOnlyList<GraphTrackedFile> Inputs { get; }
    public IReadOnlyList<string> CandidateFiles { get; }
    public IReadOnlyList<string> SourceRoots { get; }
    public string? Revision { get; private set; }
    internal DateTime EvaluationStartedUtc { get; }

    public static Task<GraphWorkspaceSession> OpenAsync(string solutionPath, CancellationToken ct) =>
        OpenAsync(solutionPath, beforeDiskScan: null, ct);

    internal static async Task<GraphWorkspaceSession> OpenAsync(
        string solutionPath,
        Action? beforeDiskScan,
        CancellationToken ct)
    {
        var evaluationStartedUtc = DateTime.UtcNow;
        var workspace = MSBuildWorkspace.Create();
        try
        {
            var hasWorkspaceFailures = 0;
            workspace.RegisterWorkspaceFailedHandler(args =>
            {
                if (args.Diagnostic.Kind == WorkspaceDiagnosticKind.Failure)
                    Interlocked.Exchange(ref hasWorkspaceFailures, 1);
            });

            var solution = await workspace.OpenSolutionAsync(solutionPath, cancellationToken: ct);
            var projectFiles = solution.Projects.Select(p => p.FilePath).OfType<string>().Distinct().ToList();
            var (imports, sourceRoots) = GraphEvaluationInputs.Collect(projectFiles);
            beforeDiskScan?.Invoke();
            var configs = new Dictionary<string, GraphTrackedFile>(StringComparer.Ordinal);
            foreach (var document in solution.Projects.SelectMany(p => p.AnalyzerConfigDocuments))
            {
                var config = await TrackAsync(document, null, evaluationStartedUtc, ct);
                configs.TryAdd(config.Path, config);
            }

            var sourceFiles = solution.Projects.SelectMany(p => p.Documents).Select(d => d.FilePath).OfType<string>().ToList();
            var inputs = ScanInputs(solutionPath, projectFiles, imports.Concat(configs.Keys).ToList(), sourceFiles, evaluationStartedUtc)
                .Select(input => configs.GetValueOrDefault(input.Path) ?? input)
                .ToList();
            var candidates = ScanCandidateFiles(projectFiles, sourceRoots, evaluationStartedUtc);

            return new GraphWorkspaceSession(
                workspace,
                solutionPath,
                solution,
                Volatile.Read(ref hasWorkspaceFailures) == 1,
                inputs,
                candidates,
                sourceRoots,
                evaluationStartedUtc);
        }
        catch
        {
            workspace.Dispose();
            throw;
        }
    }

    public static string ProjectKey(Project project) =>
        $"{Path.GetFullPath(project.FilePath ?? project.Name)}|{project.Name}";

    public void Advance(Solution solution, string? revision)
    {
        Solution = solution;
        Revision = revision;
    }

    /// <summary>
    /// Compares the persisted baseline with the files on disk without evaluating MSBuild.
    /// <c>EvaluationChanged</c> is true when an evaluation input, the set of candidate source files,
    /// or a tracked file's existence changed; otherwise <c>ChangedFiles</c> lists tracked documents and
    /// additional files whose content differs.
    /// </summary>
    public static (bool EvaluationChanged, IReadOnlyList<string> ChangedFiles) CheckFreshness(GraphBaseline baseline)
    {
        var projectFiles = baseline.Projects.Select(p => p.FilePath).Distinct(StringComparer.Ordinal).ToList();
        var sourceFiles = baseline.Projects.SelectMany(p => p.Documents).Select(d => d.Path).ToList();
        var inputPaths = CollectInputPaths(baseline.SolutionPath, projectFiles, baseline.Inputs.Select(i => i.Path).ToList(), sourceFiles);
        if (inputPaths.Count != baseline.Inputs.Count)
            return (true, []);

        var inputsToHash = new List<GraphTrackedFile>();
        for (var i = 0; i < inputPaths.Count; i++)
        {
            var expected = baseline.Inputs[i];
            if (!string.Equals(inputPaths[i], expected.Path, StringComparison.Ordinal))
                return (true, []);

            if (string.IsNullOrEmpty(expected.Checksum))
            {
                if (File.Exists(expected.Path))
                    return (true, []);

                continue;
            }

            var (length, ticks) = TryGetFileStat(expected.Path);
            if (length is null)
                return (true, []);

            if (expected.Length.HasValue &&
                expected.LastWriteTimeUtcTicks.HasValue &&
                length.Value == expected.Length.Value &&
                ticks == expected.LastWriteTimeUtcTicks.Value)
                continue;

            inputsToHash.Add(expected);
        }

        if (inputsToHash.Count == 1)
        {
            var file = inputsToHash[0];
            if ((HashFile(file.Path) ?? string.Empty) != file.Checksum)
                return (true, []);
        }
        else if (inputsToHash.Count > 1)
        {
            var mismatch = 0;
            Parallel.ForEach(inputsToHash, (file, loopState) =>
            {
                if (Volatile.Read(ref mismatch) != 0)
                {
                    loopState.Stop();
                    return;
                }

                if ((HashFile(file.Path) ?? string.Empty) != file.Checksum)
                {
                    Interlocked.Exchange(ref mismatch, 1);
                    loopState.Stop();
                }
            });

            if (Volatile.Read(ref mismatch) != 0)
                return (true, []);
        }

        if (!ScanCandidateFiles(projectFiles, baseline.SourceRoots ?? [], notAfterUtc: null).SequenceEqual(baseline.CandidateFiles, StringComparer.Ordinal))
            return (true, []);

        var filesToHash = new List<GraphTrackedFile>();
        var checkedPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in baseline.Projects.SelectMany(p => p.Documents.Concat(p.AdditionalFiles)))
        {
            if (!checkedPaths.Add(file.Path))
                continue;

            var (length, ticks) = TryGetFileStat(file.Path);
            if (length is null)
                return (true, []);

            if (file.Length.HasValue &&
                file.LastWriteTimeUtcTicks.HasValue &&
                length.Value == file.Length.Value &&
                ticks == file.LastWriteTimeUtcTicks.Value)
                continue;

            filesToHash.Add(file);
        }

        if (filesToHash.Count == 0)
            return (false, []);

        if (filesToHash.Count == 1)
        {
            var single = filesToHash[0];
            var checksum = HashFile(single.Path);
            if (checksum is null)
                return (true, []);

            return (false, checksum != single.Checksum ? [single.Path] : []);
        }

        var changedFlags = new bool[filesToHash.Count];
        var missing = 0;
        Parallel.For(0, filesToHash.Count, (i, loopState) =>
        {
            if (Volatile.Read(ref missing) != 0)
            {
                loopState.Stop();
                return;
            }

            var file = filesToHash[i];
            var checksum = HashFile(file.Path);
            if (checksum is null)
            {
                Interlocked.Exchange(ref missing, 1);
                loopState.Stop();
                return;
            }

            if (checksum != file.Checksum)
                changedFlags[i] = true;
        });

        if (Volatile.Read(ref missing) != 0)
            return (true, []);

        var changed = new List<string>();
        for (var i = 0; i < filesToHash.Count; i++)
        {
            if (changedFlags[i])
                changed.Add(filesToHash[i].Path);
        }

        return (false, changed);
    }

    /// <summary>
    /// Applies the current disk content of <paramref name="changedFiles"/> to every document context
    /// that contains them, then decides per project what must be re-extracted: the whole project when
    /// its dependent semantic version or its source-generated output changed (and every project that
    /// transitively depends on a project whose generated output changed), otherwise only its changed
    /// documents. Returns the derived solution and the selection; a null selection means the whole
    /// project.
    /// </summary>
    public async Task<(
        Solution Solution,
        IReadOnlyDictionary<ProjectId, IReadOnlySet<DocumentId>?> Selection,
        IReadOnlySet<ProjectId> TouchedProjects)> ApplyTextChangesAsync(
        IReadOnlyList<string> changedFiles,
        CancellationToken ct)
    {
        var oldSolution = Solution;
        var newSolution = oldSolution;
        var changedDocuments = new Dictionary<ProjectId, HashSet<DocumentId>>();
        var touchedProjects = new HashSet<ProjectId>();

        foreach (var path in changedFiles)
        {
            SourceText text;
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                text = SourceText.From(stream, checksumAlgorithm: SourceHashAlgorithm.Sha256);

            foreach (var id in oldSolution.GetDocumentIdsWithFilePath(path))
            {
                touchedProjects.Add(id.ProjectId);
                if (oldSolution.GetDocument(id) is not null)
                {
                    newSolution = newSolution.WithDocumentText(id, text);
                    if (!changedDocuments.TryGetValue(id.ProjectId, out var ids))
                        changedDocuments[id.ProjectId] = ids = [];
                    ids.Add(id);
                }
                else if (oldSolution.GetAdditionalDocument(id) is not null)
                {
                    newSolution = newSolution.WithAdditionalDocumentText(id, text);
                }
            }
        }

        var dependencyGraph = newSolution.GetProjectDependencyGraph();
        var candidateProjects = new HashSet<ProjectId>(touchedProjects);
        foreach (var touched in touchedProjects)
            candidateProjects.UnionWith(dependencyGraph.GetProjectsThatTransitivelyDependOnThisProject(touched));

        var selection = new Dictionary<ProjectId, IReadOnlySet<DocumentId>?>();
        var generatedChanged = new List<ProjectId>();
        foreach (var project in newSolution.Projects.Where(p => p.Language == LanguageNames.CSharp && candidateProjects.Contains(p.Id)))
        {
            ct.ThrowIfCancellationRequested();
            var oldProject = oldSolution.GetProject(project.Id)!;
            if (await oldProject.GetDependentSemanticVersionAsync(ct) != await project.GetDependentSemanticVersionAsync(ct))
            {
                selection[project.Id] = null;
                continue;
            }

            if (!touchedProjects.Contains(project.Id))
                continue;

            if (!(await GeneratedChecksumsAsync(oldProject, ct)).SequenceEqual(await GeneratedChecksumsAsync(project, ct)))
            {
                generatedChanged.Add(project.Id);
                selection[project.Id] = null;
                continue;
            }

            if (changedDocuments.TryGetValue(project.Id, out var documents))
                selection[project.Id] = documents;
        }

        foreach (var dependent in generatedChanged.SelectMany(dependencyGraph.GetProjectsThatTransitivelyDependOnThisProject))
        {
            if (newSolution.GetProject(dependent)?.Language == LanguageNames.CSharp)
                selection[dependent] = null;
        }

        return (newSolution, selection, touchedProjects);
    }

    /// <summary>
    /// Selects the projects of this freshly evaluated solution that must be fully re-extracted
    /// against a persisted baseline from another evaluation: every C# project when there is no
    /// baseline; otherwise each project that is new or whose evaluated fingerprint, references,
    /// documents, or additional files differ, plus the projects that transitively depend on a changed
    /// or removed project in either the old or the new dependency graph.
    /// Also returns any already-described <see cref="GraphProjectState"/> entries so callers do not
    /// re-describe projects a second time.
    /// </summary>
    public async Task<(
        IReadOnlyDictionary<ProjectId, IReadOnlySet<DocumentId>?> Selection,
        IReadOnlyDictionary<string, GraphProjectState> DescribedStates)> SelectChangedProjectsAsync(
        GraphBaseline? previous,
        CancellationToken ct)
    {
        var csharpProjects = Solution.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList();
        var describedStates = new Dictionary<string, GraphProjectState>(StringComparer.Ordinal);
        if (previous is null)
            return (csharpProjects.ToDictionary(p => p.Id, _ => (IReadOnlySet<DocumentId>?)null), describedStates);

        var previousByKey = previous.Projects.ToDictionary(p => p.Key, StringComparer.Ordinal);
        var currentKeys = new HashSet<string>(StringComparer.Ordinal);
        var changedKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in Solution.Projects)
        {
            var state = await DescribeProjectAsync(project, false, null, EvaluationStartedUtc, ct);
            describedStates[state.Key] = state;
            currentKeys.Add(state.Key);
            if (!previousByKey.TryGetValue(state.Key, out var old) || !SameEvaluation(old, state))
                changedKeys.Add(state.Key);
        }

        changedKeys.UnionWith(previousByKey.Keys.Where(k => !currentKeys.Contains(k)));

        var dependentsByKey = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        void AddDependency(string from, string to)
        {
            if (!dependentsByKey.TryGetValue(to, out var dependents))
                dependentsByKey[to] = dependents = new HashSet<string>(StringComparer.Ordinal);
            dependents.Add(from);
        }

        foreach (var old in previous.Projects)
            foreach (var reference in old.ProjectReferences)
                AddDependency(old.Key, reference);

        foreach (var project in Solution.Projects)
            foreach (var reference in project.ProjectReferences)
                if (Solution.GetProject(reference.ProjectId) is { } target)
                    AddDependency(ProjectKey(project), ProjectKey(target));

        var queue = new Queue<string>(changedKeys);
        while (queue.Count > 0)
        {
            if (!dependentsByKey.TryGetValue(queue.Dequeue(), out var dependents))
                continue;

            foreach (var dependent in dependents)
                if (changedKeys.Add(dependent))
                    queue.Enqueue(dependent);
        }

        var selection = csharpProjects
            .Where(p => changedKeys.Contains(ProjectKey(p)))
            .ToDictionary(p => p.Id, _ => (IReadOnlySet<DocumentId>?)null);
        return (selection, describedStates);
    }

    /// <summary>
    /// Describes <paramref name="project"/> for the persisted baseline. Document
    /// checksums come from the loaded texts, so they match exactly what was extracted.
    /// <paramref name="loaded"/> and <paramref name="extracted"/> carry extraction outcomes.
    /// </summary>
    public static Task<GraphProjectState> DescribeProjectAsync(
        Project project,
        bool loaded,
        Func<string, bool>? extracted,
        CancellationToken ct) =>
        DescribeProjectAsync(project, loaded, extracted, statNotAfterUtc: null, ct);

    internal static async Task<GraphProjectState> DescribeProjectAsync(
        Project project,
        bool loaded,
        Func<string, bool>? extracted,
        DateTime? statNotAfterUtc,
        CancellationToken ct)
    {
        var documents = new List<GraphTrackedFile>();
        var additionalFiles = new List<GraphTrackedFile>();
        if (project.Language == LanguageNames.CSharp)
        {
            foreach (var document in project.Documents)
                documents.Add(await TrackAsync(document, extracted, statNotAfterUtc, ct));

            foreach (var document in project.AdditionalDocuments)
                additionalFiles.Add(await TrackAsync(document, null, statNotAfterUtc, ct));
        }

        return new GraphProjectState(
            ProjectKey(project),
            Path.GetFullPath(project.FilePath ?? project.Name),
            project.Language,
            loaded,
            await FingerprintAsync(project, ct),
            project.ProjectReferences
                .Select(r => project.Solution.GetProject(r.ProjectId))
                .OfType<Project>()
                .Select(ProjectKey)
                .ToList(),
            documents,
            additionalFiles);
    }

    public void Dispose() => _workspace.Dispose();

    internal static string? HashFile(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static (long? Length, long? LastWriteTimeUtcTicks) TryGetFileStat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return (null, null);

            return (info.Length, info.LastWriteTimeUtc.Ticks);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    internal static (string? Checksum, long? Length, long? LastWriteTimeUtcTicks) HashFileWithStat(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return (null, null, null);

            var length = info.Length;
            var ticks = info.LastWriteTimeUtc.Ticks;
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096,
                FileOptions.SequentialScan);
            return (Convert.ToHexString(SHA256.HashData(stream)), length, ticks);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return (null, null, null);
        }
    }

    internal static IReadOnlyList<string> CollapseNestedDirectories(IEnumerable<string> directories)
    {
        var normalized = directories
            .Where(d => !string.IsNullOrEmpty(d))
            .Select(d => TrimDirectorySeparator(Path.GetFullPath(d)))
            .Where(Directory.Exists)
            .Distinct(PathComparer)
            .OrderBy(d => d.Length)
            .ThenBy(d => d, PathComparer)
            .ToList();

        var roots = new List<string>(normalized.Count);
        foreach (var candidate in normalized)
        {
            var covered = false;
            foreach (var root in roots)
            {
                if (IsSameOrSubdirectory(candidate, root))
                {
                    covered = true;
                    break;
                }
            }

            if (!covered)
                roots.Add(candidate);
        }

        return roots;
    }

    internal static bool IsSameOrSubdirectory(string candidate, string root)
    {
        if (candidate.Equals(root, PathComparison))
            return true;

        if (!candidate.StartsWith(root, PathComparison))
            return false;

        return root.EndsWith(Path.DirectorySeparatorChar) ||
               root.EndsWith(Path.AltDirectorySeparatorChar) ||
               candidate[root.Length] == Path.DirectorySeparatorChar ||
               candidate[root.Length] == Path.AltDirectorySeparatorChar;
    }

    private static bool SameEvaluation(GraphProjectState old, GraphProjectState current) =>
        old.FilePath == current.FilePath &&
        old.Language == current.Language &&
        old.Fingerprint == current.Fingerprint &&
        old.ProjectReferences.SequenceEqual(current.ProjectReferences, StringComparer.Ordinal) &&
        old.Documents.Select(d => (d.Path, d.Checksum)).SequenceEqual(current.Documents.Select(d => (d.Path, d.Checksum))) &&
        old.AdditionalFiles.Select(d => (d.Path, d.Checksum)).SequenceEqual(current.AdditionalFiles.Select(d => (d.Path, d.Checksum)));

    private static async Task<GraphTrackedFile> TrackAsync(
        TextDocument document,
        Func<string, bool>? extracted,
        DateTime? statNotAfterUtc,
        CancellationToken ct)
    {
        var path = Path.GetFullPath(document.FilePath ?? document.Name);
        var (length, ticks) = TryGetFileStat(path);
        if (statNotAfterUtc is not null &&
            !IsUnderObjDirectory(path) &&
            ticks.HasValue &&
            ticks.Value >= statNotAfterUtc.Value.Ticks)
        {
            length = null;
            ticks = null;
        }

        var text = await document.GetTextAsync(ct);
        return new GraphTrackedFile(path, Convert.ToHexString(text.GetChecksum().AsSpan()), extracted?.Invoke(path) ?? false, length, ticks);
    }

    private static async Task<IReadOnlyList<(string Path, string Checksum)>> GeneratedChecksumsAsync(Project project, CancellationToken ct)
    {
        var generated = await project.GetSourceGeneratedDocumentsAsync(ct);
        var checksums = new List<(string, string)>();
        foreach (var document in generated)
        {
            var text = await document.GetTextAsync(ct);
            checksums.Add((document.HintName, Convert.ToHexString(text.GetChecksum().AsSpan())));
        }

        return checksums;
    }

    private static async Task<string> FingerprintAsync(Project project, CancellationToken ct)
    {
        var builder = new StringBuilder();
        builder.AppendLine(project.Language).AppendLine(project.AssemblyName);

        if (project.ParseOptions is CSharpParseOptions parse)
        {
            builder.AppendLine($"{parse.LanguageVersion}|{parse.DocumentationMode}|{parse.Kind}|{string.Join(";", parse.PreprocessorSymbolNames)}");
            builder.AppendLine(string.Join(";", parse.Features.Select(f => $"{f.Key}={f.Value}")));
        }

        if (project.CompilationOptions is CSharpCompilationOptions options)
        {
            builder.AppendLine($"{options.OutputKind}|{options.NullableContextOptions}|{options.AllowUnsafe}|{options.CheckOverflow}|{options.Platform}|{options.OptimizationLevel}|{string.Join(";", options.Usings)}");
        }

        foreach (var reference in project.MetadataReferences)
        {
            var path = (reference as PortableExecutableReference)?.FilePath ?? reference.Display ?? string.Empty;
            var info = new FileInfo(path);
            builder.AppendLine($"M|{path}|{string.Join(",", reference.Properties.Aliases)}|{(info.Exists ? $"{info.LastWriteTimeUtc.Ticks}|{info.Length}" : "missing")}");
        }

        foreach (var reference in project.ProjectReferences)
            builder.AppendLine($"P|{project.Solution.GetProject(reference.ProjectId)?.FilePath}|{string.Join(",", reference.Aliases)}");

        foreach (var reference in project.AnalyzerReferences)
            builder.AppendLine($"A|{reference.FullPath}");

        foreach (var document in project.AnalyzerConfigDocuments)
        {
            var text = await document.GetTextAsync(ct);
            builder.AppendLine($"C|{document.FilePath}|{Convert.ToHexString(text.GetChecksum().AsSpan())}");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    internal static IReadOnlyList<string> CollectInputPaths(
        string solutionPath,
        IReadOnlyList<string> projectFiles,
        IReadOnlyList<string> evaluatedImports,
        IReadOnlyList<string> sourceFiles)
    {
        var paths = new List<string> { Path.GetFullPath(solutionPath) };
        var seen = new HashSet<string>(paths, StringComparer.Ordinal);
        var directories = new HashSet<string>(StringComparer.Ordinal);

        foreach (var projectFile in projectFiles)
        {
            var fullProjectPath = Path.GetFullPath(projectFile);
            if (seen.Add(fullProjectPath))
                paths.Add(fullProjectPath);

            var assets = Path.Combine(Path.GetDirectoryName(fullProjectPath)!, "obj", "project.assets.json");
            if (File.Exists(assets) && seen.Add(assets))
                paths.Add(assets);

            for (var directory = Path.GetDirectoryName(fullProjectPath); directory is not null; directory = Path.GetDirectoryName(directory))
                directories.Add(directory);
        }

        directories.Add(Path.GetDirectoryName(Path.GetFullPath(solutionPath))!);
        var configDirectories = new HashSet<string>(directories, StringComparer.Ordinal);
        foreach (var source in sourceFiles)
            for (var directory = Path.GetDirectoryName(Path.GetFullPath(source)); directory is not null; directory = Path.GetDirectoryName(directory))
                configDirectories.Add(directory);

        var configMatches = new List<string>();
        var buildMatches = new List<string>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true,
            AttributesToSkip = 0
        };

        foreach (var directory in configDirectories.Order(StringComparer.Ordinal))
        {
            if (!Directory.Exists(directory))
                continue;

            var includeBuild = directories.Contains(directory);
            List<string>? dirConfigs = null;
            List<string>? dirBuilds = null;

            var enumerable = new FileSystemEnumerable<(string? FullPath, bool IsConfig, bool IsBuild)>(
                directory,
                (ref FileSystemEntry entry) =>
                {
                    if (entry.IsDirectory)
                        return (null, false, false);

                    var name = entry.FileName;
                    var isConfig = IsConfigFileName(name);
                    var isBuild = includeBuild && IsBuildFileName(name);
                    return isConfig || isBuild ? (entry.ToFullPath(), isConfig, isBuild) : (null, false, false);
                },
                options);

            foreach (var match in enumerable)
            {
                if (match.FullPath is null)
                    continue;

                if (match.IsConfig)
                {
                    dirConfigs ??= [];
                    dirConfigs.Add(match.FullPath);
                }

                if (match.IsBuild)
                {
                    dirBuilds ??= [];
                    dirBuilds.Add(match.FullPath);
                }
            }

            if (dirConfigs is not null)
            {
                dirConfigs.Sort(StringComparer.Ordinal);
                configMatches.AddRange(dirConfigs);
            }

            if (dirBuilds is not null)
            {
                dirBuilds.Sort(StringComparer.Ordinal);
                buildMatches.AddRange(dirBuilds);
            }
        }

        foreach (var file in configMatches)
            if (seen.Add(file))
                paths.Add(file);

        foreach (var file in buildMatches)
            if (seen.Add(file))
                paths.Add(file);

        foreach (var import in evaluatedImports.Where(i => !seen.Contains(i)).Order(StringComparer.Ordinal))
            if (seen.Add(import))
                paths.Add(import);

        return paths;
    }

    internal static IReadOnlyList<GraphTrackedFile> ScanInputs(
        string solutionPath,
        IReadOnlyList<string> projectFiles,
        IReadOnlyList<string> evaluatedImports,
        IReadOnlyList<string> sourceFiles,
        DateTime? notAfterUtc)
    {
        var paths = CollectInputPaths(solutionPath, projectFiles, evaluatedImports, sourceFiles);
        var tracked = new GraphTrackedFile[paths.Count];

        if (paths.Count <= 1)
        {
            for (var i = 0; i < paths.Count; i++)
                tracked[i] = TrackInputPath(paths[i], notAfterUtc);
        }
        else
        {
            Parallel.For(0, paths.Count, i => tracked[i] = TrackInputPath(paths[i], notAfterUtc));
        }

        return tracked;
    }

    private static GraphTrackedFile TrackInputPath(string path, DateTime? notAfterUtc)
    {
        if (!IsStableInput(path, notAfterUtc))
            return new GraphTrackedFile(path, string.Empty);

        var (checksum, length, ticks) = HashFileWithStat(path);
        return new GraphTrackedFile(path, checksum ?? string.Empty, false, length, ticks);
    }

    internal static IReadOnlyList<string> ScanCandidateFiles(IReadOnlyList<string> projectFiles, IReadOnlyList<string> sourceRoots, DateTime? notAfterUtc)
    {
        var roots = CollapseNestedDirectories(
            projectFiles
                .Select(p => Path.GetDirectoryName(Path.GetFullPath(p))!)
                .Concat(sourceRoots));

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = 0
        };

        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            var enumerable = new FileSystemEnumerable<string>(
                root,
                (ref FileSystemEntry entry) => entry.ToFullPath(),
                options)
            {
                ShouldRecursePredicate = (ref FileSystemEntry entry) => !IsPrunedDirectory(entry.FileName),
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                    !entry.IsDirectory &&
                    entry.FileName.EndsWith(".cs", StringComparison.OrdinalIgnoreCase) &&
                    !entry.FileName.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)
            };

            foreach (var path in enumerable)
            {
                var fullPath = Path.GetFullPath(path);
                if (GraphBuilder.IsSourceDocument(fullPath) && IsStable(fullPath, notAfterUtc))
                    found.Add(fullPath);
            }
        }

        var result = found.ToList();
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static bool IsPrunedDirectory(ReadOnlySpan<char> name) =>
        name.Equals("obj", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        name.Equals(".vs", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("node_modules", StringComparison.OrdinalIgnoreCase);

    private static bool IsUnderObjDirectory(string path) =>
        path.Replace('\\', '/').Contains("/obj/", StringComparison.OrdinalIgnoreCase);

    private static bool IsStableInput(string path, DateTime? notAfterUtc) =>
        notAfterUtc is null || IsUnderObjDirectory(path) || File.GetLastWriteTimeUtc(path) < notAfterUtc.Value;

    private static bool IsStable(string path, DateTime? notAfterUtc) =>
        notAfterUtc is null || File.GetLastWriteTimeUtc(path) < notAfterUtc.Value;

    internal static bool IsConfigFileName(ReadOnlySpan<char> fileName) =>
        fileName.Equals(".editorconfig", PathComparison) ||
        fileName.EndsWith(".globalconfig", PathComparison);

    internal static bool IsBuildFileName(ReadOnlySpan<char> fileName) =>
        fileName.EndsWith(".props", PathComparison) ||
        fileName.EndsWith(".targets", PathComparison) ||
        fileName.Equals("global.json", PathComparison);

    internal static string TrimDirectorySeparator(string directory)
    {
        var root = Path.GetPathRoot(directory);
        if (string.Equals(directory, root, PathComparison))
            return directory;

        return directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}
