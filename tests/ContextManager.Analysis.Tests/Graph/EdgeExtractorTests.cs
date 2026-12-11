using ContextManager.Analysis.Graph;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ContextManager.Analysis.Tests.Graph;

[TestClass]
public class EdgeExtractorTests
{
    private static string FixturePath(string name)
        => Path.Combine(
            AppDomain.CurrentDomain.BaseDirectory,
            "Fixtures",
            "GraphFixtures",
            name);

    private static readonly string SimpleServicePath = FixturePath("SimpleService.cs");
    private static readonly string ISimpleServicePath = FixturePath("ISimpleService.cs");
    private static readonly string PrimaryConstructorClassPath = FixturePath("PrimaryConstructorClass.cs");
    private static readonly string GenericConstructorClassPath = FixturePath("GenericConstructorClass.cs");
    private static readonly string TypeWithMembersPath = FixturePath("TypeWithMembers.cs");
    private static readonly string TypeWithReferencesPath = FixturePath("TypeWithReferences.cs");
    private static readonly string OpenGenericImplementationPath = FixturePath("OpenGenericImplementation.cs");
    private static readonly string RecordStructPath = FixturePath("RecordStruct.cs");
    private static readonly string GraphCorrectnessCasesPath = FixturePath("GraphCorrectnessCases.cs");
    private static readonly string TypeTestReferencesPath = FixturePath("TypeTestReferences.cs");

    private static (SemanticModel Model, CompilationUnitSyntax Root) ParseWithCompilation(
        string[] sourcePaths)
    {
        var trees = sourcePaths
            .Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p))
            .ToList();

        var compilation = CSharpCompilation.Create(
            assemblyName: "EdgeExtractorTest",
            syntaxTrees: trees);

        var primaryTree = trees[0];
        var model = compilation.GetSemanticModel(primaryTree);
        var root = (CompilationUnitSyntax)primaryTree.GetRoot();

        return (model, root);
    }

    private static EdgeExtractor CreateExtractor() => new();

    [TestMethod]
    public void SearchMetadata_PreservesFixtureMethodIdsAndTopLevelEntryPoint()
    {
        var (model, root) = ParseWithCompilation([FixturePath("SearchCases.cs")]);
        var nodes = CreateExtractor().Extract(model, root).Nodes;
        foreach (var declaration in root.DescendantNodes().OfType<MethodDeclarationSyntax>())
        {
            var symbol = model.GetDeclaredSymbol(declaration)!;
            var node = nodes.Single(n => n.Id == symbol.ToDisplayString());
            Assert.AreEqual(symbol.Name, node.Name);
            Assert.AreEqual(symbol.ContainingNamespace.ToDisplayString(), node.Namespace);
        }
        var (entryModel, entryRoot) = ParseWithCompilation([FixturePath("TopLevelProgram.cs")]);
        var entry = CreateExtractor().Extract(entryModel, entryRoot).Nodes.Single(n => n.Id == "Program.<Main>$(string[])");
        Assert.AreEqual(entryModel.GetDeclaredSymbol(entryRoot)!.Name, entry.Name);
        Assert.IsNull(entry.Namespace);
    }

    [TestMethod]
    public void Extract_SimpleServiceImplementsISimpleService_EmitsImplementsEdge()
    {
        var (model, root) = ParseWithCompilation([SimpleServicePath, ISimpleServicePath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var implementsEdge = edges.FirstOrDefault(e =>
            e.Type == "IMPLEMENTS" &&
            e.Source.Id.Contains("SimpleService") &&
            e.Target.Id.Contains("ISimpleService"));

        Assert.IsNotNull(implementsEdge,
            $"Expected IMPLEMENTS edge from SimpleService to ISimpleService. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
        Assert.AreEqual("Class", implementsEdge!.Source.Kind, "Source node kind should be Class");
        Assert.AreEqual("Interface", implementsEdge.Target.Kind, "Target node kind should be Interface");
    }

    [TestMethod]
    public void Extract_SimpleServiceInjectsISimpleService_EmitsInjectsEdge()
    {
        var (model, root) = ParseWithCompilation([SimpleServicePath, ISimpleServicePath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var injectsEdge = edges.FirstOrDefault(e =>
            e.Type == "INJECTS" &&
            e.Source.Id.Contains("SimpleService") &&
            e.Target.Id.Contains("ISimpleService"));

        Assert.IsNotNull(injectsEdge,
            $"Expected INJECTS edge from SimpleService to ISimpleService. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    [DataRow("Classify", "TypeTestFixtures.IShippingProvider")]
    [DataRow("IsPayment", "TypeTestFixtures.IPaymentProvider")]
    [DataRow("IsNotAudited", "TypeTestFixtures.IAuditedPlugin")]
    [DataRow("RepositoryDefinition", "TypeTestFixtures.IRepository<TEntity, TKey>")]
    [DataRow("IsTaxProvider", "TypeTestFixtures.ITaxProvider")]
    [DataRow("IsPickupBatch", "TypeTestFixtures.IPickupProvider")]
    [DataRow("IsMisc", "TypeTestFixtures.IMiscProvider")]
    public void Extract_TypeTestedInMethodBody_EmitsReferencesEdge(string method, string targetId)
    {
        var (model, root) = ParseWithCompilation([TypeTestReferencesPath]);

        var edges = CreateExtractor().Extract(model, root).Edges;

        Assert.IsTrue(
            HasMethodReference(edges, method, targetId),
            $"Expected REFERENCES edge from {method} to {targetId}. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    [DataRow("IsMissing")]
    [DataRow("IsMissingLabel")]
    public void Extract_ConstantTestedInMethodBody_EmitsNoReferencesEdgeToItsType(string method)
    {
        var (model, root) = ParseWithCompilation([TypeTestReferencesPath]);

        var edges = CreateExtractor().Extract(model, root).Edges;

        Assert.IsFalse(
            HasMethodReference(edges, method, "TypeTestFixtures.IPlugin"),
            $"Expected no REFERENCES edge from {method} to IPlugin. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    private static bool HasMethodReference(IReadOnlyList<GraphEdge> edges, string method, string targetId) =>
        edges.Any(e => e.Type == "REFERENCES"
            && e.Source.Id.StartsWith($"TypeTestFixtures.PluginInspector.{method}(", StringComparison.Ordinal)
            && e.Target.Id == targetId);

    [TestMethod]
    public void Extract_BclTypes_NoEdgesEmitted()
    {
        var (model, root) = ParseWithCompilation([SimpleServicePath, ISimpleServicePath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var bclEdges = edges.Where(e =>
            e.Target.Id.StartsWith("System.", StringComparison.Ordinal) ||
            e.Source.Id.StartsWith("System.", StringComparison.Ordinal)).ToList();

        Assert.AreEqual(0, bclEdges.Count,
            $"No edges to BCL types expected. Found: [{string.Join(", ", bclEdges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_NoInheritsEdge_WhenNoBaseClass()
    {
        var (model, root) = ParseWithCompilation([SimpleServicePath, ISimpleServicePath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var inheritsEdges = edges.Where(e => e.Type == "INHERITS").ToList();

        Assert.AreEqual(0, inheritsEdges.Count,
            $"Expected no INHERITS edges (SimpleService only implements an interface). Found: [{string.Join(", ", inheritsEdges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_PrimaryConstructor_GeneratesInjectsEdge()
    {
        var (model, root) = ParseWithCompilation([PrimaryConstructorClassPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var injectsEdge = edges.FirstOrDefault(e =>
            e.Type == "INJECTS" &&
            e.Source.Id.Contains("MyServiceConsumer") &&
            e.Target.Id.Contains("IMyService"));

        Assert.IsNotNull(injectsEdge,
            $"Expected INJECTS edge from MyServiceConsumer to IMyService. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_GenericPrimaryConstructor_GeneratesInjectsEdge()
    {
        var (model, root) = ParseWithCompilation([GenericConstructorClassPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var injectsEdge = edges.FirstOrDefault(e =>
            e.Type == "INJECTS" &&
            e.Source.Id.Contains("MyRepositoryConsumer") &&
            e.Target.Id.Contains("IRepository"));

        Assert.IsNotNull(injectsEdge,
            $"Expected INJECTS edge from MyRepositoryConsumer to IRepository<T> (open). Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
        Assert.IsFalse(injectsEdge!.Target.Id.Contains("MyEntity"),
            $"INJECTS target must be the open generic IRepository<T>, not the closed form. Got: {injectsEdge.Target.Id}");
    }

    [TestMethod]
    public void Extract_TypeWithMethod_EmitsContainsEdgeToMethod()
    {
        var (model, root) = ParseWithCompilation([TypeWithMembersPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var containsEdge = edges.FirstOrDefault(e =>
            e.Type == "CONTAINS" &&
            e.Source.Id.Contains("TypeWithMembers") &&
            e.Target.Kind == "Method");

        Assert.IsNotNull(containsEdge,
            $"Expected CONTAINS edge from TypeWithMembers to a Method node. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
        Assert.AreEqual("Class", containsEdge!.Source.Kind, "CONTAINS source kind should be Class");
        Assert.AreEqual("Method", containsEdge.Target.Kind, "CONTAINS target kind should be Method");
    }

    [TestMethod]
    public void Extract_TypeWithProperty_EmitsContainsEdgeToProperty()
    {
        var (model, root) = ParseWithCompilation([TypeWithMembersPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var containsEdge = edges.FirstOrDefault(e =>
            e.Type == "CONTAINS" &&
            e.Source.Id.Contains("TypeWithMembers") &&
            e.Target.Kind == "Property");

        Assert.IsNotNull(containsEdge,
            $"Expected CONTAINS edge from TypeWithMembers to a Property node. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
        Assert.AreEqual("Class", containsEdge!.Source.Kind, "CONTAINS source kind should be Class");
        Assert.AreEqual("Property", containsEdge.Target.Kind, "CONTAINS target kind should be Property");
    }

    [TestMethod]
    public void Extract_TypeWithMembers_ContainsTargetIdMatchesGraphBuilderDisplayString()
    {
        var (model, root) = ParseWithCompilation([TypeWithMembersPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var methodContainsEdge = edges.FirstOrDefault(e =>
            e.Type == "CONTAINS" && e.Target.Kind == "Method" && e.Target.Id.Contains("GetGreeting"));

        Assert.IsNotNull(methodContainsEdge, "Expected at least one CONTAINS edge to a Method node");
        Assert.IsTrue(
            methodContainsEdge!.Target.Id.Contains("GetGreeting"),
            $"Expected method node ID to contain 'GetGreeting' (ToDisplayString form). Got: {methodContainsEdge.Target.Id}");
    }

    [TestMethod]
    public void Extract_TypeWithMembers_NoDuplicateContainsEdges()
    {
        var (model, root) = ParseWithCompilation([TypeWithMembersPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var containsEdges = edges.Where(e => e.Type == "CONTAINS").ToList();
        var distinct = containsEdges
            .Select(e => (e.Source.Id, e.Target.Id, e.Type))
            .Distinct()
            .ToList();

        Assert.AreEqual(distinct.Count, containsEdges.Count,
            $"Duplicate CONTAINS edges detected. All CONTAINS edges: [{string.Join(", ", containsEdges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_EdgeSourceKinds_AreCorrect()
    {
        var (model, root) = ParseWithCompilation([SimpleServicePath, ISimpleServicePath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        Assert.IsTrue(edges.Count > 0, "Expected at least one edge from the fixture");

        foreach (var edge in edges)
        {
            Assert.IsFalse(string.IsNullOrEmpty(edge.Source.Id), "Edge source Id must not be empty");
            Assert.IsFalse(string.IsNullOrEmpty(edge.Target.Id), "Edge target Id must not be empty");
            Assert.IsFalse(string.IsNullOrEmpty(edge.Type), "Edge type must not be empty");
        }
    }

    [TestMethod]
    public void Extract_MethodParameter_EmitsReferencesEdge()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var referencesEdge = edges.FirstOrDefault(e =>
            e.Type == "REFERENCES" &&
            e.Source.Id.Contains("TourService") &&
            e.Target.Id.Contains("Location"));

        Assert.IsNotNull(referencesEdge,
            $"Expected REFERENCES edge from TourService to Location (method parameter). Edges found: [{string.Join(", ", edges.Where(e => e.Type == "REFERENCES").Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_MethodReturnType_EmitsReferencesEdge()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var referencesEdge = edges.FirstOrDefault(e =>
            e.Type == "REFERENCES" &&
            e.Source.Id.Contains("TourService") &&
            e.Target.Id.Contains("Attraction") &&
            !e.Target.Id.Contains("IRepository"));

        Assert.IsNotNull(referencesEdge,
            $"Expected REFERENCES edge from TourService to Attraction (method return type). Edges found: [{string.Join(", ", edges.Where(e => e.Type == "REFERENCES").Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_PropertyType_EmitsReferencesEdge()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var referencesEdge = edges.FirstOrDefault(e =>
            e.Type == "REFERENCES" &&
            e.Source.Id.Contains("TourService") &&
            e.Target.Id.Contains("Tour") &&
            !e.Target.Id.Contains("IRepository") &&
            !e.Target.Id.Contains("TourService"));

        Assert.IsNotNull(referencesEdge,
            $"Expected REFERENCES edge from TourService to Tour (property type). Edges found: [{string.Join(", ", edges.Where(e => e.Type == "REFERENCES").Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_FieldType_EmitsReferencesEdge()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var referencesEdge = edges.FirstOrDefault(e =>
            e.Type == "REFERENCES" &&
            e.Source.Id.Contains("TourService") &&
            e.Target.Id.Contains("Booking"));

        Assert.IsNotNull(referencesEdge,
            $"Expected REFERENCES edge from TourService to Booking (field type). Edges found: [{string.Join(", ", edges.Where(e => e.Type == "REFERENCES").Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_GenericMember_EmitsReferencesToOpenGenericAndTypeArg()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var referencesEdges = edges.Where(e =>
            e.Type == "REFERENCES" &&
            e.Source.Id.Contains("TourService")).ToList();

        var toOpenGeneric = referencesEdges.FirstOrDefault(e =>
            e.Target.Id.Contains("IRepository") && !e.Target.Id.Contains("Attraction"));

        var toTypeArg = referencesEdges.FirstOrDefault(e =>
            e.Target.Id.Contains("Attraction") && !e.Target.Id.Contains("IRepository"));

        Assert.IsNotNull(toOpenGeneric,
            $"Expected REFERENCES edge from TourService to IRepository<T> (open generic). REFERENCES edges: [{string.Join(", ", referencesEdges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");

        Assert.IsNotNull(toTypeArg,
            $"Expected REFERENCES edge from TourService to Attraction (generic type arg). REFERENCES edges: [{string.Join(", ", referencesEdges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_LocalVariableInMethodBody_NoReferencesEdge()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var tourReferences = edges.Count(e =>
            e.Type == "REFERENCES" &&
            e.Source.Id.Contains("TourService") &&
            e.Target.Id.Contains("Tour") &&
            !e.Target.Id.Contains("IRepository") &&
            !e.Target.Id.Contains("TourService"));

        Assert.AreEqual(1, tourReferences,
            $"Expected exactly 1 REFERENCES edge from TourService to Tour (from property, not duplicated by local var). Got {tourReferences}.");
    }

    [TestMethod]
    public void Extract_BclTypes_NoReferencesEdges()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var bclReferencesEdges = edges.Where(e =>
            e.Type == "REFERENCES" &&
            (e.Target.Id.StartsWith("System.", StringComparison.Ordinal) ||
             e.Target.Id == "string" ||
             e.Target.Id == "int" ||
             e.Target.Id == "bool")).ToList();

        Assert.AreEqual(0, bclReferencesEdges.Count,
            $"Expected no REFERENCES edges to BCL/primitive types. Found: [{string.Join(", ", bclReferencesEdges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_References_NoDuplicateEdges()
    {
        var (model, root) = ParseWithCompilation([TypeWithReferencesPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var referencesEdges = edges.Where(e => e.Type == "REFERENCES").ToList();
        var distinct = referencesEdges
            .Select(e => (e.Source.Id, e.Target.Id, e.Type))
            .Distinct()
            .ToList();

        Assert.AreEqual(distinct.Count, referencesEdges.Count,
            $"Duplicate REFERENCES edges detected. All REFERENCES edges: [{string.Join(", ", referencesEdges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_InjectsClosedGeneric_TargetsOpenGenericNotClosedForm()
    {
        var (model, root) = ParseWithCompilation([OpenGenericImplementationPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var injectsEdge = edges.FirstOrDefault(e =>
            e.Type == "INJECTS" &&
            e.Source.Id.Contains("CatalogConsumer") &&
            e.Target.Id.Contains("IStore"));

        Assert.IsNotNull(injectsEdge,
            $"Expected INJECTS edge from CatalogConsumer to IStore<T> (open). Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
        Assert.IsFalse(injectsEdge!.Target.Id.Contains("Catalog"),
            $"INJECTS target must be the open generic IStore<T>, not the closed IStore<Catalog>. Got: {injectsEdge.Target.Id}");

        var closedInjects = edges.Any(e =>
            e.Type == "INJECTS" && e.Target.Id.Contains("Catalog") && e.Target.Id.Contains("IStore"));
        Assert.IsFalse(closedInjects,
            "No INJECTS edge to the closed generic IStore<Catalog> should be created.");
    }

    [TestMethod]
    public void Extract_ReturnsClosedGeneric_TargetsOpenGenericNotClosedForm()
    {
        var (model, root) = ParseWithCompilation([OpenGenericImplementationPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var returnsEdge = edges.FirstOrDefault(e =>
            e.Type == "RETURNS" &&
            e.Source.Id.Contains("GetStore") &&
            e.Target.Id.Contains("IStore"));

        Assert.IsNotNull(returnsEdge,
            $"Expected RETURNS edge from GetStore to IStore<T> (open). Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
        Assert.IsFalse(returnsEdge!.Target.Id.Contains("Catalog"),
            $"RETURNS target must be the open generic IStore<T>, not the closed IStore<Catalog>. Got: {returnsEdge.Target.Id}");
    }

    [TestMethod]
    public void Extract_ClosedGenericTypeArg_SurfacesAsReferencesEdge()
    {
        var (model, root) = ParseWithCompilation([OpenGenericImplementationPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var typeArgReference = edges.Any(e =>
            e.Type == "REFERENCES" &&
            e.Target.Id.Contains("Catalog") &&
            !e.Target.Id.Contains("IStore"));

        Assert.IsTrue(typeArgReference,
            $"Expected a REFERENCES edge to the type argument Catalog. Edges found: [{string.Join(", ", edges.Where(e => e.Type == "REFERENCES").Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
    }

    [TestMethod]
    public void Extract_RecordStruct_SourceNodeKindIsRecord()
    {
        var (model, root) = ParseWithCompilation([RecordStructPath]);
        var extractor = CreateExtractor();

        var edges = extractor.Extract(model, root).Edges;

        var pointSource = edges.FirstOrDefault(e =>
            e.Type == "CONTAINS" && e.Source.Id.Contains("Point"));

        Assert.IsNotNull(pointSource,
            $"Expected a CONTAINS edge from the Point record struct. Edges found: [{string.Join(", ", edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"))}]");
        Assert.AreEqual("Record", pointSource!.Source.Kind,
            $"record struct source node must be classified 'Record' (not 'Class'). Got Kind='{pointSource.Source.Kind}' for '{pointSource.Source.Id}'.");
    }

    [TestMethod]
    public void Extract_ConstructedBaseAndInterface_UseOpenIdentityAndPreserveTypeArgument()
    {
        var (model, root) = ParseWithCompilation([GraphCorrectnessCasesPath]);

        var edges = CreateExtractor().Extract(model, root).Edges;

        Assert.IsTrue(edges.Any(e => e.Type == "INHERITS" && e.Source.Id.EndsWith("Derived") &&
            e.Target.Id.Contains("GenericBase<T>") && !e.Target.Id.Contains("Payload")));
        Assert.IsTrue(edges.Any(e => e.Type == "IMPLEMENTS" && e.Source.Id.Contains("GenericBase<T>") &&
            e.Target.Id.Contains("IBase<T>")));
        Assert.IsTrue(edges.Any(e => e.Type == "REFERENCES" && e.Source.Id.EndsWith("Derived") &&
            e.Target.Id.EndsWith("Payload")));
    }

    [TestMethod]
    public void Extract_ConstructorAccessorArrayAndReducedExtension_AreCovered()
    {
        var (model, root) = ParseWithCompilation([GraphCorrectnessCasesPath]);

        var edges = CreateExtractor().Extract(model, root).Edges;

        Assert.IsTrue(edges.Any(e => e.Type == "CALLS" && e.Source.Id.EndsWith("Service") &&
            e.Target.Id.Contains("Utility.Run")), "Constructor call must originate from the containing type.");
        Assert.IsTrue(edges.Any(e => e.Type == "CALLS" && e.Source.Id.Contains("Service.Items") &&
            e.Target.Id.Contains("Utility.Run")), "Accessor call must originate from the property node.");
        Assert.IsTrue(edges.Any(e => e.Type == "REFERENCES" && e.Source.Id.EndsWith("Service") &&
            e.Target.Id.EndsWith("Payload")), "Array element type must be retained.");
        Assert.IsTrue(edges.Any(e => e.Type == "CALLS" && e.Target.Id.Contains("Extensions.Touch<T>(T)")),
            "Reduced extension calls must target the declaration identity.");
    }

    [TestMethod]
    public void Extract_LocalFunctionCall_IsNotEmittedAndItsBodyStaysOnTheContainingMethod()
    {
        var (model, root) = ParseWithCompilation([GraphCorrectnessCasesPath]);

        var edges = CreateExtractor().Extract(model, root).Edges;

        Assert.IsFalse(edges.Any(e => e.Source.Id.Contains("Inner") || e.Target.Id.Contains("Inner")),
            "Local functions must not become graph nodes or CALLS targets.");
        Assert.IsTrue(edges.Any(e => e.Type == "CALLS" && e.Source.Id.Contains("LocalFunctionHost.Outer") &&
            e.Target.Id.Contains("Utility.Run")), "Calls inside a local function belong to the containing method.");
    }

    [TestMethod]
    public void Extract_EdgeEndpoints_CarryDeclaringFile()
    {
        var (model, root) = ParseWithCompilation([GraphCorrectnessCasesPath]);

        var edges = CreateExtractor().Extract(model, root).Edges;

        var call = edges.First(e => e.Type == "CALLS" && e.Target.Id.Contains("Utility.Run"));
        Assert.AreEqual(Path.GetFullPath(GraphCorrectnessCasesPath), call.Target.File);
        Assert.AreEqual(Path.GetFullPath(GraphCorrectnessCasesPath), call.Source.File);
    }

    [TestMethod]
    public void Extract_PartialDeclarations_DeduplicateTriplesAcrossDocumentsInStore()
    {
        var paths = new[] { FixturePath("PartialConsumer.Part1.cs"), FixturePath("PartialConsumer.Part2.cs") };
        var trees = paths.Select(path => CSharpSyntaxTree.ParseText(File.ReadAllText(path), path: path)).ToList();
        var compilation = CSharpCompilation.Create("PartialGraphTest", trees);
        var store = new GraphStore();

        foreach (var tree in trees)
        {
            var root = (CompilationUnitSyntax)tree.GetRoot();
            var (nodes, edges) = CreateExtractor().Extract(compilation.GetSemanticModel(tree), root);
            store = store.With(nodes, edges);
        }

        var references = store.GetAggregatedNeighbors("PartialGraphFixtures.Consumer")
            .Single(n => n.Id == "PartialGraphFixtures.Dependency" && n.Direction == "out");
        Assert.AreEqual(1, references.EdgeKinds["REFERENCES"]);
    }

    private static readonly string EdgeCoverageCasesPath = FixturePath("EdgeCoverageCases.cs");
    private static readonly string TopLevelProgramPath = FixturePath("TopLevelProgram.cs");

    private static IReadOnlyList<GraphEdge> ExtractWithFramework(string primaryPath, params string[] otherPaths)
    {
        var trees = new[] { primaryPath }.Concat(otherPaths)
            .Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p))
            .ToList();
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("EdgeCoverageTest", trees, references);

        return new EdgeExtractor().Extract(compilation.GetSemanticModel(trees[0]), (CompilationUnitSyntax)trees[0].GetRoot()).Edges;
    }

    private static bool HasEdge(IReadOnlyList<GraphEdge> edges, string source, string type, string target) =>
        edges.Any(e => e.Source.Id == source && e.Type == type && e.Target.Id == target);

    private static string Describe(IReadOnlyList<GraphEdge> edges) =>
        string.Join(Environment.NewLine, edges.Select(e => $"{e.Source.Id} --{e.Type}--> {e.Target.Id}"));

    [TestMethod]
    public void Extract_PropertyAccess_EmitsReferencesToPropertyNode()
    {
        var edges = ExtractWithFramework(EdgeCoverageCasesPath);

        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.StrategyHost.ActiveName()", "REFERENCES", "EdgeCoverageFixtures.IStrategy.Name"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.Catalog.ToResponse(EdgeCoverageFixtures.Product)", "REFERENCES", "EdgeCoverageFixtures.Product.Price"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.Catalog.Find()", "REFERENCES", "EdgeCoverageFixtures.Product.Price"), Describe(edges));
    }

    [TestMethod]
    public void Extract_ObjectCreation_EmitsCallsToConstructorIncludingFieldInitializers()
    {
        var edges = ExtractWithFramework(EdgeCoverageCasesPath);

        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.StrategyHost", "CALLS", "EdgeCoverageFixtures.StandardStrategy.StandardStrategy()"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.Catalog.Find()", "CALLS", "EdgeCoverageFixtures.Product.Product()"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.Catalog.ToResponse(EdgeCoverageFixtures.Product)", "CALLS", "EdgeCoverageFixtures.ProductResponse.ProductResponse(int, decimal)"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.StandardStrategy", "CONTAINS", "EdgeCoverageFixtures.StandardStrategy.StandardStrategy()"), Describe(edges));
    }

    [TestMethod]
    public void Extract_ExternalGenericInvocation_EmitsReferencesToTypeArguments()
    {
        var edges = ExtractWithFramework(EdgeCoverageCasesPath);

        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.Registrations.Register()", "REFERENCES", "EdgeCoverageFixtures.Catalog"), Describe(edges));
    }

    [TestMethod]
    public void Extract_MethodGroup_EmitsCalls()
    {
        var edges = ExtractWithFramework(EdgeCoverageCasesPath);

        Assert.IsTrue(HasEdge(edges,
            "EdgeCoverageFixtures.Catalog.GetAll(System.Collections.Generic.IEnumerable<EdgeCoverageFixtures.Product>)",
            "CALLS",
            "EdgeCoverageFixtures.Catalog.ToResponse(EdgeCoverageFixtures.Product)"), Describe(edges));
    }

    [TestMethod]
    public void Extract_GenericReturnType_EmitsReturnsToTypeArgument()
    {
        var edges = ExtractWithFramework(EdgeCoverageCasesPath);

        Assert.IsTrue(HasEdge(edges,
            "EdgeCoverageFixtures.Catalog.GetAll(System.Collections.Generic.IEnumerable<EdgeCoverageFixtures.Product>)",
            "RETURNS",
            "EdgeCoverageFixtures.ProductResponse"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.Catalog.Find()", "RETURNS", "EdgeCoverageFixtures.Product"), Describe(edges));
    }

    [TestMethod]
    public void Extract_PositionalRecord_EmitsPropertyContainsAndNoInjects()
    {
        var edges = ExtractWithFramework(EdgeCoverageCasesPath);

        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.ProductResponse", "CONTAINS", "EdgeCoverageFixtures.ProductResponse.Id"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "EdgeCoverageFixtures.ProductResponse", "CONTAINS", "EdgeCoverageFixtures.ProductResponse.Price"), Describe(edges));
        Assert.IsFalse(edges.Any(e => e.Source.Id == "EdgeCoverageFixtures.ProductResponse" && e.Type == "INJECTS"), Describe(edges));
    }

    [TestMethod]
    public void Extract_TopLevelStatements_EmitEdgesFromSynthesizedEntryPoint()
    {
        var edges = ExtractWithFramework(TopLevelProgramPath, EdgeCoverageCasesPath);

        Assert.IsTrue(HasEdge(edges, "Program", "CONTAINS", "Program.<Main>$(string[])"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "Program.<Main>$(string[])", "CALLS", "EdgeCoverageFixtures.Catalog.Catalog()"), Describe(edges));
        Assert.IsTrue(HasEdge(edges, "Program.<Main>$(string[])", "CALLS", "EdgeCoverageFixtures.Catalog.Find()"), Describe(edges));
    }

    [TestMethod]
    public void Extract_SharedCompilationCache_ReusesGraphNodesAcrossDocuments()
    {
        var paths = new[] { SimpleServicePath, ISimpleServicePath };
        var trees = paths.Select(p => CSharpSyntaxTree.ParseText(File.ReadAllText(p), path: p)).ToList();
        var compilation = CSharpCompilation.Create("CacheTest", trees);
        var cache = new NodeClassifier.CompilationCache();
        var extractor = CreateExtractor();

        var first = extractor.Extract(compilation.GetSemanticModel(trees[0]), (CompilationUnitSyntax)trees[0].GetRoot(), cache);
        var second = extractor.Extract(compilation.GetSemanticModel(trees[1]), (CompilationUnitSyntax)trees[1].GetRoot(), cache);

        var targetFromFirst = first.Edges.First(e => e.Type == "IMPLEMENTS").Target;
        var declaredInSecond = second.Nodes.First(n => n.Id == targetFromFirst.Id);
        Assert.IsTrue(ReferenceEquals(targetFromFirst, declaredInSecond), "Shared CompilationCache must reuse the same GraphNode instance for identical symbols.");
    }
}
