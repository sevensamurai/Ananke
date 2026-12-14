using Ananke.Abstractions.Graph;
using Shouldly;

namespace Ananke.Graph.Memgraph.Tests;

/// <summary>
/// What every <see cref="IKnowledgeGraph"/> returns for a stored edge: the nodes' ids as
/// <see cref="GraphEdge.FromId"/> and <see cref="GraphEdge.ToId"/>, in the direction the edge was stored, seen from
/// either end. Run against <see cref="InMemoryKnowledgeGraph"/> and <see cref="MemgraphKnowledgeGraph"/>.
/// </summary>
internal static class EdgeEndpointChecks
{
    public const string Relation = "LINKS";

    public static async Task NeighborsCarryNodeIdsInStoredDirectionAsync(IKnowledgeGraph graph)
    {
        var a = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "entry" };
        var b = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "tag" };
        await graph.UpsertNodeAsync(a);
        await graph.UpsertNodeAsync(b);
        await graph.UpsertEdgeAsync(new GraphEdge
        {
            FromId = a.Id,
            ToId = b.Id,
            Relation = Relation,
            Provenance = EdgeProvenance.Extracted,
        });

        foreach (var end in (string[])[a.Id, b.Id])
        {
            foreach (var relation in (string?[])[null, Relation])
            {
                var edge = (await graph.NeighborsAsync(end, relation)).ShouldHaveSingleItem();
                edge.FromId.ShouldBe(a.Id, $"seen from {end}, relation {relation ?? "any"}");
                edge.ToId.ShouldBe(b.Id, $"seen from {end}, relation {relation ?? "any"}");
            }
        }

        var to = (await graph.NeighborsAsync(a.Id)).Single().ToId;
        (await graph.GetNodeAsync(to)).ShouldNotBeNull().Id.ShouldBe(b.Id);
    }
}
