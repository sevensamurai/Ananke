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
}
