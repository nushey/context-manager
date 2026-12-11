using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ContextManager.Analysis.Graph;

public class GraphBuilder
{
    private readonly EdgeExtractor _edgeExtractor;

    public GraphBuilder(EdgeExtractor edgeExtractor)
    {
        _edgeExtractor = edgeExtractor;
    }

    /// <summary>
    /// Extracts the contribution of each selected document of an evaluated C# project (every
    /// document when <paramref name="selectedDocuments"/> is null). A document maps to null when it
    /// is a generated, obj, or bin source. When the project has no
    /// compilation, nothing is extracted and <see cref="GraphProjectExtraction.Loaded"/> is false.
    /// </summary>
    public async Task<GraphProjectExtraction> ExtractProjectAsync(
        Project project,
        string projectKey,
        int projectOrder,
        IReadOnlySet<DocumentId>? selectedDocuments,
        CancellationToken ct = default)
    {
        var compilation = await project.GetCompilationAsync(ct) as CSharpCompilation;

        var documents = new Dictionary<DocumentId, GraphDocumentRecord?>();
        if (compilation is null)
            return new GraphProjectExtraction(false, documents);

        var workItems = new List<(int DocumentOrder, DocumentId DocumentId, Document Document)>();
        for (var documentOrder = 0; documentOrder < project.DocumentIds.Count; documentOrder++)
        {
            ct.ThrowIfCancellationRequested();
            var documentId = project.DocumentIds[documentOrder];
            if (selectedDocuments is not null && !selectedDocuments.Contains(documentId))
                continue;

            workItems.Add((documentOrder, documentId, project.GetDocument(documentId)!));
        }

        if (workItems.Count == 0)
            return new GraphProjectExtraction(true, documents);

        var cache = new NodeClassifier.CompilationCache();
        var results = new GraphDocumentRecord?[workItems.Count];

        if (workItems.Count == 1)
        {
            var item = workItems[0];
            results[0] = await ExtractDocumentAsync(
                item.Document, compilation, projectKey, projectOrder, item.DocumentOrder, cache, ct);
        }
        else
        {
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Environment.ProcessorCount,
                CancellationToken = ct
            };
            await Parallel.ForEachAsync(
                Enumerable.Range(0, workItems.Count),
                options,
                async (i, token) =>
                {
                    var item = workItems[i];
                    results[i] = await ExtractDocumentAsync(
                        item.Document, compilation, projectKey, projectOrder, item.DocumentOrder, cache, token);
                });
        }

        for (var i = 0; i < workItems.Count; i++)
            documents[workItems[i].DocumentId] = results[i];

        return new GraphProjectExtraction(true, documents);
    }

    private async Task<GraphDocumentRecord?> ExtractDocumentAsync(
        Document document,
        CSharpCompilation compilation,
        string projectKey,
        int projectOrder,
        int documentOrder,
        NodeClassifier.CompilationCache cache,
        CancellationToken ct)
    {
        if (!IsSourceDocument(document.FilePath))
            return null;

        var syntaxTree = (await document.GetSyntaxTreeAsync(ct))!;
        var root = (CompilationUnitSyntax)await syntaxTree.GetRootAsync(ct);
        var text = await document.GetTextAsync(ct);
        var model = compilation.GetSemanticModel(syntaxTree);
        var (nodes, edges) = _edgeExtractor.Extract(model, root, cache, ct);
        var namespaces = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()
            .Select(n => model.GetDeclaredSymbol(n, ct))
            .OfType<INamespaceSymbol>()
            .Where(n => !n.IsGlobalNamespace)
            .Select(n => n.ToDisplayString())
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return new GraphDocumentRecord(
            projectKey,
            cache.GetFullPath(syntaxTree) ?? Path.GetFullPath(document.FilePath!),
            Convert.ToHexString(text.GetChecksum().AsSpan()),
            projectOrder,
            documentOrder,
            nodes,
            edges,
            namespaces);
    }

    internal static bool IsSourceDocument(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return false;

        var p = filePath.Replace('\\', '/');

        if (p.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase))
            return false;

        if (p.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            return false;

        if (p.Contains("/bin/", StringComparison.OrdinalIgnoreCase))
            return false;

        return true;
    }
}
