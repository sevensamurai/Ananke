using Ananke.Abstractions.Graph;
using Ananke.Abstractions.Graph.Algorithms;
using Ananke.Graph.Abstractions;
using Ananke.Graph.Memgraph;
using Shouldly;

namespace Ananke.Graph.Memgraph.Tests.Containers;

/// <summary>
/// Integration tests for <see cref="MemgraphKnowledgeGraph"/>, against the Memgraph that <see cref="MemgraphServer"/> starts.
/// </summary>
[TestFixture]
[Category("Containers")]
[Explicit("Starts a container. Run with: bash scripts/ci.sh --containers")]
public class MemgraphKnowledgeGraphTests
{
    private MemgraphKnowledgeGraph _graph = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        await new MemgraphKnowledgeGraph(MemgraphServer.Require()).EnsureSchemaAsync();
    }

    [SetUp]
    public void SetUp()
    {
        _graph = new MemgraphKnowledgeGraph(MemgraphServer.Require());
    }

    // ── Node round-trip ───────────────────────────────────────────────────────

    [Test]
    public async Task UpsertNode_ThenGetNode_ReturnsExpected()
    {
        var node = new GraphNode
        {
            Id = $"test-{Guid.NewGuid():N}",
            Kind = "entry",
            Properties = new Dictionary<string, string> { ["color"] = "blue" },
        };

        await _graph.UpsertNodeAsync(node);

        var fetched = await _graph.GetNodeAsync(node.Id);
        fetched.ShouldNotBeNull();
        fetched!.Id.ShouldBe(node.Id);
        fetched.Kind.ShouldBe("entry");
        fetched.Properties["color"].ShouldBe("blue");
    }

    [Test]
    public async Task GetNode_UnknownId_ReturnsNull()
    {
        var result = await _graph.GetNodeAsync($"missing-{Guid.NewGuid():N}");
        result.ShouldBeNull();
    }

    // ── Multi-label round-trip ───────────────────────────────────────────────

    [Test]
    public async Task UpsertNode_WithExtraLabel_RoundTripsEffectiveLabels()
    {
        var node = new GraphNode
        {
            Id = $"test-{Guid.NewGuid():N}",
            Kind = "Service",
            Labels = ["Component"],
        };

        await _graph.UpsertNodeAsync(node);

        var fetched = await _graph.GetNodeAsync(node.Id);
        fetched.ShouldNotBeNull();
        fetched!.EffectiveLabels.ShouldBe(["Service", "Component"]);
    }

    [Test]
    public async Task UpsertNode_TwiceWithDifferentLabels_UnionsLabelsWithoutDuplicatingNode()
    {
        var id = $"test-{Guid.NewGuid():N}";
        await _graph.UpsertNodeAsync(new GraphNode { Id = id, Kind = "Service", Labels = ["Component"] });
        await _graph.UpsertNodeAsync(new GraphNode { Id = id, Kind = "Service", Labels = ["Deprecated"] });

        var fetched = await _graph.GetNodeAsync(id);
        fetched!.EffectiveLabels.ShouldBe(["Service", "Component", "Deprecated"]);

        var before = await _graph.NodeCountAsync();
        await _graph.UpsertNodeAsync(new GraphNode { Id = id, Kind = "Service" });
        (await _graph.NodeCountAsync()).ShouldBe(before);
    }

    [Test]
    public async Task UpsertNode_InvalidLabel_ThrowsArgumentException()
    {
        var node = new GraphNode
        {
            Id = $"test-{Guid.NewGuid():N}",
            Kind = "Service",
            Labels = ["has space"],
        };

        await Should.ThrowAsync<ArgumentException>(() => _graph.UpsertNodeAsync(node));
    }

    // ── Edge round-trip ───────────────────────────────────────────────────────

    [Test]
    public async Task UpsertEdge_ThenNeighbors_ReturnsEdge()
    {
        var a = MakeNode("entry");
        var b = MakeNode("tag");
        await _graph.UpsertNodeAsync(a);
        await _graph.UpsertNodeAsync(b);

        var edge = new GraphEdge
        {
            FromId = a.Id,
            ToId = b.Id,
            Relation = "tagged",
            Provenance = EdgeProvenance.Extracted,
            Weight = 0.9f,
        };
        await _graph.UpsertEdgeAsync(edge);

        var neighbors = await _graph.NeighborsAsync(a.Id, relation: "tagged");
        neighbors.ShouldNotBeEmpty();
        neighbors[0].Weight.ShouldBeGreaterThan(0f);
    }

    [Test]
    public Task Neighbors_FromEitherEnd_CarryNodeIdsInStoredDirection() =>
        EdgeEndpointChecks.NeighborsCarryNodeIdsInStoredDirectionAsync(_graph);

    [Test]
    public async Task NeighborsAsync_WalkedBreadthFirstOverIncomingAndOutgoingEdges_ReachesWhatInMemoryReaches()
    {
        // a -> b <- c, b -> d: from a, c is reached only through an edge coming into b.
        var ids = Enumerable.Range(0, 4).Select(_ => $"test-{Guid.NewGuid():N}").ToArray();
        (int From, int To)[] links = [(0, 1), (2, 1), (1, 3)];
        var inMemory = new InMemoryKnowledgeGraph();
        foreach (var graph in (IKnowledgeGraph[])[_graph, inMemory])
        {
            foreach (var id in ids)
                await graph.UpsertNodeAsync(new GraphNode { Id = id, Kind = "entry" });
            foreach (var (from, to) in links)
                await graph.UpsertEdgeAsync(new GraphEdge
                {
                    FromId = ids[from],
                    ToId = ids[to],
                    Relation = "LINKS",
                    Provenance = EdgeProvenance.Extracted,
                });
        }

        foreach (var seed in ids)
        {
            var expected = await BreadthFirstExpansion.ExpandAsync(inMemory, [seed], hops: 3, maxNodes: 100);
            var reached = await BreadthFirstExpansion.ExpandAsync(_graph, [seed], hops: 3, maxNodes: 100);
            expected.Count.ShouldBe(ids.Length);
            reached.Select(n => n.Id).ShouldBe(expected.Select(n => n.Id), ignoreOrder: true);
        }
    }

    [Test]
    public async Task Neighbors_EdgeStoredWithoutObservedAt_IsStampedByTheClock()
    {
        var now = new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var a = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "entry" };
        var b = new GraphNode { Id = $"test-{Guid.NewGuid():N}", Kind = "entry" };
        await _graph.UpsertNodeAsync(a);
        await _graph.UpsertNodeAsync(b);
        await using (var session = MemgraphServer.Require().OpenSession())
        {
            await session.ExecuteWriteAsync(async tx =>
            {
                var cursor = await tx.RunAsync(
                    "MATCH (a:Node {id: $a}), (b:Node {id: $b}) CREATE (a)-[:RAW]->(b)",
                    new { a = a.Id, b = b.Id });
                return await cursor.ConsumeAsync();
            });
        }

        var clocked = new MemgraphKnowledgeGraph(MemgraphServer.Require(), new FixedClock(now));
        var neighbors = await clocked.NeighborsAsync(a.Id, relation: "RAW");

        neighbors.Single().ObservedAt.ShouldBe(now);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Test]
    public async Task UpsertEdge_WeightPromotion_KeepsMax()
    {
        var a = MakeNode("entry");
        var b = MakeNode("entry");
        await _graph.UpsertNodeAsync(a);
        await _graph.UpsertNodeAsync(b);

        var edge = new GraphEdge { FromId = a.Id, ToId = b.Id, Relation = "FOLLOWS", Provenance = EdgeProvenance.Inferred, Weight = 0.3f };
        await _graph.UpsertEdgeAsync(edge);
        await _graph.UpsertEdgeAsync(edge with { Weight = 0.8f });
        await _graph.UpsertEdgeAsync(edge with { Weight = 0.5f });

        var neighbors = await _graph.NeighborsAsync(a.Id, relation: "FOLLOWS");
        neighbors.ShouldHaveSingleItem();
        neighbors[0].Weight.ShouldBe(0.8f, tolerance: 0.001f);
    }

    [Test]
    public async Task UpsertEdge_ProvenancePromotion_NeverDemotes()
    {
        var a = MakeNode("entry");
        var b = MakeNode("entry");
        await _graph.UpsertNodeAsync(a);
        await _graph.UpsertNodeAsync(b);

        var edge = new GraphEdge { FromId = a.Id, ToId = b.Id, Relation = "LINKED", Provenance = EdgeProvenance.Extracted, Weight = 1f };
        await _graph.UpsertEdgeAsync(edge);
        // Attempt demotion — should be silently ignored.
        await _graph.UpsertEdgeAsync(edge with { Provenance = EdgeProvenance.Inferred });

        var neighbors = await _graph.NeighborsAsync(a.Id, relation: "LINKED");
        neighbors.ShouldHaveSingleItem();
        neighbors[0].Provenance.ShouldBe(EdgeProvenance.Extracted);
    }

    [Test]
    public async Task UpsertEdge_ProvenancePromotion_Promotes()
    {
        var a = MakeNode("entry");
        var b = MakeNode("entry");
        await _graph.UpsertNodeAsync(a);
        await _graph.UpsertNodeAsync(b);

        var edge = new GraphEdge { FromId = a.Id, ToId = b.Id, Relation = "LINKED", Provenance = EdgeProvenance.Ambiguous, Weight = 1f };
        await _graph.UpsertEdgeAsync(edge);
        await _graph.UpsertEdgeAsync(edge with { Provenance = EdgeProvenance.Inferred });

        var neighbors = await _graph.NeighborsAsync(a.Id, relation: "LINKED");
        neighbors.ShouldHaveSingleItem();
        neighbors[0].Provenance.ShouldBe(EdgeProvenance.Inferred);
    }

    // ── BFS expansion ─────────────────────────────────────────────────────────

    [Test]
    public async Task ExpandAsync_ReturnsReachableNodes()
    {
        var root = MakeNode("entry");
        var child = MakeNode("tag");
        var grand = MakeNode("tag");
        await _graph.UpsertNodeAsync(root);
        await _graph.UpsertNodeAsync(child);
        await _graph.UpsertNodeAsync(grand);

        await _graph.UpsertEdgeAsync(new GraphEdge { FromId = root.Id, ToId = child.Id, Relation = "CHILD", Provenance = EdgeProvenance.Inferred, Weight = 1f });
        await _graph.UpsertEdgeAsync(new GraphEdge { FromId = child.Id, ToId = grand.Id, Relation = "CHILD", Provenance = EdgeProvenance.Inferred, Weight = 1f });

        var expanded = await _graph.ExpandAsync([root.Id], hops: 2, maxNodes: 100);
        var ids = expanded.Select(n => n.Id).ToHashSet();
        ids.ShouldContain(child.Id);
        ids.ShouldContain(grand.Id);
    }

    [Test]
    public async Task ExpandAsync_EmptySeeds_ReturnsEmpty()
    {
        var result = await _graph.ExpandAsync([], hops: 2, maxNodes: 100);
        result.ShouldBeEmpty();
    }

    // ── Counts ────────────────────────────────────────────────────────────────

    [Test]
    public async Task NodeCount_IncreasesAfterUpsert()
    {
        var before = await _graph.NodeCountAsync();
        await _graph.UpsertNodeAsync(MakeNode("entry"));
        var after = await _graph.NodeCountAsync();
        after.ShouldBeGreaterThan(before);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static GraphNode MakeNode(string kind) =>
        new() { Id = $"test-{Guid.NewGuid():N}", Kind = kind };
}
