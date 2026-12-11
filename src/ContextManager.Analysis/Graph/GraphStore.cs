using System.Text.Json;

namespace ContextManager.Analysis.Graph;

public class GraphStore
{
    private readonly record struct IntEdgeKey(int Source, int Target, GraphEdgeKind Kind);

    private readonly record struct CompactEdge(int Target, GraphEdgeKind Kind);

    private sealed class State
    {
        public static readonly State Empty = new(
            new Dictionary<(string ProjectKey, string Path), GraphDocumentRecord>(),
            null,
            null);

        private readonly Lazy<GraphSearchIndex> _searchIndex;

        public State(
            IReadOnlyDictionary<(string ProjectKey, string Path), GraphDocumentRecord> documents,
            string? revision,
            GraphBaseline? baseline)
        {
            Documents = documents.Values.OrderBy(d => d.ProjectOrder).ThenBy(d => d.DocumentOrder).ToDictionary(d => d.Key);
            Revision = revision;
            Baseline = baseline;

            var nodeIndexById = new Dictionary<string, int>(StringComparer.Ordinal);
            var nodesList = new List<GraphNode>();

            // Pass 1a: declared nodes first (first declaration wins, preserving document encounter order).
            foreach (var document in Documents.Values)
            {
                foreach (var node in document.Nodes)
                {
                    if (nodeIndexById.TryAdd(node.Id, nodesList.Count))
                        nodesList.Add(node);
                }
            }

            // Pass 1b: edge-only reference nodes afterwards in first-edge-encounter order.
            foreach (var document in Documents.Values)
            {
                foreach (var edge in document.Edges)
                {
                    if (nodeIndexById.TryAdd(edge.Source.Id, nodesList.Count))
                        nodesList.Add(edge.Source);

                    if (nodeIndexById.TryAdd(edge.Target.Id, nodesList.Count))
                        nodesList.Add(edge.Target);
                }
            }

            var nodeCount = nodesList.Count;
            Nodes = nodesList.ToArray();
            NodeIndexById = nodeIndexById;

            // Pass 2: deduplicate edges, compute CSR degrees, and record first CONTAINS owner.
            var uniqueEdgeSet = new HashSet<IntEdgeKey>();
            var uniqueEdges = new List<IntEdgeKey>();
            var outDegrees = new int[nodeCount];
            var inDegrees = new int[nodeCount];
            var ownerByMember = new int[nodeCount];
            Array.Fill(ownerByMember, -1);

            foreach (var document in Documents.Values)
            {
                foreach (var edge in document.Edges)
                {
                    var src = nodeIndexById[edge.Source.Id];
                    var dst = nodeIndexById[edge.Target.Id];
                    var kind = GraphEdgeKindExtensions.Parse(edge.Type);
                    var key = new IntEdgeKey(src, dst, kind);
                    if (!uniqueEdgeSet.Add(key))
                        continue;

                    uniqueEdges.Add(key);
                    outDegrees[src]++;
                    inDegrees[dst]++;
                    if (kind == GraphEdgeKind.Contains && ownerByMember[dst] == -1)
                        ownerByMember[dst] = src;
                }
            }

            // Pass 3: populate flat CSR arrays preserving first-encounter edge order.
            var outOffsets = new int[nodeCount + 1];
            var inOffsets = new int[nodeCount + 1];
            for (var i = 0; i < nodeCount; i++)
            {
                outOffsets[i + 1] = outOffsets[i] + outDegrees[i];
                inOffsets[i + 1] = inOffsets[i] + inDegrees[i];
            }

            var outEdges = new CompactEdge[uniqueEdges.Count];
            var inEdges = new CompactEdge[uniqueEdges.Count];
            var outWrite = new int[nodeCount];
            var inWrite = new int[nodeCount];
            Array.Copy(outOffsets, outWrite, nodeCount);
            Array.Copy(inOffsets, inWrite, nodeCount);

            foreach (var edge in uniqueEdges)
            {
                outEdges[outWrite[edge.Source]++] = new CompactEdge(edge.Target, edge.Kind);
                inEdges[inWrite[edge.Target]++] = new CompactEdge(edge.Source, edge.Kind);
            }

            OutOffsets = outOffsets;
            OutEdges = outEdges;
            InOffsets = inOffsets;
            InEdges = inEdges;
            OwnerByMember = ownerByMember;
            EdgeCount = uniqueEdges.Count;

            var hasSearchMetadata = true;
            foreach (var document in Documents.Values)
            {
                if (document.Namespaces is null)
                {
                    hasSearchMetadata = false;
                    break;
                }
            }

            if (hasSearchMetadata)
            {
                foreach (var node in Nodes)
                {
                    if (node.Name is null)
                    {
                        hasSearchMetadata = false;
                        break;
                    }
                }
            }

            HasSearchMetadata = hasSearchMetadata;
            _searchIndex = new Lazy<GraphSearchIndex>(
                () => GraphSearchIndex.Build(Documents.Values, Nodes),
                LazyThreadSafetyMode.ExecutionAndPublication);
        }

        public IReadOnlyDictionary<(string ProjectKey, string Path), GraphDocumentRecord> Documents { get; }
        public string? Revision { get; }
        public GraphBaseline? Baseline { get; }
        public GraphNode[] Nodes { get; }
        public Dictionary<string, int> NodeIndexById { get; }
        public int[] OutOffsets { get; }
        public CompactEdge[] OutEdges { get; }
        public int[] InOffsets { get; }
        public CompactEdge[] InEdges { get; }
        public int[] OwnerByMember { get; }
        public int EdgeCount { get; }
        public bool HasSearchMetadata { get; }
        public GraphSearchIndex SearchIndex => _searchIndex.Value;
        public bool IsSearchIndexCreated => _searchIndex.IsValueCreated;
    }

    private const int SearchMatchLimit = 50;

    private volatile State _state;

    public GraphStore()
        : this(State.Empty)
    {
    }

    private GraphStore(State state)
    {
        _state = state;
    }

    public int NodeCount => _state.Nodes.Length;
    public int EdgeCount => _state.EdgeCount;

    internal string? Revision => _state.Revision;
    internal GraphBaseline? Baseline => _state.Baseline;

    internal IReadOnlyDictionary<(string ProjectKey, string Path), GraphDocumentRecord> Documents => _state.Documents;

    internal bool HasSearchMetadata => _state.HasSearchMetadata;

    internal bool IsSearchIndexCreated => _state.IsSearchIndexCreated;

    public bool TryGetNode(string id, out GraphNode? node)
    {
        var s = _state;
        if (s.NodeIndexById.TryGetValue(id, out var idx))
        {
            node = s.Nodes[idx];
            return true;
        }

        node = null;
        return false;
    }

    /// <summary>
    /// Returns a detached store bound to the current snapshot. Every query on the returned store
    /// reads the same graph revision, even if a later update is published on this store.
    /// </summary>
    public GraphStore Capture() => new(_state);

    /// <summary>
    /// Prepares a candidate graph from the current documents without the removed ones and with the
    /// upserted ones replaced or added. Nodes and edges are rebuilt from the documents in project and
    /// document order, so the result matches a fresh scan. Nothing is published: pass the candidate
    /// to <see cref="Publish"/> once it has been persisted.
    /// </summary>
    public GraphStore Stage(
        IReadOnlyCollection<(string ProjectKey, string Path)> removedDocuments,
        IReadOnlyCollection<GraphDocumentRecord> upsertedDocuments,
        GraphBaseline baseline)
    {
        var documents = new Dictionary<(string ProjectKey, string Path), GraphDocumentRecord>(_state.Documents);
        foreach (var key in removedDocuments)
            documents.Remove(key);

        foreach (var record in upsertedDocuments)
            documents[record.Key] = record;

        return new GraphStore(new State(documents, Guid.NewGuid().ToString("N"), baseline));
    }

    public void Publish(GraphStore candidate)
    {
        _state = candidate._state;
    }

    /// <summary>
    /// Aggregated, type-aware neighbor query. For a type node the aggregation scope is the
    /// node plus its <c>CONTAINS</c> members; for a member node it is the member alone.
    /// Every in/out edge of the scope is rolled up to the neighbor's declaring type and
    /// counted per edge kind. <c>CONTAINS</c> edges and neighbors inside the scope are
    /// excluded entirely (structural noise — <c>inspect_file</c> is the canonical member
    /// source). Returns one entry per (rolled-up id, direction): out entries first, then
    /// in entries, each in graph-encounter order.
    /// </summary>
    public IReadOnlyList<GraphNeighbor> GetAggregatedNeighbors(string nodeId, CancellationToken ct = default)
    {
        var s = _state;
        if (!s.NodeIndexById.TryGetValue(nodeId, out var startIdx))
            return [];

        var scope = new List<int> { startIdx };
        if (s.OwnerByMember[startIdx] == -1)
            AppendContainedMembers(s, startIdx, scope);

        var scopeSet = new HashSet<int>(scope);
        var entries = new List<(int NodeIdx, string Direction, Dictionary<string, int> EdgeKinds)>();
        var indexByKey = new Dictionary<(int NodeIdx, int Dir), int>();

        void Accumulate(int neighborIdx, GraphEdgeKind edgeKind, int dirCode, string direction)
        {
            var owner = s.OwnerByMember[neighborIdx];
            var rolledIdx = owner != -1 ? owner : neighborIdx;
            var key = (rolledIdx, dirCode);

            if (!indexByKey.TryGetValue(key, out var idx))
            {
                idx = entries.Count;
                indexByKey[key] = idx;
                entries.Add((rolledIdx, direction, new Dictionary<string, int>(StringComparer.Ordinal)));
            }

            var edgeType = edgeKind.ToEdgeType();
            var kinds = entries[idx].EdgeKinds;
            kinds[edgeType] = kinds.TryGetValue(edgeType, out var count) ? count + 1 : 1;
        }

        foreach (var scopeIdx in scope)
        {
            ct.ThrowIfCancellationRequested();
            var start = s.OutOffsets[scopeIdx];
            var end = s.OutOffsets[scopeIdx + 1];
            for (var i = start; i < end; i++)
            {
                var edge = s.OutEdges[i];
                if (edge.Kind == GraphEdgeKind.Contains || scopeSet.Contains(edge.Target))
                    continue;

                Accumulate(edge.Target, edge.Kind, 0, "out");
            }
        }

        foreach (var scopeIdx in scope)
        {
            ct.ThrowIfCancellationRequested();
            var start = s.InOffsets[scopeIdx];
            var end = s.InOffsets[scopeIdx + 1];
            for (var i = start; i < end; i++)
            {
                var edge = s.InEdges[i];
                if (edge.Kind == GraphEdgeKind.Contains || scopeSet.Contains(edge.Target))
                    continue;

                Accumulate(edge.Target, edge.Kind, 1, "in");
            }
        }

        var result = new List<GraphNeighbor>(entries.Count);
        foreach (var entry in entries)
        {
            var node = s.Nodes[entry.NodeIdx];
            result.Add(new GraphNeighbor(node.Id, node.Kind, entry.Direction, entry.EdgeKinds, node.File));
        }

        return result;
    }

    /// <summary>
    /// Impact-specific backward traversal: seeds the BFS with the start node, its members
    /// (via outbound <c>CONTAINS</c> edges), and any interfaces it implements (via outbound
    /// <c>IMPLEMENTS</c> edges) plus their members. Then follows inbound edges whose type is
    /// in <paramref name="edgeTypes"/>. Member nodes reached during traversal are rolled up to
    /// their declaring type via the member's inbound <c>CONTAINS</c> edge. Interface bridging
    /// is applied continuously — whenever a concrete class is dequeued, its implemented interfaces
    /// (and their members) are fed back into the traversal, guarded by the shared visited set.
    /// Seed nodes and all bridged interfaces/members are excluded from the result.
    /// Returns type IDs in BFS first-visit order, deduplicated.
    /// </summary>
    public IReadOnlyList<string> ImpactBackward(
        string nodeId,
        IReadOnlySet<string> edgeTypes,
        CancellationToken ct = default)
    {
        var s = _state;
        if (!s.NodeIndexById.TryGetValue(nodeId, out var startIdx))
            return [];

        var edgeMask = GraphEdgeKindExtensions.ToBitMask(edgeTypes);
        var nodeCount = s.Nodes.Length;
        var seedIds = new bool[nodeCount];
        var visited = new bool[nodeCount];
        var reportedTypes = new bool[nodeCount];
        var queue = new Queue<int>();
        var result = new List<string>();

        void EnqueueSeed(int idx)
        {
            seedIds[idx] = true;
            if (!visited[idx])
            {
                visited[idx] = true;
                queue.Enqueue(idx);
            }
        }

        void EnqueueContainedSeeds(int typeIdx)
        {
            var start = s.OutOffsets[typeIdx];
            var end = s.OutOffsets[typeIdx + 1];
            for (var i = start; i < end; i++)
            {
                var edge = s.OutEdges[i];
                if (edge.Kind == GraphEdgeKind.Contains && s.OwnerByMember[edge.Target] == typeIdx)
                    EnqueueSeed(edge.Target);
            }
        }

        EnqueueSeed(startIdx);
        EnqueueContainedSeeds(startIdx);

        var startOutBegin = s.OutOffsets[startIdx];
        var startOutEnd = s.OutOffsets[startIdx + 1];
        for (var i = startOutBegin; i < startOutEnd; i++)
        {
            var edge = s.OutEdges[i];
            if (edge.Kind == GraphEdgeKind.Implements)
            {
                EnqueueSeed(edge.Target);
                EnqueueContainedSeeds(edge.Target);
            }
        }

        void Record(int reportIdx)
        {
            if (!seedIds[reportIdx] && !reportedTypes[reportIdx])
            {
                reportedTypes[reportIdx] = true;
                result.Add(s.Nodes[reportIdx].Id);
            }
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            ct.ThrowIfCancellationRequested();

            var outStart = s.OutOffsets[current];
            var outEnd = s.OutOffsets[current + 1];
            for (var i = outStart; i < outEnd; i++)
            {
                var edge = s.OutEdges[i];
                if (edge.Kind != GraphEdgeKind.Implements)
                    continue;

                var iface = edge.Target;
                if (visited[iface])
                    continue;

                visited[iface] = true;
                queue.Enqueue(iface);
                seedIds[iface] = true;

                var ifaceOutStart = s.OutOffsets[iface];
                var ifaceOutEnd = s.OutOffsets[iface + 1];
                for (var j = ifaceOutStart; j < ifaceOutEnd; j++)
                {
                    var memberEdge = s.OutEdges[j];
                    if (memberEdge.Kind == GraphEdgeKind.Contains &&
                        s.OwnerByMember[memberEdge.Target] == iface &&
                        !visited[memberEdge.Target])
                    {
                        visited[memberEdge.Target] = true;
                        queue.Enqueue(memberEdge.Target);
                        seedIds[memberEdge.Target] = true;
                    }
                }
            }

            var inStart = s.InOffsets[current];
            var inEnd = s.InOffsets[current + 1];
            for (var i = inStart; i < inEnd; i++)
            {
                var edge = s.InEdges[i];
                if (edge.Kind != GraphEdgeKind.Implements)
                    continue;

                var implementor = edge.Target;
                if (visited[implementor])
                    continue;

                visited[implementor] = true;
                queue.Enqueue(implementor);

                var owner = s.OwnerByMember[implementor];
                Record(owner != -1 ? owner : implementor);
            }

            for (var i = inStart; i < inEnd; i++)
            {
                var edge = s.InEdges[i];
                if ((edgeMask & (1 << (int)edge.Kind)) == 0)
                    continue;

                var caller = edge.Target;
                if (visited[caller])
                    continue;

                visited[caller] = true;
                queue.Enqueue(caller);

                var owner = s.OwnerByMember[caller];
                var reportIdx = owner != -1 ? owner : caller;
                Record(reportIdx);

                if (owner != -1 && !visited[owner])
                {
                    visited[owner] = true;
                    queue.Enqueue(owner);
                }
            }
        }

        return result;
    }

    private static void AppendContainedMembers(State state, int typeIdx, List<int> destination)
    {
        var start = state.OutOffsets[typeIdx];
        var end = state.OutOffsets[typeIdx + 1];
        for (var i = start; i < end; i++)
        {
            var edge = state.OutEdges[i];
            if (edge.Kind == GraphEdgeKind.Contains && state.OwnerByMember[edge.Target] == typeIdx)
                destination.Add(edge.Target);
        }
    }

    /// <summary>
    /// Returns the ordered node IDs forming the directed shortest path from source to target
    /// (inclusive of both endpoints). Returns empty if no path exists.
    /// </summary>
    public IReadOnlyList<string> ShortestPath(string sourceId, string targetId, CancellationToken ct = default)
    {
        var s = _state;
        if (!s.NodeIndexById.TryGetValue(sourceId, out var sourceIdx) ||
            !s.NodeIndexById.TryGetValue(targetId, out var targetIdx))
            return [];

        if (sourceIdx == targetIdx)
            return [sourceId];

        var nodeCount = s.Nodes.Length;
        var visited = new bool[nodeCount];
        var previous = new int[nodeCount];
        var queue = new Queue<int>();
        visited[sourceIdx] = true;
        queue.Enqueue(sourceIdx);

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = queue.Dequeue();

            var start = s.OutOffsets[current];
            var end = s.OutOffsets[current + 1];
            for (var i = start; i < end; i++)
            {
                var next = s.OutEdges[i].Target;
                if (visited[next])
                    continue;

                visited[next] = true;
                previous[next] = current;
                if (next == targetIdx)
                    return BuildPath(s.Nodes, sourceIdx, targetIdx, previous);

                queue.Enqueue(next);
            }
        }

        return [];
    }

    public GraphSearchResult Search(IReadOnlyList<string> queries, CancellationToken ct = default) =>
        _state.SearchIndex.Search(queries, SearchMatchLimit, ct);

    public string Serialize()
    {
        var s = _state;
        var payload = new GraphPayload(
            s.Revision,
            s.Baseline,
            s.Documents.Values
                .OrderBy(d => d.ProjectOrder)
                .ThenBy(d => d.DocumentOrder)
                .Select(d => new DocumentDto(d.ProjectKey, d.Path, d.Checksum, d.ProjectOrder, d.DocumentOrder, d.Nodes, d.Edges, d.Namespaces))
                .ToList());

        return JsonSerializer.Serialize(payload, AnalysisJson.Options);
    }

    /// <summary>
    /// Replaces the current in-memory graph with the one deserialized from <paramref name="json"/>.
    /// A payload without documents loads as an empty graph. On any throw the previous graph is left
    /// untouched.
    /// </summary>
    public void Deserialize(string json)
    {
        var payload = JsonSerializer.Deserialize<GraphPayload>(json, AnalysisJson.Options)
            ?? throw new JsonException("Graph payload deserialized to null.");

        if (payload.Documents is null || payload.Baseline is null)
        {
            _state = State.Empty;
            return;
        }

        var documents = payload.Documents
            .Select(d => new GraphDocumentRecord(d.Project, d.Path, d.Checksum, d.ProjectOrder, d.DocumentOrder, d.Nodes, d.Edges, d.Namespaces))
            .ToDictionary(d => d.Key);
        _state = new State(documents, payload.Revision, payload.Baseline);
    }

    private static IReadOnlyList<string> BuildPath(
        GraphNode[] nodes,
        int sourceIdx,
        int targetIdx,
        int[] previous)
    {
        var path = new List<string> { nodes[targetIdx].Id };
        var current = targetIdx;
        while (current != sourceIdx)
        {
            current = previous[current];
            path.Add(nodes[current].Id);
        }

        path.Reverse();
        return path;
    }

    private sealed record GraphPayload(
        string? Revision,
        GraphBaseline? Baseline,
        List<DocumentDto>? Documents);

    private sealed record DocumentDto(
        string Project,
        string Path,
        string Checksum,
        int ProjectOrder,
        int DocumentOrder,
        IReadOnlyList<GraphNode> Nodes,
        IReadOnlyList<GraphEdge> Edges,
        IReadOnlyList<string>? Namespaces = null);
}
