using ContextManager.Analysis.Extraction;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace ContextManager.Analysis.Graph;

public class EdgeExtractor
{
    public (IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges) Extract(
        SemanticModel model,
        CompilationUnitSyntax root,
        CancellationToken ct = default) =>
        Extract(model, root, new NodeClassifier.CompilationCache(), ct);

    internal (IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges) Extract(
        SemanticModel model,
        CompilationUnitSyntax root,
        NodeClassifier.CompilationCache cache,
        CancellationToken ct = default)
    {
        var contribution = new Contribution();
        var fallbackFilePath = cache.GetFullPath(root.SyntaxTree);

        foreach (var typeDecl in root.DescendantNodes().OfType<TypeDeclarationSyntax>())
        {
            if (model.GetDeclaredSymbol(typeDecl, ct) is not INamedTypeSymbol typeSymbol
                || NodeClassifier.NodeFor(typeSymbol, fallbackFilePath, cache) is not { } sourceNode)
                continue;

            contribution.Declare(sourceNode);

            if (typeDecl.BaseList is not null)
            {
                foreach (var baseTypeSyntax in typeDecl.BaseList.Types.OfType<SimpleBaseTypeSyntax>())
                {
                    if (model.GetTypeInfo(baseTypeSyntax.Type, ct).Type is not INamedTypeSymbol baseSymbol || !cache.IsSourceSymbol(baseSymbol))
                        continue;

                    var edgeType = baseSymbol.TypeKind == TypeKind.Interface ? "IMPLEMENTS" : "INHERITS";
                    EmitTypeEdge(baseSymbol, sourceNode, edgeType, contribution, cache);
                }
            }

            if (ConstructorParameterLocator.Locate(typeDecl) is { } ctorParameters)
            {
                foreach (var param in ctorParameters)
                {
                    if (param.Type is not null)
                        EmitTypeEdge(model.GetTypeInfo(param.Type, ct).Type, sourceNode, "INJECTS", contribution, cache);
                }
            }

            foreach (var constructor in typeSymbol.InstanceConstructors)
                Contain(sourceNode, NodeClassifier.NodeFor(constructor, cache: cache), contribution);

            foreach (var (positionalProperty, parameterType) in PositionalProperties(model, typeDecl, typeSymbol, ct))
            {
                Contain(sourceNode, NodeClassifier.NodeFor(positionalProperty, cache: cache), contribution);
                EmitTypeEdge(model.GetTypeInfo(parameterType, ct).Type, sourceNode, "REFERENCES", contribution, cache);
            }

            foreach (var memberDecl in typeDecl.Members)
            {
                switch (memberDecl)
                {
                    case MethodDeclarationSyntax methodDecl:
                    {
                        var methodSymbol = model.GetDeclaredSymbol(methodDecl, ct);
                        var methodNode = methodSymbol is not null ? NodeClassifier.NodeFor(methodSymbol, cache: cache) : null;
                        Contain(sourceNode, methodNode, contribution);

                        var returnType = model.GetTypeInfo(methodDecl.ReturnType, ct).Type;
                        EmitTypeEdge(returnType, sourceNode, "REFERENCES", contribution, cache);
                        foreach (var param in methodDecl.ParameterList.Parameters)
                        {
                            if (param.Type is not null)
                                EmitTypeEdge(model.GetTypeInfo(param.Type, ct).Type, sourceNode, "REFERENCES", contribution, cache);
                        }

                        if (methodNode is not null)
                        {
                            EmitTypeEdge(returnType, methodNode, "RETURNS", contribution, cache);
                            EmitCallsFromBody(model, methodDecl.Body ?? (SyntaxNode?)methodDecl.ExpressionBody, methodNode, contribution, cache, ct);
                        }
                        break;
                    }
                    case PropertyDeclarationSyntax propertyDecl:
                    {
                        var propertySymbol = model.GetDeclaredSymbol(propertyDecl, ct);
                        var propertyNode = propertySymbol is not null ? NodeClassifier.NodeFor(propertySymbol, cache: cache) : null;
                        Contain(sourceNode, propertyNode, contribution);

                        EmitTypeEdge(model.GetTypeInfo(propertyDecl.Type, ct).Type, sourceNode, "REFERENCES", contribution, cache);

                        if (propertyNode is not null)
                        {
                            EmitCallsFromBody(model, propertyDecl.ExpressionBody, propertyNode, contribution, cache, ct);
                            EmitCallsFromBody(model, propertyDecl.Initializer, propertyNode, contribution, cache, ct);
                            if (propertyDecl.AccessorList is { } accessorList)
                            {
                                foreach (var accessor in accessorList.Accessors)
                                    EmitCallsFromBody(model, accessor.Body ?? (SyntaxNode?)accessor.ExpressionBody, propertyNode, contribution, cache, ct);
                            }
                        }
                        break;
                    }
                    case FieldDeclarationSyntax fieldDecl:
                        EmitTypeEdge(model.GetTypeInfo(fieldDecl.Declaration.Type, ct).Type, sourceNode, "REFERENCES", contribution, cache);
                        foreach (var variable in fieldDecl.Declaration.Variables)
                            EmitCallsFromBody(model, variable.Initializer, sourceNode, contribution, cache, ct);
                        break;
                    case ConstructorDeclarationSyntax constructorDecl:
                        EmitCallsFromBody(model, constructorDecl.Body ?? (SyntaxNode?)constructorDecl.ExpressionBody, sourceNode, contribution, cache, ct);
                        break;
                }
            }
        }

        EmitTopLevelStatements(model, root, fallbackFilePath, contribution, cache, ct);

        return (contribution.Nodes, contribution.Edges);
    }

    private sealed class Contribution
    {
        private readonly HashSet<string> _nodeIds = new(StringComparer.Ordinal);
        private readonly HashSet<(string From, string To, string Type)> _edgeKeys = [];

        public List<GraphNode> Nodes { get; } = [];
        public List<GraphEdge> Edges { get; } = [];

        public void Declare(GraphNode node)
        {
            if (_nodeIds.Add(node.Id))
                Nodes.Add(node);
        }

        public void Add(GraphNode source, GraphNode target, string type)
        {
            if (_edgeKeys.Add((source.Id, target.Id, type)))
                Edges.Add(new GraphEdge(source, target, type));
        }
    }

    private static void Contain(GraphNode type, GraphNode? member, Contribution contribution)
    {
        if (member is null)
            return;

        contribution.Declare(member);
        contribution.Add(type, member, "CONTAINS");
    }

    private static IEnumerable<(IPropertySymbol Property, TypeSyntax Type)> PositionalProperties(
        SemanticModel model,
        TypeDeclarationSyntax typeDecl,
        INamedTypeSymbol typeSymbol,
        CancellationToken ct)
    {
        if (typeDecl is not RecordDeclarationSyntax { ParameterList: { } parameterList })
            yield break;

        foreach (var parameter in parameterList.Parameters)
        {
            if (parameter.Type is null || model.GetDeclaredSymbol(parameter, ct) is not { } parameterSymbol)
                continue;

            var property = typeSymbol.GetMembers(parameterSymbol.Name)
                .OfType<IPropertySymbol>()
                .FirstOrDefault(p => p.DeclaringSyntaxReferences.Any(r => r.GetSyntax(ct) == parameter));
            if (property is not null)
                yield return (property, parameter.Type);
        }
    }

    private static void EmitTopLevelStatements(
        SemanticModel model,
        CompilationUnitSyntax root,
        string? fallbackFilePath,
        Contribution contribution,
        NodeClassifier.CompilationCache cache,
        CancellationToken ct)
    {
        if (!root.Members.OfType<GlobalStatementSyntax>().Any()
            || model.GetDeclaredSymbol(root, ct) is not IMethodSymbol entryPoint
            || NodeClassifier.NodeFor(entryPoint.ContainingType, fallbackFilePath, cache) is not { } programNode)
            return;

        var parameters = string.Join(", ", entryPoint.Parameters.Select(p => p.Type.ToDisplayString()));
        var entryPointNode = new GraphNode($"{programNode.Id}.{entryPoint.MetadataName}({parameters})", NodeClassifier.MethodNodeKind, programNode.File,
            entryPoint.Name, programNode.Namespace);

        contribution.Declare(programNode);
        Contain(programNode, entryPointNode, contribution);
        foreach (var statement in root.Members.OfType<GlobalStatementSyntax>())
            EmitCallsFromBody(model, statement, entryPointNode, contribution, cache, ct);
    }

    private static void EmitTypeEdge(
        ITypeSymbol? typeSymbol,
        GraphNode sourceNode,
        string edgeType,
        Contribution contribution,
        NodeClassifier.CompilationCache cache)
    {
        switch (typeSymbol)
        {
            case null:
                return;
            case IArrayTypeSymbol array:
                EmitTypeEdge(array.ElementType, sourceNode, edgeType, contribution, cache);
                return;
            case INamedTypeSymbol { IsGenericType: true } named
                when !named.OriginalDefinition.Equals(named, SymbolEqualityComparer.Default):
                if (cache.IsSourceSymbol(named.OriginalDefinition) && NodeClassifier.NodeFor(named.OriginalDefinition, cache: cache) is { } definitionNode)
                    contribution.Add(sourceNode, definitionNode, edgeType);

                foreach (var typeArg in named.TypeArguments)
                    EmitTypeEdge(typeArg, sourceNode, edgeType == "RETURNS" ? "RETURNS" : "REFERENCES", contribution, cache);
                return;
            default:
                if (cache.IsSourceSymbol(typeSymbol) && NodeClassifier.NodeFor(typeSymbol, cache: cache) is { } targetNode)
                    contribution.Add(sourceNode, targetNode, edgeType);
                return;
        }
    }

    private static void EmitCallsFromBody(
        SemanticModel model,
        SyntaxNode? body,
        GraphNode sourceNode,
        Contribution contribution,
        NodeClassifier.CompilationCache cache,
        CancellationToken ct)
    {
        if (body is null)
            return;

        foreach (var node in body.DescendantNodesAndSelf())
        {
            if (TestedType(model, node, ct) is { } testedType)
                EmitTypeEdge(model.GetTypeInfo(testedType, ct).Type, sourceNode, "REFERENCES", contribution, cache);

            switch (node)
            {
                case InvocationExpressionSyntax or BaseObjectCreationExpressionSyntax:
                    if (model.GetSymbolInfo(node, ct).Symbol is IMethodSymbol invokedSymbol)
                        EmitCall(invokedSymbol, sourceNode, contribution, cache);
                    break;
                case SimpleNameSyntax name:
                    switch (model.GetSymbolInfo(name, ct).Symbol)
                    {
                        case IMethodSymbol referencedMethod:
                            EmitCall(referencedMethod, sourceNode, contribution, cache);
                            break;
                        case IPropertySymbol property when cache.IsSourceSymbol(property) && NodeClassifier.NodeFor(property, cache: cache) is { } propertyNode:
                            contribution.Add(sourceNode, propertyNode, "REFERENCES");
                            break;
                    }
                    break;
            }
        }
    }

    private static TypeSyntax? TestedType(SemanticModel model, SyntaxNode node, CancellationToken ct) => node switch
    {
        ConstantPatternSyntax { Expression: TypeSyntax constantType } when model.GetSymbolInfo(constantType, ct).Symbol is ITypeSymbol => constantType,
        CaseSwitchLabelSyntax { Value: TypeSyntax labelType } when model.GetSymbolInfo(labelType, ct).Symbol is ITypeSymbol => labelType,
        DeclarationPatternSyntax declaration => declaration.Type,
        TypePatternSyntax typePattern => typePattern.Type,
        RecursivePatternSyntax { Type: { } recursiveType } => recursiveType,
        BinaryExpressionSyntax { Right: TypeSyntax isType } binary when binary.IsKind(SyntaxKind.IsExpression) => isType,
        TypeOfExpressionSyntax typeOf => typeOf.Type,
        _ => null,
    };

    private static void EmitCall(
        IMethodSymbol invokedSymbol,
        GraphNode sourceNode,
        Contribution contribution,
        NodeClassifier.CompilationCache cache)
    {
        if (invokedSymbol.MethodKind != MethodKind.LocalFunction
            && cache.IsSourceSymbol(invokedSymbol)
            && NodeClassifier.NodeFor(invokedSymbol, cache: cache) is { } invokedNode)
            contribution.Add(sourceNode, invokedNode, "CALLS");

        foreach (var typeArgument in invokedSymbol.TypeArguments)
            EmitTypeEdge(typeArgument, sourceNode, "REFERENCES", contribution, cache);

        if (invokedSymbol.ContainingType is { IsGenericType: true } containingType)
        {
            foreach (var typeArgument in containingType.TypeArguments)
                EmitTypeEdge(typeArgument, sourceNode, "REFERENCES", contribution, cache);
        }
    }
}
