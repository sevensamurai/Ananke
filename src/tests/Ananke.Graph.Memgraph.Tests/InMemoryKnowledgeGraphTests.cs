using Ananke.Abstractions.Graph;

namespace Ananke.Graph.Memgraph.Tests;

/// <summary>
/// <see cref="EdgeEndpointChecks"/> against <see cref="InMemoryKnowledgeGraph"/>, the reference
/// <see cref="MemgraphKnowledgeGraph"/> is held to.
/// </summary>
[TestFixture]
public class InMemoryKnowledgeGraphTests
{
    [Test]
    public Task Neighbors_FromEitherEnd_CarryNodeIdsInStoredDirection() =>
        EdgeEndpointChecks.NeighborsCarryNodeIdsInStoredDirectionAsync(new InMemoryKnowledgeGraph());

    [Test]
    public Task Neighbors_RelationInAnyCase_MatchesAndComesBackUpperCased() =>
        EdgeEndpointChecks.RelationMatchesWhateverItsCaseAndComesBackUpperCasedAsync(new InMemoryKnowledgeGraph());

    [Test]
    public Task UpsertEdge_RelationsDifferingOnlyInCase_AreOneEdge() =>
        EdgeEndpointChecks.RelationsDifferingOnlyInCaseAreOneEdgeAsync(new InMemoryKnowledgeGraph());

    [Test]
    public Task UpsertEdgeAndNeighbors_RelationMemgraphRefuses_Throw() =>
        EdgeEndpointChecks.RelationMemgraphRefusesIsRefusedAsync(new InMemoryKnowledgeGraph());

    [Test]
    public Task Neighbors_SelfLoop_ReturnedOnce() =>
        EdgeEndpointChecks.SelfLoopIsOneNeighborAsync(new InMemoryKnowledgeGraph());

    [Test]
    public Task Upsert_ReservedPropertyName_ThrowsAndWritesNothing() =>
        EdgeEndpointChecks.ReservedPropertyIsRefusedAndNothingWrittenAsync(new InMemoryKnowledgeGraph());

    [Test]
    public Task Upsert_OtherProperties_StoredAndReadBackUnchanged() =>
        EdgeEndpointChecks.OtherPropertiesAreStoredAndReadBackAsync(new InMemoryKnowledgeGraph());
}
