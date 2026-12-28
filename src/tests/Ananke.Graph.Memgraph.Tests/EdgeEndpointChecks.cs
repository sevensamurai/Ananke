using Ananke.Abstractions.Graph;
using Shouldly;

namespace Ananke.Graph.Memgraph.Tests;

/// <summary>
/// What every <see cref="IKnowledgeGraph"/> returns for a stored edge: the nodes' ids as
/// <see cref="GraphEdge.FromId"/> and <see cref="GraphEdge.ToId"/>, in the direction the edge was stored, seen from
/// either end, a self-loop once, and its relation upper-cased, matched whatever its case, a relation Memgraph refuses refused, and a property named as a reserved key refused. Run against <see cref="InMemoryKnowledgeGraph"/> and <see cref="MemgraphKnowledgeGraph"/>.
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

    public static async Task RelationMatchesWhateverItsCaseAndComesBackUpperCasedAsync(IKnowledgeGraph graph)
    {
        var (a, b) = await TwoNodesAsync(graph);
        await graph.UpsertEdgeAsync(new GraphEdge
        {
            FromId = a,
            ToId = b,
            Relation = "routed_to",
            Provenance = EdgeProvenance.Extracted,
        });

        foreach (var relation in (string[])["ROUTED_TO", "routed_to", "Routed_To", "routed to"])
        {
            var edge = (await graph.NeighborsAsync(a, relation)).ShouldHaveSingleItem($"relation {relation}");
            edge.Relation.ShouldBe("ROUTED_TO");
        }
    }

    public static async Task RelationsDifferingOnlyInCaseAreOneEdgeAsync(IKnowledgeGraph graph)
    {
        var (a, b) = await TwoNodesAsync(graph);
        foreach (var (relation, weight) in ((string, float)[])[("routed_to", 0.2f), ("ROUTED_TO", 0.7f), ("Routed_To", 0.5f), ("routed to", 0.4f)])
        {
            await graph.UpsertEdgeAsync(new GraphEdge
            {
                FromId = a,
                ToId = b,
                Relation = relation,
                Provenance = EdgeProvenance.Inferred,
                Weight = weight,
            });
        }

        var edge = (await graph.NeighborsAsync(a)).ShouldHaveSingleItem();
        edge.Relation.ShouldBe("ROUTED_TO");
        edge.Weight.ShouldBe(0.7f, 0.0001f);
    }

    public static async Task RelationMemgraphRefusesIsRefusedAsync(IKnowledgeGraph graph)
    {
        var (a, b) = await TwoNodesAsync(graph);
        foreach (var relation in (string[])["co-occurs", "", "1ST", "links\n"])
        {
            var upsert = await Should.ThrowAsync<ArgumentException>(() => graph.UpsertEdgeAsync(new GraphEdge
            {
                FromId = a,
                ToId = b,
                Relation = relation,
                Provenance = EdgeProvenance.Extracted,
            }));
            upsert.Message.ShouldContain($"'{relation}'");

            var neighbors = await Should.ThrowAsync<ArgumentException>(() => graph.NeighborsAsync(a, relation));
            neighbors.Message.ShouldContain($"'{relation}'");
        }

        (await graph.NeighborsAsync(a)).ShouldBeEmpty();
    }

    public static async Task SelfLoopIsOneNeighborAsync(IKnowledgeGraph graph)
    {
        var (a, _) = await TwoNodesAsync(graph);
        await graph.UpsertEdgeAsync(new GraphEdge
        {
            FromId = a,
            ToId = a,
            Relation = Relation,
            Provenance = EdgeProvenance.Extracted,
        });

        foreach (var relation in (string?[])[null, Relation])
        {
            var edge = (await graph.NeighborsAsync(a, relation)).ShouldHaveSingleItem($"relation {relation ?? "any"}");
            edge.FromId.ShouldBe(a);
            edge.ToId.ShouldBe(a);
        }
    }

    public static async Task ReservedPropertyIsRefusedAndNothingWrittenAsync(IKnowledgeGraph graph)
    {
        foreach (var key in GraphNode.ReservedPropertyNames)
        {
            var other = $"test-{Guid.NewGuid():N}";
            var node = new GraphNode
            {
                Id = $"test-{Guid.NewGuid():N}",
                Kind = "entry",
                Properties = new Dictionary<string, string> { ["color"] = "blue", [key] = other },
            };
            var refused = await Should.ThrowAsync<ArgumentException>(() => graph.UpsertNodeAsync(node));
            refused.Message.ShouldContain($"'{key}'");
            (await graph.GetNodeAsync(node.Id)).ShouldBeNull($"node property {key}");
            (await graph.GetNodeAsync(other)).ShouldBeNull($"node property {key}");
        }

        var (a, b) = await TwoNodesAsync(graph);
        foreach (var key in GraphEdge.ReservedPropertyNames)
        {
            var refused = await Should.ThrowAsync<ArgumentException>(() => graph.UpsertEdgeAsync(new GraphEdge
            {
                FromId = a,
                ToId = b,
                Relation = Relation,
                Provenance = EdgeProvenance.Extracted,
                Properties = new Dictionary<string, string> { ["source"] = "doc", [key] = "high" },
            }));
            refused.Message.ShouldContain($"'{key}'");
            (await graph.NeighborsAsync(a)).ShouldBeEmpty($"edge property {key}");
        }
    }

    public static async Task OtherPropertiesAreStoredAndReadBackAsync(IKnowledgeGraph graph)
    {
        var nodeProperties = new Dictionary<string, string> { ["color"] = "blue", ["Id"] = "upper", ["name"] = "x" };
        var a = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "entry", Properties = nodeProperties };
        var b = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "tag" };
        await graph.UpsertNodeAsync(a);
        await graph.UpsertNodeAsync(b);
        var edgeProperties = new Dictionary<string, string> { ["source"] = "doc", ["Weight"] = "high" };
        await graph.UpsertEdgeAsync(new GraphEdge
        {
            FromId = a.Id,
            ToId = b.Id,
            Relation = Relation,
            Provenance = EdgeProvenance.Extracted,
            Weight = 0.5f,
            Properties = edgeProperties,
        });

        var node = (await graph.GetNodeAsync(a.Id)).ShouldNotBeNull();
        node.Id.ShouldBe(a.Id);
        node.Kind.ShouldBe("entry");
        node.Properties.ShouldBe(nodeProperties, ignoreOrder: true);
        var edge = (await graph.NeighborsAsync(a.Id)).ShouldHaveSingleItem();
        edge.Weight.ShouldBe(0.5f, 0.0001f);
        edge.Properties.ShouldBe(edgeProperties, ignoreOrder: true);
    }

    private static async Task<(string A, string B)> TwoNodesAsync(IKnowledgeGraph graph)
    {
        var a = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "entry" };
        var b = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "tag" };
        await graph.UpsertNodeAsync(a).ConfigureAwait(false);
        await graph.UpsertNodeAsync(b).ConfigureAwait(false);
        return (a.Id, b.Id);
    }
}
