namespace ContextManager.Analysis.Graph;

internal enum GraphEdgeKind : byte
{
    Contains = 0,
    Implements = 1,
    Inherits = 2,
    Injects = 3,
    Calls = 4,
    Returns = 5,
    References = 6
}

internal static class GraphEdgeKindExtensions
{
    private static readonly string[] Names =
    [
        "CONTAINS",
        "IMPLEMENTS",
        "INHERITS",
        "INJECTS",
        "CALLS",
        "RETURNS",
        "REFERENCES"
    ];

    public static GraphEdgeKind Parse(string type) => TryParse(type, out var kind)
        ? kind
        : throw new ArgumentOutOfRangeException(nameof(type), type, "Unsupported graph edge kind.");

    public static bool TryParse(string type, out GraphEdgeKind kind)
    {
        switch (type)
        {
            case "CONTAINS":
                kind = GraphEdgeKind.Contains;
                return true;
            case "IMPLEMENTS":
                kind = GraphEdgeKind.Implements;
                return true;
            case "INHERITS":
                kind = GraphEdgeKind.Inherits;
                return true;
            case "INJECTS":
                kind = GraphEdgeKind.Injects;
                return true;
            case "CALLS":
                kind = GraphEdgeKind.Calls;
                return true;
            case "RETURNS":
                kind = GraphEdgeKind.Returns;
                return true;
            case "REFERENCES":
                kind = GraphEdgeKind.References;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    public static bool IsDefined(byte value) => value < Names.Length;

    public static string ToEdgeType(this GraphEdgeKind kind) => Names[(int)kind];

    public static byte ToBitMask(IReadOnlySet<string> edgeTypes)
    {
        byte mask = 0;
        foreach (var edgeType in edgeTypes)
        {
            if (TryParse(edgeType, out var kind))
                mask |= (byte)(1 << (int)kind);
        }

        return mask;
    }
}
