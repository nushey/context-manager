namespace ContextManager.Analysis.Graph;

internal sealed class GraphSearchIndex
{
    private readonly record struct FileEntry(string Path, IReadOnlyList<string> Namespaces);

    private readonly record struct SearchItem(int FileIndex, bool IsFile, string Name, string? NodeId);

    private readonly FileEntry[] _files;
    private readonly SearchItem[] _items;
    private readonly Dictionary<string, int[]> _exactByName;
    private readonly Dictionary<long, int[]> _trigrams;

    private GraphSearchIndex(
        FileEntry[] files,
        SearchItem[] items,
        Dictionary<string, int[]> exactByName,
        Dictionary<long, int[]> trigrams)
    {
        _files = files;
        _items = items;
        _exactByName = exactByName;
        _trigrams = trigrams;
    }

    public static GraphSearchIndex Build(IEnumerable<GraphDocumentRecord> documents, IReadOnlyList<GraphNode> nodes)
    {
        var fileIndexByPath = new Dictionary<string, int>(StringComparer.Ordinal);
        var fileBuilders = new List<(string Path, List<string> Namespaces, HashSet<string> NamespaceSet, List<GraphNode> Methods)>();

        void AddFile(string path, IReadOnlyList<string> namespaces)
        {
            if (!fileIndexByPath.TryGetValue(path, out var fileIdx))
            {
                fileIdx = fileBuilders.Count;
                fileIndexByPath[path] = fileIdx;
                fileBuilders.Add((path, [], new HashSet<string>(StringComparer.Ordinal), []));
            }

            var entry = fileBuilders[fileIdx];
            foreach (var ns in namespaces)
                if (entry.NamespaceSet.Add(ns))
                    entry.Namespaces.Add(ns);
        }

        foreach (var document in documents)
            AddFile(document.Path, document.Namespaces ?? []);

        foreach (var node in nodes)
        {
            if (node.File is not { } path)
                continue;

            AddFile(path, node.Namespace is { } ns ? [ns] : []);
            if (node.Kind == NodeClassifier.MethodNodeKind)
                fileBuilders[fileIndexByPath[path]].Methods.Add(node);
        }

        var files = new FileEntry[fileBuilders.Count];
        var itemCount = fileBuilders.Count;
        for (var i = 0; i < fileBuilders.Count; i++)
        {
            files[i] = new FileEntry(fileBuilders[i].Path, fileBuilders[i].Namespaces);
            itemCount += fileBuilders[i].Methods.Count;
        }

        var items = new SearchItem[itemCount];
        var exactBuilders = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var trigramBuilders = new Dictionary<long, List<int>>();
        var itemTrigrams = new HashSet<long>();
        var rank = 0;

        for (var fileIdx = 0; fileIdx < fileBuilders.Count; fileIdx++)
        {
            var builder = fileBuilders[fileIdx];
            var fileName = Path.GetFileNameWithoutExtension(builder.Path);
            IndexItem(rank++, new SearchItem(fileIdx, true, fileName, null));

            foreach (var method in builder.Methods)
                IndexItem(rank++, new SearchItem(fileIdx, false, method.Name ?? string.Empty, method.Id));
        }

        var exactByName = new Dictionary<string, int[]>(exactBuilders.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, ranks) in exactBuilders)
            exactByName[name] = ranks.ToArray();

        var trigrams = new Dictionary<long, int[]>(trigramBuilders.Count);
        foreach (var (gram, ranks) in trigramBuilders)
            trigrams[gram] = ranks.ToArray();

        return new GraphSearchIndex(files, items, exactByName, trigrams);

        void IndexItem(int itemRank, SearchItem item)
        {
            items[itemRank] = item;

            if (!exactBuilders.TryGetValue(item.Name, out var exactList))
                exactBuilders[item.Name] = exactList = [];
            exactList.Add(itemRank);

            var name = item.Name;
            if (name.Length < 3)
                return;

            itemTrigrams.Clear();
            var c0 = char.ToUpperInvariant(name[0]);
            var c1 = char.ToUpperInvariant(name[1]);
            for (var i = 2; i < name.Length; i++)
            {
                var c2 = char.ToUpperInvariant(name[i]);
                var key = PackTrigram(c0, c1, c2);
                if (itemTrigrams.Add(key))
                {
                    if (!trigramBuilders.TryGetValue(key, out var posting))
                        trigramBuilders[key] = posting = [];
                    posting.Add(itemRank);
                }

                c0 = c1;
                c1 = c2;
            }
        }
    }

    public GraphSearchResult Search(IReadOnlyList<string> queries, int matchLimit, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (queries.Count == 0 || _items.Length == 0)
            return new GraphSearchResult([], false);

        var uniqueQueries = new List<string>(queries.Count);
        var seenQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var query in queries)
        {
            if (seenQueries.Add(query))
                uniqueQueries.Add(query);
        }

        var selectedFileIndices = new List<int>();
        var selectedFilePositions = new Dictionary<int, int>();
        var selectedMethods = new List<List<GraphSearchMethod>>();
        var fileMatched = new List<bool>();
        var count = 0;

        // Pass 1: exact matches in ascending ItemRank order.
        var exactLists = new List<int[]>(uniqueQueries.Count);
        foreach (var query in uniqueQueries)
        {
            if (_exactByName.TryGetValue(query, out var ranks))
                exactLists.Add(ranks);
        }

        var exactRanks = MergeSortedUnique(exactLists);
        HashSet<int>? exactSet = exactRanks.Count > 0 ? new HashSet<int>(exactRanks) : null;

        foreach (var rank in exactRanks)
        {
            ct.ThrowIfCancellationRequested();
            if (count == matchLimit)
                return BuildResult(true);

            AddSelection(rank);
            count++;
        }

        // Pass 2: partial matches in ascending ItemRank order (excluding exact matches).
        var partialLists = new List<int[]>(uniqueQueries.Count);
        foreach (var query in uniqueQueries)
        {
            ct.ThrowIfCancellationRequested();
            var matches = FindPartialMatches(query, exactSet, ct);
            if (matches.Length > 0)
                partialLists.Add(matches);
        }

        var partialRanks = MergeSortedUnique(partialLists);
        foreach (var rank in partialRanks)
        {
            ct.ThrowIfCancellationRequested();
            if (count == matchLimit)
                return BuildResult(true);

            AddSelection(rank);
            count++;
        }

        return BuildResult(false);

        void AddSelection(int itemRank)
        {
            var item = _items[itemRank];
            if (!selectedFilePositions.TryGetValue(item.FileIndex, out var pos))
            {
                pos = selectedFileIndices.Count;
                selectedFilePositions[item.FileIndex] = pos;
                selectedFileIndices.Add(item.FileIndex);
                selectedMethods.Add([]);
                fileMatched.Add(false);
            }

            if (item.IsFile)
                fileMatched[pos] = true;
            else
                selectedMethods[pos].Add(new GraphSearchMethod(item.Name, item.NodeId!));
        }

        GraphSearchResult BuildResult(bool truncated)
        {
            var results = new List<GraphSearchFile>(selectedFileIndices.Count);
            for (var i = 0; i < selectedFileIndices.Count; i++)
            {
                var file = _files[selectedFileIndices[i]];
                results.Add(new GraphSearchFile(file.Path, file.Namespaces, fileMatched[i], selectedMethods[i]));
            }

            return new GraphSearchResult(results, truncated);
        }
    }

    private int[] FindPartialMatches(string query, HashSet<int>? exactSet, CancellationToken ct)
    {
        if (query.Length < 3)
        {
            var linear = new List<int>();
            for (var rank = 0; rank < _items.Length; rank++)
            {
                if ((rank & 0xFF) == 0)
                    ct.ThrowIfCancellationRequested();

                if (exactSet is not null && exactSet.Contains(rank))
                    continue;

                if (_items[rank].Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    linear.Add(rank);
            }

            return linear.ToArray();
        }

        var queryGrams = new HashSet<long>();
        var postings = new List<int[]>();
        var c0 = char.ToUpperInvariant(query[0]);
        var c1 = char.ToUpperInvariant(query[1]);
        for (var i = 2; i < query.Length; i++)
        {
            var c2 = char.ToUpperInvariant(query[i]);
            var key = PackTrigram(c0, c1, c2);
            if (queryGrams.Add(key))
            {
                if (!_trigrams.TryGetValue(key, out var posting))
                    return [];

                postings.Add(posting);
            }

            c0 = c1;
            c1 = c2;
        }

        postings.Sort(static (a, b) => a.Length.CompareTo(b.Length));
        var candidates = postings[0];
        for (var i = 1; i < postings.Count && candidates.Length > 0; i++)
            candidates = IntersectSorted(candidates, postings[i]);

        if (candidates.Length == 0)
            return [];

        var verified = new List<int>(candidates.Length);
        foreach (var rank in candidates)
        {
            if (exactSet is not null && exactSet.Contains(rank))
                continue;

            if (_items[rank].Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                verified.Add(rank);
        }

        return verified.ToArray();
    }

    private static int[] IntersectSorted(int[] a, int[] b)
    {
        var result = new List<int>(Math.Min(a.Length, b.Length));
        var i = 0;
        var j = 0;
        while (i < a.Length && j < b.Length)
        {
            var va = a[i];
            var vb = b[j];
            if (va == vb)
            {
                result.Add(va);
                i++;
                j++;
            }
            else if (va < vb)
            {
                i++;
            }
            else
            {
                j++;
            }
        }

        return result.ToArray();
    }

    private static List<int> MergeSortedUnique(List<int[]> lists)
    {
        if (lists.Count == 0)
            return [];

        if (lists.Count == 1)
            return [.. lists[0]];

        var merged = new List<int>(lists.Sum(static l => l.Length));
        foreach (var list in lists)
            merged.AddRange(list);

        merged.Sort();
        if (merged.Count <= 1)
            return merged;

        var write = 1;
        for (var read = 1; read < merged.Count; read++)
        {
            if (merged[read] != merged[write - 1])
                merged[write++] = merged[read];
        }

        if (write < merged.Count)
            merged.RemoveRange(write, merged.Count - write);

        return merged;
    }

    private static long PackTrigram(char c0, char c1, char c2) =>
        ((long)c0 << 32) | ((long)c1 << 16) | c2;
}
