using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.CodeAnalysis;

namespace ContextManager.Analysis.Graph;

public sealed class GraphSynchronizer : IGraphSynchronizer, IDisposable
{
    private const string TraceEnvironmentVariable = "CONTEXT_MANAGER_TRACE";

    private static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly GraphBuilder _builder;
    private readonly GraphRegistry _registry;
    private readonly Action _ensureMsBuildRegistered;
    private readonly ConcurrentDictionary<string, GraphWorkspaceSession> _sessions = new(PathComparer);
    private readonly ConcurrentDictionary<string, GraphFreshnessWatcher> _watchers = new(PathComparer);

    public GraphSynchronizer(GraphBuilder builder, GraphRegistry registry, Action ensureMsBuildRegistered)
    {
        _builder = builder;
        _registry = registry;
        _ensureMsBuildRegistered = ensureMsBuildRegistered;
    }

    public async Task<GraphSyncResult?> SynchronizeAsync(string solutionPath, bool reevaluate, CancellationToken ct = default)
    {
        solutionPath = Path.GetFullPath(solutionPath);
        var graphPath = GraphRegistry.GetGraphPath(solutionPath);
        if (!File.Exists(solutionPath) && !File.Exists(graphPath))
            return null;

        var trace = IsTraceEnabled();
        var totalStart = trace ? Stopwatch.GetTimestamp() : 0;

        if (!reevaluate && TryGetCleanSnapshot(solutionPath, graphPath, out var clean))
        {
            if (trace)
                WriteTrace(solutionPath, "clean", totalStart);
            return clean;
        }

        using var writer = await _registry.AcquireWriterAsync(solutionPath, ct);

        if (!reevaluate && TryGetCleanSnapshot(solutionPath, graphPath, out clean))
        {
            if (trace)
                WriteTrace(solutionPath, "clean_after_lock", totalStart);
            return clean;
        }

        return await SynchronizeLockedAsync(solutionPath, graphPath, reevaluate, trace, totalStart, ct);
    }

    internal GraphFreshnessWatcher? GetWatcher(string solutionPath) =>
        _watchers.GetValueOrDefault(Path.GetFullPath(GraphRegistry.GetGraphPath(solutionPath)));

    public void Dispose()
    {
        foreach (var session in _sessions.Values)
            session.Dispose();

        _sessions.Clear();

        foreach (var watcher in _watchers.Values)
            watcher.Dispose();

        _watchers.Clear();
    }

    private bool TryGetCleanSnapshot(string solutionPath, string graphPath, out GraphSyncResult result)
    {
        result = default!;
        if (!_watchers.TryGetValue(graphPath, out var watcher) || !watcher.IsClean)
            return false;

        try
        {
            var current = _registry.TryLoad(solutionPath)?.Capture();
            if (current is null || !current.HasSearchMetadata || current.Baseline is not { } baseline)
                return false;

            if (!watcher.IsCleanFor(current.Revision))
                return false;

            var freshness = GraphWorkspaceSession.CheckFreshness(baseline);
            if (freshness.EvaluationChanged || freshness.ChangedFiles.Count != 0 || !watcher.IsCleanFor(current.Revision))
                return false;

            result = new GraphSyncResult(current, Report(baseline, current));
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task<GraphSyncResult> SynchronizeLockedAsync(
        string solutionPath,
        string graphPath,
        bool reevaluate,
        bool trace,
        long totalStart,
        CancellationToken ct)
    {
        var phase = "graph_load";
        GraphWorkspaceSession? opened = null;
        GraphFreshnessWatcher? watcher = null;
        var scanCompleted = false;
        double loadMs = 0, watcherMs = 0, freshnessMs = 0, evalMs = 0, extractMs = 0, stageMs = 0, persistMs = 0;
        try
        {
            var phaseStart = trace ? Stopwatch.GetTimestamp() : 0;
            var current = _registry.TryLoad(solutionPath)?.Capture() ?? new GraphStore();
            var baseline = current.HasSearchMetadata ? current.Baseline : null;
            if (trace)
                loadMs = Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;

            if (baseline is not null && !reevaluate)
            {
                if (trace)
                    phaseStart = Stopwatch.GetTimestamp();
                watcher = EnsureWatcher(graphPath, baseline);
                watcher.BeginScan();
                if (trace)
                    watcherMs += Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;
            }

            phase = "freshness";
            if (trace)
                phaseStart = Stopwatch.GetTimestamp();
            var freshness = baseline is null || reevaluate
                ? (EvaluationChanged: true, ChangedFiles: (IReadOnlyList<string>)[])
                : GraphWorkspaceSession.CheckFreshness(baseline);
            if (trace)
                freshnessMs = Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;

            if (!freshness.EvaluationChanged && freshness.ChangedFiles.Count == 0)
            {
                watcher!.CompleteScan(current.Revision);
                scanCompleted = true;
                if (trace)
                    WriteTrace(solutionPath, "fresh", totalStart, loadMs, watcherMs, freshnessMs);
                return new GraphSyncResult(current, Report(baseline!, current));
            }

            phase = "msbuild_registration";
            _ensureMsBuildRegistered();

            phase = "solution_evaluation_and_extraction";
            if (trace)
                phaseStart = Stopwatch.GetTimestamp();
            _sessions.TryGetValue(graphPath, out var session);
            var warm = !freshness.EvaluationChanged && session is not null &&
                       session.Revision == current.Revision && PathComparer.Equals(session.SolutionPath, solutionPath);

            Solution solution;
            IReadOnlyDictionary<ProjectId, IReadOnlySet<DocumentId>?> selection;
            IReadOnlySet<ProjectId> touchedProjects;
            IReadOnlyDictionary<string, GraphProjectState> describedStates;
            DateTime statNotAfterUtc;
            if (warm)
            {
                statNotAfterUtc = DateTime.UtcNow;
                (solution, selection, touchedProjects) = await session!.ApplyTextChangesAsync(freshness.ChangedFiles, ct);
                describedStates = new Dictionary<string, GraphProjectState>(StringComparer.Ordinal);
            }
            else
            {
                RemoveWatcher(graphPath);
                watcher = null;
                opened = await GraphWorkspaceSession.OpenAsync(solutionPath, () =>
                {
                    watcher = CreateSolutionWatcher(graphPath, solutionPath);
                    watcher.BeginScan();
                }, ct);
                statNotAfterUtc = opened.EvaluationStartedUtc;
                solution = opened.Solution;
                (selection, describedStates) = await opened.SelectChangedProjectsAsync(baseline, ct);
                touchedProjects = new HashSet<ProjectId>();
            }
            if (trace)
            {
                evalMs = Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;
                phaseStart = Stopwatch.GetTimestamp();
            }

            var active = opened ?? session!;

            var previousStates = baseline?.Projects.ToDictionary(p => p.Key, StringComparer.Ordinal)
                                 ?? new Dictionary<string, GraphProjectState>(StringComparer.Ordinal);
            var existingByProject = current.Documents.Values
                .GroupBy(d => d.ProjectKey, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToDictionary(d => d.Path, StringComparer.Ordinal), StringComparer.Ordinal);

            var records = new List<GraphDocumentRecord>();
            var projectStates = new List<GraphProjectState>();
            var projectOrder = -1;

            foreach (var project in solution.Projects)
            {
                projectOrder++;
                var projectKey = GraphWorkspaceSession.ProjectKey(project);
                if (project.Language != LanguageNames.CSharp)
                {
                    if (describedStates.TryGetValue(projectKey, out var describedNonCSharp))
                        projectStates.Add(describedNonCSharp);
                    else if (warm && previousStates.TryGetValue(projectKey, out var previousNonCSharp))
                        projectStates.Add(previousNonCSharp);
                    else
                        projectStates.Add(await GraphWorkspaceSession.DescribeProjectAsync(project, false, null, statNotAfterUtc, ct));
                    continue;
                }

                var isSelected = selection.TryGetValue(project.Id, out var selectedDocuments);
                var extraction = isSelected
                    ? await _builder.ExtractProjectAsync(project, projectKey, projectOrder, selectedDocuments, ct)
                    : null;

                var loaded = extraction?.Loaded ?? previousStates.GetValueOrDefault(projectKey)?.Loaded ?? false;
                var existing = existingByProject.GetValueOrDefault(projectKey);
                var extractedPaths = new HashSet<string>(StringComparer.Ordinal);

                for (var documentOrder = 0; loaded && documentOrder < project.DocumentIds.Count; documentOrder++)
                {
                    var documentId = project.DocumentIds[documentOrder];
                    if (extraction is not null && extraction.Documents.TryGetValue(documentId, out var produced))
                    {
                        if (produced is null)
                            continue;

                        records.Add(produced);
                        extractedPaths.Add(produced.Path);
                        continue;
                    }

                    if (isSelected && selectedDocuments is null)
                        continue;

                    var path = Path.GetFullPath(project.GetDocument(documentId)!.FilePath!);
                    if (existing is null || !existing.TryGetValue(path, out var reused))
                        continue;

                    records.Add(reused.ProjectOrder == projectOrder && reused.DocumentOrder == documentOrder
                        ? reused
                        : reused with { ProjectOrder = projectOrder, DocumentOrder = documentOrder });
                    extractedPaths.Add(path);
                }

                if (describedStates.TryGetValue(projectKey, out var precomputed))
                    projectStates.Add(ApplyExtractionOutcome(precomputed, loaded, extractedPaths));
                else if (warm && !isSelected && !touchedProjects.Contains(project.Id) && previousStates.TryGetValue(projectKey, out var untouched))
                    projectStates.Add(untouched);
                else
                    projectStates.Add(await GraphWorkspaceSession.DescribeProjectAsync(project, loaded, extractedPaths.Contains, statNotAfterUtc, ct));
            }
            if (trace)
                extractMs = Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;

            var newBaseline = new GraphBaseline(solutionPath, projectStates, active.Inputs, active.CandidateFiles, active.HasWorkspaceFailures, active.SourceRoots);
            var finalKeys = records.Select(r => r.Key).ToHashSet();
            var removed = current.Documents.Keys.Where(k => !finalKeys.Contains(k)).ToList();
            var upserts = records
                .Where(r => !current.Documents.TryGetValue(r.Key, out var old) || !ReferenceEquals(old, r))
                .ToList();

            if (baseline is not null && removed.Count == 0 && upserts.Count == 0 && SameBaseline(baseline, newBaseline))
            {
                active.Advance(solution, current.Revision);
                Adopt(graphPath, active);
                opened = null;
                if (trace)
                    phaseStart = Stopwatch.GetTimestamp();
                CompleteWatcherForBaseline(graphPath, watcher!, newBaseline, current.Revision);
                if (trace)
                    watcherMs += Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;
                scanCompleted = true;
                if (trace)
                    WriteTrace(solutionPath, warm ? "warm_noop" : "cold_noop", totalStart, loadMs, watcherMs, freshnessMs, evalMs, extractMs);
                return new GraphSyncResult(current, Report(newBaseline, current));
            }

            phase = "index_update";
            if (trace)
                phaseStart = Stopwatch.GetTimestamp();
            var candidate = current.Stage(removed, upserts, newBaseline);
            if (trace)
                stageMs = Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;

            var report = Report(newBaseline, candidate);
            if (report.Status is "failed" or "empty")
                return new GraphSyncResult(current, report);

            phase = "persistence";
            if (trace)
                phaseStart = Stopwatch.GetTimestamp();
            await _registry.SaveAsync(solutionPath, candidate, ct);
            if (trace)
                persistMs = Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;

            active.Advance(solution, candidate.Revision);
            Adopt(graphPath, active);
            opened = null;
            if (trace)
                phaseStart = Stopwatch.GetTimestamp();
            CompleteWatcherForBaseline(graphPath, watcher!, newBaseline, candidate.Revision);
            if (trace)
                watcherMs += Stopwatch.GetElapsedTime(phaseStart).TotalMilliseconds;
            scanCompleted = true;
            if (trace)
                WriteTrace(solutionPath, warm ? "warm" : "cold", totalStart, loadMs, watcherMs, freshnessMs, evalMs, extractMs, stageMs, persistMs);
            return new GraphSyncResult(candidate, report);
        }
        catch (Exception ex) when (ex is not GraphSyncException && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            throw new GraphSyncException(phase, ex);
        }
        finally
        {
            if (!scanCompleted)
                watcher?.AbortScan();

            opened?.Dispose();
        }
    }

    private GraphFreshnessWatcher EnsureWatcher(string graphPath, GraphBaseline baseline)
    {
        var signature = GraphFreshnessWatcher.ComputeRootsSignature(baseline);
        if (_watchers.TryGetValue(graphPath, out var existing) &&
            existing.IsActive &&
            string.Equals(existing.RootsSignature, signature, StringComparison.Ordinal))
        {
            return existing;
        }

        var created = GraphFreshnessWatcher.CreateForBaseline(baseline);
        ReplaceWatcher(graphPath, created);
        return created;
    }

    private GraphFreshnessWatcher CreateSolutionWatcher(string graphPath, string solutionPath)
    {
        var created = GraphFreshnessWatcher.CreateForSolutionDirectory(solutionPath);
        ReplaceWatcher(graphPath, created);
        return created;
    }

    private void RemoveWatcher(string graphPath)
    {
        if (_watchers.TryRemove(graphPath, out var previous))
            previous.Dispose();
    }

    private void CompleteWatcherForBaseline(
        string graphPath,
        GraphFreshnessWatcher currentWatcher,
        GraphBaseline newBaseline,
        string? revision)
    {
        var hasUnstableInput = newBaseline.Inputs.Any(i => string.IsNullOrEmpty(i.Checksum) && File.Exists(i.Path));
        var hasUnstableTrackedFile = newBaseline.Projects
            .SelectMany(p => p.Documents.Concat(p.AdditionalFiles))
            .Any(f => (!f.Length.HasValue || !f.LastWriteTimeUtcTicks.HasValue) && File.Exists(f.Path));
        var forceDirty = hasUnstableInput || hasUnstableTrackedFile;
        var expectedSignature = GraphFreshnessWatcher.ComputeRootsSignature(newBaseline);
        if (currentWatcher.IsActive && string.Equals(currentWatcher.RootsSignature, expectedSignature, StringComparison.Ordinal))
        {
            currentWatcher.CompleteScan(revision, forceDirty: forceDirty);
            return;
        }

        var replacement = GraphFreshnessWatcher.CreateForBaseline(newBaseline);
        var wasDirtyDuringScan = currentWatcher.IsDirty;
        replacement.CompleteScan(revision, forceDirty: wasDirtyDuringScan || forceDirty);
        ReplaceWatcher(graphPath, replacement);
    }

    private void ReplaceWatcher(string graphPath, GraphFreshnessWatcher watcher)
    {
        if (_watchers.TryGetValue(graphPath, out var previous) && !ReferenceEquals(previous, watcher))
            previous.Dispose();

        _watchers[graphPath] = watcher;
    }

    private void Adopt(string graphPath, GraphWorkspaceSession session)
    {
        if (_sessions.TryGetValue(graphPath, out var previous) && !ReferenceEquals(previous, session))
            previous.Dispose();

        _sessions[graphPath] = session;
    }

    private static GraphProjectState ApplyExtractionOutcome(
        GraphProjectState state,
        bool loaded,
        HashSet<string> extractedPaths)
    {
        var docs = state.Documents;
        List<GraphTrackedFile>? updated = null;
        for (var i = 0; i < docs.Count; i++)
        {
            var doc = docs[i];
            var isExtracted = loaded && extractedPaths.Contains(doc.Path);
            if (doc.Extracted == isExtracted && updated is null)
                continue;

            if (updated is null)
            {
                updated = new List<GraphTrackedFile>(docs.Count);
                for (var j = 0; j < i; j++)
                    updated.Add(docs[j]);
            }

            updated.Add(doc.Extracted == isExtracted ? doc : doc with { Extracted = isExtracted });
        }

        if (updated is null && state.Loaded == loaded)
            return state;

        return state with { Loaded = loaded, Documents = updated ?? docs };
    }

    internal static bool SameBaseline(GraphBaseline previous, GraphBaseline current)
    {
        if (ReferenceEquals(previous, current))
            return true;

        return string.Equals(previous.SolutionPath, current.SolutionPath, StringComparison.Ordinal) &&
               previous.HasWorkspaceFailures == current.HasWorkspaceFailures &&
               SameNullableStringList(previous.SourceRoots, current.SourceRoots) &&
               SameStringList(previous.CandidateFiles, current.CandidateFiles) &&
               SameTrackedFileList(previous.Inputs, current.Inputs) &&
               SameProjectList(previous.Projects, current.Projects);
    }

    private static bool SameProjectList(IReadOnlyList<GraphProjectState> a, IReadOnlyList<GraphProjectState> b)
    {
        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
        {
            var pa = a[i];
            var pb = b[i];
            if (ReferenceEquals(pa, pb))
                continue;

            if (!string.Equals(pa.Key, pb.Key, StringComparison.Ordinal) ||
                !string.Equals(pa.FilePath, pb.FilePath, StringComparison.Ordinal) ||
                !string.Equals(pa.Language, pb.Language, StringComparison.Ordinal) ||
                pa.Loaded != pb.Loaded ||
                !string.Equals(pa.Fingerprint, pb.Fingerprint, StringComparison.Ordinal) ||
                !SameStringList(pa.ProjectReferences, pb.ProjectReferences) ||
                !SameTrackedFileList(pa.Documents, pb.Documents) ||
                !SameTrackedFileList(pa.AdditionalFiles, pb.AdditionalFiles))
                return false;
        }

        return true;
    }

    private static bool SameTrackedFileList(IReadOnlyList<GraphTrackedFile> a, IReadOnlyList<GraphTrackedFile> b)
    {
        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
                return false;
        }

        return true;
    }

    private static bool SameStringList(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        if (a.Count != b.Count)
            return false;

        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static bool SameNullableStringList(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (a is null || b is null)
            return a is null && b is null;

        return SameStringList(a, b);
    }

    private static bool IsTraceEnabled() =>
        string.Equals(Environment.GetEnvironmentVariable(TraceEnvironmentVariable), "1", StringComparison.Ordinal);

    private static void WriteTrace(
        string solutionPath,
        string path,
        long totalStart,
        double loadMs = 0,
        double watcherMs = 0,
        double freshnessMs = 0,
        double evalMs = 0,
        double extractMs = 0,
        double stageMs = 0,
        double persistMs = 0)
    {
        var totalMs = Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds;
        Console.Error.WriteLine(FormattableString.Invariant(
            $"[context-manager:trace] sync solution={Path.GetFileName(solutionPath)} path={path} total={totalMs:F2}ms load={loadMs:F2}ms watcher={watcherMs:F2}ms freshness={freshnessMs:F2}ms eval={evalMs:F2}ms extract={extractMs:F2}ms stage={stageMs:F2}ms persist={persistMs:F2}ms"));
    }

    private static GraphBuildResult Report(GraphBaseline baseline, GraphStore graph)
    {
        var csharpProjects = baseline.Projects.Where(p => p.Language == LanguageNames.CSharp).ToList();
        var loadedProjects = csharpProjects.Count(p => p.Loaded);
        var totalDocuments = csharpProjects.Sum(p => p.Documents.Count);
        var loadedDocuments = csharpProjects.Where(p => p.Loaded).Sum(p => p.Documents.Count(d => d.Extracted));
        var unsupportedProjects = baseline.Projects.Count - csharpProjects.Count;
        var skippedDocuments = totalDocuments - loadedDocuments;
        var status = loadedProjects == 0 || loadedDocuments == 0
            ? "failed"
            : graph.NodeCount == 0
                ? "empty"
                : baseline.HasWorkspaceFailures || unsupportedProjects > 0 || skippedDocuments > 0
                    ? "partial"
                    : "complete";

        return new GraphBuildResult(
            status,
            baseline.Projects.Count,
            loadedProjects,
            unsupportedProjects,
            csharpProjects.Count - loadedProjects,
            totalDocuments,
            loadedDocuments,
            skippedDocuments,
            graph.NodeCount,
            graph.EdgeCount);
    }
}
