using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;

namespace ContextManager.Analysis.Graph;

internal static class NodeClassifier
{
    public const string MethodNodeKind = "Method";

    internal sealed class CompilationCache
    {
        private readonly ConcurrentDictionary<ISymbol, GraphNode?> _nodes = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentDictionary<SyntaxTree, string?> _treePaths = new();
        private readonly ConcurrentDictionary<ISymbol, bool> _isSource = new(SymbolEqualityComparer.Default);

        public string? GetFullPath(SyntaxTree tree) =>
            _treePaths.GetOrAdd(tree, static t => string.IsNullOrEmpty(t.FilePath) ? null : Path.GetFullPath(t.FilePath));

        public bool IsSourceSymbol(ISymbol symbol)
        {
            if (!symbol.DeclaringSyntaxReferences.IsEmpty)
                return true;

            var canonical = Canonicalize(symbol);
            return _isSource.GetOrAdd(canonical, static s =>
            {
                if (!s.DeclaringSyntaxReferences.IsEmpty)
                    return true;

                return s is IMethodSymbol { MethodKind: MethodKind.Constructor, ContainingType: { } constructedType }
                    && !Canonicalize(constructedType).DeclaringSyntaxReferences.IsEmpty;
            });
        }

        public GraphNode? GetOrCreateNode(ISymbol symbol, string? fallbackFilePath)
        {
            var canonical = Canonicalize(symbol);
            if (fallbackFilePath is null)
                return _nodes.GetOrAdd(canonical, s => CreateNode(s, null, this));

            var reference = canonical.DeclaringSyntaxReferences.FirstOrDefault()
                ?? canonical.ContainingType?.DeclaringSyntaxReferences.FirstOrDefault();
            if (reference is not null && !string.IsNullOrEmpty(reference.SyntaxTree.FilePath))
                return _nodes.GetOrAdd(canonical, s => CreateNode(s, null, this));

            return CreateNode(canonical, fallbackFilePath, this);
        }
    }

    public static string? ClassifyTypeKind(INamedTypeSymbol symbol) => symbol switch
    {
        { TypeKind: TypeKind.Interface } => "Interface",
        { IsRecord: true } => "Record",
        { TypeKind: TypeKind.Class } => "Class",
        { TypeKind: TypeKind.Struct } => "Class",
        _ => null
    };

    public static GraphNode? NodeFor(ISymbol symbol, string? fallbackFilePath = null, CompilationCache? cache = null) =>
        cache is not null
            ? cache.GetOrCreateNode(symbol, fallbackFilePath)
            : CreateNode(Canonicalize(symbol), fallbackFilePath, null);

    private static GraphNode? CreateNode(ISymbol canonical, string? fallbackFilePath, CompilationCache? cache)
    {
        var kind = canonical switch
        {
            INamedTypeSymbol named => ClassifyTypeKind(named),
            IMethodSymbol => MethodNodeKind,
            IPropertySymbol => "Property",
            _ => null
        };

        return kind is null ? null : new GraphNode(
            canonical.ToDisplayString(),
            kind,
            DeclaringFile(canonical, fallbackFilePath, cache),
            SearchName(canonical),
            canonical.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() : null);
    }

    private static string SearchName(ISymbol symbol) => symbol is IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } constructor
        ? constructor.ContainingType.Name
        : symbol.Name;

    private static string? DeclaringFile(ISymbol symbol, string? fallbackFilePath, CompilationCache? cache)
    {
        var reference = symbol.DeclaringSyntaxReferences.FirstOrDefault()
            ?? symbol.ContainingType?.DeclaringSyntaxReferences.FirstOrDefault();
        if (reference is not null)
        {
            var resolved = cache is not null
                ? cache.GetFullPath(reference.SyntaxTree)
                : string.IsNullOrEmpty(reference.SyntaxTree.FilePath) ? null : Path.GetFullPath(reference.SyntaxTree.FilePath);
            if (resolved is not null)
                return resolved;
        }

        return string.IsNullOrEmpty(fallbackFilePath) ? null : Path.GetFullPath(fallbackFilePath);
    }

    public static ISymbol Canonicalize(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { ReducedFrom: not null } method => method.ReducedFrom.OriginalDefinition,
        IMethodSymbol method => method.OriginalDefinition,
        IPropertySymbol property => property.OriginalDefinition,
        INamedTypeSymbol named => named.OriginalDefinition,
        _ => symbol
    };
}
