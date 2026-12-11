using System.Text;

namespace ContextManager.Analysis.Graph;

internal static class GraphBinaryCodec
{
    private const byte Magic0 = (byte)'C';
    private const byte Magic1 = (byte)'M';
    private const byte Magic2 = (byte)'G';
    private const byte Magic3 = (byte)'B';
    private const int FormatVersion = 1;

    private const byte TrackedExtractedFlag = 1 << 0;
    private const byte TrackedHasLengthFlag = 1 << 1;
    private const byte TrackedHasTicksFlag = 1 << 2;

    private readonly record struct NodeKey(int IdIdx, int KindIdx, int FileIdx, int NameIdx, int NamespaceIdx);

    internal readonly record struct DecodedGraph(
        string? Revision,
        GraphBaseline? Baseline,
        IReadOnlyDictionary<(string ProjectKey, string Path), GraphDocumentRecord> Documents);

    public static void Write(
        Stream stream,
        string? revision,
        GraphBaseline? baseline,
        IEnumerable<GraphDocumentRecord> documents)
    {
        var orderedDocuments = documents
            .OrderBy(d => d.ProjectOrder)
            .ThenBy(d => d.DocumentOrder)
            .ToList();

        var stringIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var stringPool = new List<string>();

        int InternString(string s)
        {
            if (!stringIndex.TryGetValue(s, out var idx))
            {
                idx = stringPool.Count;
                stringIndex[s] = idx;
                stringPool.Add(s);
            }

            return idx;
        }

        int InternNullableString(string? s) => s is null ? -1 : InternString(s);

        var nodeIndex = new Dictionary<NodeKey, int>();
        var nodePool = new List<NodeKey>();

        int InternNode(GraphNode node)
        {
            var key = new NodeKey(
                InternString(node.Id),
                InternString(node.Kind),
                InternNullableString(node.File),
                InternNullableString(node.Name),
                InternNullableString(node.Namespace));

            if (!nodeIndex.TryGetValue(key, out var idx))
            {
                idx = nodePool.Count;
                nodeIndex[key] = idx;
                nodePool.Add(key);
            }

            return idx;
        }

        var revisionIdx = InternNullableString(revision);

        EncodedBaseline? encodedBaseline = null;
        if (baseline is not null)
        {
            var encodedProjects = new EncodedProject[baseline.Projects.Count];
            for (var i = 0; i < baseline.Projects.Count; i++)
            {
                var project = baseline.Projects[i];
                encodedProjects[i] = new EncodedProject(
                    InternString(project.Key),
                    InternString(project.FilePath),
                    InternString(project.Language),
                    project.Loaded,
                    InternString(project.Fingerprint),
                    InternStringList(project.ProjectReferences),
                    EncodeTrackedFiles(project.Documents),
                    EncodeTrackedFiles(project.AdditionalFiles));
            }

            encodedBaseline = new EncodedBaseline(
                InternString(baseline.SolutionPath),
                baseline.HasWorkspaceFailures,
                encodedProjects,
                EncodeTrackedFiles(baseline.Inputs),
                InternStringList(baseline.CandidateFiles),
                baseline.SourceRoots is null ? null : InternStringList(baseline.SourceRoots));
        }

        var encodedDocuments = new EncodedDocument[orderedDocuments.Count];
        for (var i = 0; i < orderedDocuments.Count; i++)
        {
            var doc = orderedDocuments[i];
            var docNodes = new int[doc.Nodes.Count];
            for (var j = 0; j < doc.Nodes.Count; j++)
                docNodes[j] = InternNode(doc.Nodes[j]);

            var docEdges = new EncodedEdge[doc.Edges.Count];
            for (var j = 0; j < doc.Edges.Count; j++)
            {
                var edge = doc.Edges[j];
                docEdges[j] = new EncodedEdge(
                    InternNode(edge.Source),
                    InternNode(edge.Target),
                    (byte)GraphEdgeKindExtensions.Parse(edge.Type));
            }

            encodedDocuments[i] = new EncodedDocument(
                InternString(doc.ProjectKey),
                InternString(doc.Path),
                InternString(doc.Checksum),
                doc.ProjectOrder,
                doc.DocumentOrder,
                doc.Namespaces is null ? null : InternStringList(doc.Namespaces),
                docNodes,
                docEdges);
        }

        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);

        // Header
        writer.Write(Magic0);
        writer.Write(Magic1);
        writer.Write(Magic2);
        writer.Write(Magic3);
        writer.Write(FormatVersion);

        // String pool
        writer.Write(stringPool.Count);
        foreach (var s in stringPool)
            writer.Write(s);

        // Value-interned node record pool
        writer.Write(nodePool.Count);
        foreach (var node in nodePool)
        {
            writer.Write(node.IdIdx);
            writer.Write(node.KindIdx);
            writer.Write(node.FileIdx);
            writer.Write(node.NameIdx);
            writer.Write(node.NamespaceIdx);
        }

        // Revision + baseline
        writer.Write(revisionIdx);
        if (encodedBaseline is null)
        {
            writer.Write((byte)0);
        }
        else
        {
            writer.Write((byte)1);
            writer.Write(encodedBaseline.SolutionPathIdx);
            writer.Write(encodedBaseline.HasWorkspaceFailures ? (byte)1 : (byte)0);

            writer.Write(encodedBaseline.Projects.Length);
            foreach (var project in encodedBaseline.Projects)
            {
                writer.Write(project.KeyIdx);
                writer.Write(project.FilePathIdx);
                writer.Write(project.LanguageIdx);
                writer.Write(project.Loaded ? (byte)1 : (byte)0);
                writer.Write(project.FingerprintIdx);
                WriteIntArray(writer, project.ProjectReferenceIndices);
                WriteTrackedFiles(writer, project.Documents);
                WriteTrackedFiles(writer, project.AdditionalFiles);
            }

            WriteTrackedFiles(writer, encodedBaseline.Inputs);
            WriteIntArray(writer, encodedBaseline.CandidateFileIndices);
            WriteNullableIntArray(writer, encodedBaseline.SourceRootIndices);
        }

        // Documents
        writer.Write(encodedDocuments.Length);
        foreach (var doc in encodedDocuments)
        {
            writer.Write(doc.ProjectKeyIdx);
            writer.Write(doc.PathIdx);
            writer.Write(doc.ChecksumIdx);
            writer.Write(doc.ProjectOrder);
            writer.Write(doc.DocumentOrder);
            WriteNullableIntArray(writer, doc.NamespaceIndices);
            WriteIntArray(writer, doc.NodeIndices);

            writer.Write(doc.Edges.Length);
            foreach (var edge in doc.Edges)
            {
                writer.Write(edge.SourceNodeIdx);
                writer.Write(edge.TargetNodeIdx);
                writer.Write(edge.Kind);
            }
        }

        writer.Flush();

        int[] InternStringList(IReadOnlyList<string> list)
        {
            var result = new int[list.Count];
            for (var i = 0; i < list.Count; i++)
                result[i] = InternString(list[i]);
            return result;
        }

        EncodedTrackedFile[] EncodeTrackedFiles(IReadOnlyList<GraphTrackedFile> files)
        {
            var result = new EncodedTrackedFile[files.Count];
            for (var i = 0; i < files.Count; i++)
            {
                var f = files[i];
                result[i] = new EncodedTrackedFile(
                    InternString(f.Path),
                    InternString(f.Checksum),
                    f.Extracted,
                    f.Length,
                    f.LastWriteTimeUtcTicks);
            }

            return result;
        }
    }

    public static DecodedGraph Read(Stream stream)
    {
        try
        {
            using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);

            if (reader.ReadByte() != Magic0 ||
                reader.ReadByte() != Magic1 ||
                reader.ReadByte() != Magic2 ||
                reader.ReadByte() != Magic3)
                throw new InvalidDataException("Invalid graph binary magic header.");

            var version = reader.ReadInt32();
            if (version != FormatVersion)
                throw new InvalidDataException($"Unsupported graph binary version: {version}.");

            var stringCount = ReadValidatedCount(reader, stream, minBytesPerElement: 1);
            var stringPool = new string[stringCount];
            for (var i = 0; i < stringCount; i++)
                stringPool[i] = ReadValidatedString(reader, stream);

            var nodeCount = ReadValidatedCount(reader, stream, minBytesPerElement: 20);
            var nodePool = new GraphNode[nodeCount];
            for (var i = 0; i < nodeCount; i++)
            {
                var id = ReadRequiredString(reader, stringPool);
                var kind = ReadRequiredString(reader, stringPool);
                var file = ReadNullableString(reader, stringPool);
                var name = ReadNullableString(reader, stringPool);
                var ns = ReadNullableString(reader, stringPool);
                nodePool[i] = new GraphNode(id, kind, file, name, ns);
            }

            var revision = ReadNullableString(reader, stringPool);
            var hasBaseline = ReadBoolByte(reader);

            GraphBaseline? baseline = null;
            if (hasBaseline)
            {
                var solutionPath = ReadRequiredString(reader, stringPool);
                var hasWorkspaceFailures = ReadBoolByte(reader);

                var projectCount = ReadValidatedCount(reader, stream, minBytesPerElement: 29);
                var projects = new List<GraphProjectState>(projectCount);
                for (var i = 0; i < projectCount; i++)
                {
                    var key = ReadRequiredString(reader, stringPool);
                    var filePath = ReadRequiredString(reader, stringPool);
                    var language = ReadRequiredString(reader, stringPool);
                    var loaded = ReadBoolByte(reader);
                    var fingerprint = ReadRequiredString(reader, stringPool);
                    var projectRefs = ReadStringList(reader, stream, stringPool);
                    var docs = ReadTrackedFiles(reader, stream, stringPool);
                    var additional = ReadTrackedFiles(reader, stream, stringPool);
                    projects.Add(new GraphProjectState(key, filePath, language, loaded, fingerprint, projectRefs, docs, additional));
                }

                var inputs = ReadTrackedFiles(reader, stream, stringPool);
                var candidates = ReadStringList(reader, stream, stringPool);
                var sourceRoots = ReadNullableStringList(reader, stream, stringPool);
                baseline = new GraphBaseline(solutionPath, projects, inputs, candidates, hasWorkspaceFailures, sourceRoots);
            }

            var docCount = ReadValidatedCount(reader, stream, minBytesPerElement: 32);
            var documents = new Dictionary<(string ProjectKey, string Path), GraphDocumentRecord>(docCount);
            for (var i = 0; i < docCount; i++)
            {
                var projectKey = ReadRequiredString(reader, stringPool);
                var path = ReadRequiredString(reader, stringPool);
                var checksum = ReadRequiredString(reader, stringPool);
                var projectOrder = reader.ReadInt32();
                var documentOrder = reader.ReadInt32();
                var namespaces = ReadNullableStringList(reader, stream, stringPool);

                var docNodeCount = ReadValidatedCount(reader, stream, minBytesPerElement: 4);
                var docNodes = new GraphNode[docNodeCount];
                for (var j = 0; j < docNodeCount; j++)
                    docNodes[j] = ReadNode(reader, nodePool);

                var docEdgeCount = ReadValidatedCount(reader, stream, minBytesPerElement: 9);
                var docEdges = new GraphEdge[docEdgeCount];
                for (var j = 0; j < docEdgeCount; j++)
                {
                    var source = ReadNode(reader, nodePool);
                    var target = ReadNode(reader, nodePool);
                    var kindByte = reader.ReadByte();
                    if (!GraphEdgeKindExtensions.IsDefined(kindByte))
                        throw new InvalidDataException($"Invalid graph edge kind byte: {kindByte}.");

                    docEdges[j] = new GraphEdge(source, target, ((GraphEdgeKind)kindByte).ToEdgeType());
                }

                var record = new GraphDocumentRecord(
                    projectKey,
                    path,
                    checksum,
                    projectOrder,
                    documentOrder,
                    docNodes,
                    docEdges,
                    namespaces);
                documents[record.Key] = record;
            }

            return new DecodedGraph(revision, baseline, documents);
        }
        catch (Exception ex) when (ex is EndOfStreamException or FormatException)
        {
            throw new InvalidDataException("Corrupt or truncated graph binary.", ex);
        }
    }

    private static string ReadValidatedString(BinaryReader reader, Stream stream)
    {
        var byteLength = reader.Read7BitEncodedInt();
        if (byteLength < 0)
            throw new InvalidDataException($"Negative string length in graph binary: {byteLength}.");

        if (byteLength == 0)
            return string.Empty;

        if (stream.CanSeek && byteLength > stream.Length - stream.Position)
            throw new InvalidDataException($"String length {byteLength} exceeds remaining stream bytes.");

        var bytes = reader.ReadBytes(byteLength);
        if (bytes.Length != byteLength)
            throw new InvalidDataException("Unexpected end of stream while reading graph binary string.");

        return Encoding.UTF8.GetString(bytes);
    }

    private static void WriteIntArray(BinaryWriter writer, int[] values)
    {
        writer.Write(values.Length);
        foreach (var value in values)
            writer.Write(value);
    }

    private static void WriteNullableIntArray(BinaryWriter writer, int[]? values)
    {
        if (values is null)
        {
            writer.Write(-1);
            return;
        }

        WriteIntArray(writer, values);
    }

    private static void WriteTrackedFiles(BinaryWriter writer, EncodedTrackedFile[] files)
    {
        writer.Write(files.Length);
        foreach (var file in files)
        {
            writer.Write(file.PathIdx);
            writer.Write(file.ChecksumIdx);
            byte flags = 0;
            if (file.Extracted)
                flags |= TrackedExtractedFlag;
            if (file.Length.HasValue)
                flags |= TrackedHasLengthFlag;
            if (file.LastWriteTimeUtcTicks.HasValue)
                flags |= TrackedHasTicksFlag;

            writer.Write(flags);
            if (file.Length.HasValue)
                writer.Write(file.Length.Value);
            if (file.LastWriteTimeUtcTicks.HasValue)
                writer.Write(file.LastWriteTimeUtcTicks.Value);
        }
    }

    private static int ReadValidatedCount(BinaryReader reader, Stream stream, int minBytesPerElement)
    {
        var count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException($"Negative count in graph binary: {count}.");

        if (stream.CanSeek && (long)count * minBytesPerElement > stream.Length - stream.Position)
            throw new InvalidDataException($"Count {count} exceeds remaining stream bytes.");

        return count;
    }

    private static bool ReadBoolByte(BinaryReader reader) => reader.ReadByte() switch
    {
        0 => false,
        1 => true,
        var other => throw new InvalidDataException($"Invalid boolean byte in graph binary: {other}.")
    };

    private static string ReadRequiredString(BinaryReader reader, string[] pool)
    {
        var idx = reader.ReadInt32();
        if ((uint)idx >= (uint)pool.Length)
            throw new InvalidDataException($"String pool index out of range: {idx}.");

        return pool[idx];
    }

    private static string? ReadNullableString(BinaryReader reader, string[] pool)
    {
        var idx = reader.ReadInt32();
        if (idx == -1)
            return null;

        if ((uint)idx >= (uint)pool.Length)
            throw new InvalidDataException($"String pool index out of range: {idx}.");

        return pool[idx];
    }

    private static GraphNode ReadNode(BinaryReader reader, GraphNode[] pool)
    {
        var idx = reader.ReadInt32();
        if ((uint)idx >= (uint)pool.Length)
            throw new InvalidDataException($"Node pool index out of range: {idx}.");

        return pool[idx];
    }

    private static List<string> ReadStringList(BinaryReader reader, Stream stream, string[] pool)
    {
        var count = ReadValidatedCount(reader, stream, minBytesPerElement: 4);
        var list = new List<string>(count);
        for (var i = 0; i < count; i++)
            list.Add(ReadRequiredString(reader, pool));
        return list;
    }

    private static List<string>? ReadNullableStringList(BinaryReader reader, Stream stream, string[] pool)
    {
        var count = reader.ReadInt32();
        if (count == -1)
            return null;

        if (count < 0)
            throw new InvalidDataException($"Invalid nullable list count in graph binary: {count}.");

        if (stream.CanSeek && (long)count * 4 > stream.Length - stream.Position)
            throw new InvalidDataException($"Count {count} exceeds remaining stream bytes.");

        var list = new List<string>(count);
        for (var i = 0; i < count; i++)
            list.Add(ReadRequiredString(reader, pool));
        return list;
    }

    private static List<GraphTrackedFile> ReadTrackedFiles(BinaryReader reader, Stream stream, string[] pool)
    {
        var count = ReadValidatedCount(reader, stream, minBytesPerElement: 9);
        var list = new List<GraphTrackedFile>(count);
        for (var i = 0; i < count; i++)
        {
            var path = ReadRequiredString(reader, pool);
            var checksum = ReadRequiredString(reader, pool);
            var flags = reader.ReadByte();
            if ((flags & ~(TrackedExtractedFlag | TrackedHasLengthFlag | TrackedHasTicksFlag)) != 0)
                throw new InvalidDataException($"Invalid tracked file flags in graph binary: {flags}.");

            var extracted = (flags & TrackedExtractedFlag) != 0;
            long? length = (flags & TrackedHasLengthFlag) != 0 ? reader.ReadInt64() : null;
            long? ticks = (flags & TrackedHasTicksFlag) != 0 ? reader.ReadInt64() : null;
            list.Add(new GraphTrackedFile(path, checksum, extracted, length, ticks));
        }

        return list;
    }

    private readonly record struct EncodedEdge(int SourceNodeIdx, int TargetNodeIdx, byte Kind);

    private readonly record struct EncodedTrackedFile(
        int PathIdx,
        int ChecksumIdx,
        bool Extracted,
        long? Length,
        long? LastWriteTimeUtcTicks);

    private sealed record EncodedProject(
        int KeyIdx,
        int FilePathIdx,
        int LanguageIdx,
        bool Loaded,
        int FingerprintIdx,
        int[] ProjectReferenceIndices,
        EncodedTrackedFile[] Documents,
        EncodedTrackedFile[] AdditionalFiles);

    private sealed record EncodedBaseline(
        int SolutionPathIdx,
        bool HasWorkspaceFailures,
        EncodedProject[] Projects,
        EncodedTrackedFile[] Inputs,
        int[] CandidateFileIndices,
        int[]? SourceRootIndices);

    private sealed record EncodedDocument(
        int ProjectKeyIdx,
        int PathIdx,
        int ChecksumIdx,
        int ProjectOrder,
        int DocumentOrder,
        int[]? NamespaceIndices,
        int[] NodeIndices,
        EncodedEdge[] Edges);
}
