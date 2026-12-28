using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

#pragma warning disable ANNKEEXP004 // the entity index is experimental

namespace Ananke.Orchestration.Knowledge.Tests.Entities;

[TestFixture]
public partial class EntityIndexTests
{
    private static TextEntities Read(string passageId, params string[] names) =>
        new(passageId, [.. names.Select(n => new Entity(n, "place", n))], []);

    private static async Task<EntityIndex> IndexAsync(IKnowledgeGraph graph)
    {
        var index = new EntityIndex(graph);
        await index.AddAsync(Read("p-population", "City of Nanjing", "2010")).ConfigureAwait(false);
        await index.AddAsync(Read("p-visit", "Nanjing", "Deshin Shekpa", "1407")).ConfigureAwait(false);
        await index.AddAsync(Read("p-university", "Nanjing University")).ConfigureAwait(false);
        await index.AddAsync(Read("p-kosovo", "Kosovo", "Pristina")).ConfigureAwait(false);
        await index.AddAsync(Read("p-kosova", "Kosova")).ConfigureAwait(false);
        await index.AddAsync(Read("p-telemundo", "Telemundo", "Miami")).ConfigureAwait(false);
        return index;
    }

    [Test]
    public async Task AddAsync_KeepsEachEntityAsAMentionsEdgeWithDocumentStructureBuildersIds()
    {
        var graph = new InMemoryKnowledgeGraph();
        var index = new EntityIndex(graph);

        await index.AddAsync(Read("p-visit", "Nanjing", "Deshin Shekpa"));
        await index.AddAsync(Read("p-capital", "Nanjing"));

        (await graph.GetNodeAsync("doc:p-visit")).ShouldNotBeNull().Kind.ShouldBe("document");
        (await graph.GetNodeAsync("entity:Nanjing")).ShouldNotBeNull().Kind.ShouldBe("entity");
        var edge = (await graph.NeighborsAsync("doc:p-visit", "mentions")).Single(e => e.ToId == "entity:Nanjing");
        edge.FromId.ShouldBe("doc:p-visit");
        edge.Provenance.ShouldBe(EdgeProvenance.Extracted);
        (await index.PassagesOfAsync("Nanjing")).ShouldBe(["p-capital", "p-visit"]);
        (await index.EntitiesOfAsync("p-visit")).ShouldBe([new MentionedEntity("Deshin Shekpa", 1), new MentionedEntity("Nanjing", 2)]);
        (await index.PassagesOfAsync("Kosovo")).ShouldBeEmpty();
        (await index.EntitiesOfAsync("p-unknown")).ShouldBeEmpty();
    }

    [Test]
    public async Task AddAsync_ThePassageAgain_AddsNothing()
    {
        var graph = new InMemoryKnowledgeGraph();
        var index = new EntityIndex(graph);
        await index.AddAsync(Read("p-visit", "Nanjing", "Deshin Shekpa"));
        var (nodes, edges) = (await graph.NodeCountAsync(), await graph.EdgeCountAsync());

        await index.AddAsync(Read("p-visit", "Nanjing", "Deshin Shekpa"));

        (await graph.NodeCountAsync()).ShouldBe(nodes);
        (await graph.EdgeCountAsync()).ShouldBe(edges);
    }

    [Test]
    public async Task AddAsync_ANodeTheGraphHolds_IsNotReplaced()
    {
        var graph = new InMemoryKnowledgeGraph();
        await graph.UpsertNodeAsync(new GraphNode { Id = "doc:p-visit", Kind = "document", Properties = new Dictionary<string, string> { ["title"] = "Ming" } });

        await new EntityIndex(graph).AddAsync(Read("p-visit", "Nanjing"));

        (await graph.GetNodeAsync("doc:p-visit")).ShouldNotBeNull().Properties["title"].ShouldBe("Ming");
    }

    [Test]
    public async Task AddAsync_ATextReadOnItsOwn_IsRefused()
    {
        var index = new EntityIndex(new InMemoryKnowledgeGraph());

        await Should.ThrowAsync<ArgumentException>(() => index.AddAsync(new TextEntities(null, [new Entity("Nanjing", "place", "Nanjing")], [])));
    }

    [Test]
    public async Task MergeAliasesAsync_ProposedPairsInOneCall_LookupsFollowThoseJudgedOne()
    {
        var graph = new InMemoryKnowledgeGraph();
        var index = await IndexAsync(graph);
        var model = new JudgeModel("City of Nanjing", "Nanjing", "Kosova", "Kosovo");

        var result = await index.MergeAliasesAsync(model);

        model.Calls.ShouldBe(1, "many pairs are judged in one call");
        model.Asked.ShouldBe(
            [("City of Nanjing", "Nanjing"), ("Kosova", "Kosovo"), ("Nanjing", "Nanjing University")],
            ignoreOrder: true);
        result.ShouldBe(new AliasPassResult(9, 3, 1, 2, 1, 0), "2010 and 1407 have no key, so they are not read");
        var names = 11;
        result.Pairs.ShouldBeLessThan(names * (names - 1) / 2 / 10, "the pairs asked stay far below every pair");

        (await index.PassagesOfAsync("Nanjing")).ShouldBe(["p-population", "p-visit"], "City of Nanjing's passage is Nanjing's");
        (await index.PassagesOfAsync("City of Nanjing")).ShouldBe(["p-population", "p-visit"]);
        (await index.PassagesOfAsync("Kosovo")).ShouldBe(["p-kosova", "p-kosovo"], "Kosova's passage is Kosovo's");
        (await index.PassagesOfAsync("Nanjing University")).ShouldBe(["p-university"], "judged two things, it stays its own entity");
        (await index.EntitiesOfAsync("p-population")).ShouldBe([new MentionedEntity("2010", 1), new MentionedEntity("City of Nanjing", 2)]);
        var alias = (await graph.NeighborsAsync("entity:Kosova", "same_as")).ShouldHaveSingleItem();
        (alias.FromId, alias.ToId, alias.Provenance).ShouldBe(("entity:Kosova", "entity:Kosovo", EdgeProvenance.Inferred));
    }

    [Test]
    public async Task MergeAliasesAsync_APairJudgedEitherWay_IsNotAskedAgain()
    {
        var graph = new InMemoryKnowledgeGraph();
        var index = await IndexAsync(graph);
        await index.MergeAliasesAsync(new JudgeModel("City of Nanjing", "Nanjing", "Kosova", "Kosovo"));
        var again = new JudgeModel();

        var nothingNew = await index.MergeAliasesAsync(again);
        await index.AddAsync(Read("p-capital", "Nanjing", "nanjing"));
        // A new index on the same graph: what was judged is read from the graph.
        var afterOne = await new EntityIndex(graph).MergeAliasesAsync(again);

        nothingNew.ShouldBe(new AliasPassResult(0, 0, 0, 0, 0, 0));
        again.Asked.ShouldBe([("Nanjing", "nanjing"), ("City of Nanjing", "nanjing"), ("Nanjing University", "nanjing")], ignoreOrder: true);
        afterOne.Names.ShouldBe(1);
    }

    [Test]
    public async Task MergeAliasesAsync_MorePairsThanACallTakes_AsksInSeveralCalls()
    {
        var index = await IndexAsync(new InMemoryKnowledgeGraph());
        var model = new JudgeModel();

        var result = await index.MergeAliasesAsync(model, pairsPerCall: 2);

        (model.Calls, result.Calls, result.Pairs).ShouldBe((2, 2, 3));
    }

    [Test]
    public async Task MergeAliasesAsync_AReplyThatCannotBeRead_LeavesItsPairsForTheNextPass()
    {
        var graph = new InMemoryKnowledgeGraph();
        var index = await IndexAsync(graph);

        var failed = await index.MergeAliasesAsync(new JudgeModel { Reply = "{\"pairs\": [ cut off" });
        var model = new JudgeModel("Kosova", "Kosovo");
        var next = await index.MergeAliasesAsync(model);

        (failed.Pairs, failed.Unjudged).ShouldBe((3, 3));
        (await index.PassagesOfAsync("Kosovo")).ShouldBe(["p-kosova", "p-kosovo"]);
        model.Asked.Count.ShouldBe(3);
        next.Unjudged.ShouldBe(0);
    }

    [Test]
    public async Task MergeAliasesAsync_DeletesNothing()
    {
        var graph = new InMemoryKnowledgeGraph();
        var index = await IndexAsync(graph);
        var mentions = new Dictionary<string, int>();
        foreach (var passage in (string[])["p-population", "p-visit", "p-university", "p-kosovo", "p-kosova", "p-telemundo"])
            mentions[passage] = (await graph.NeighborsAsync($"doc:{passage}")).Count;
        var (nodes, edges) = (await graph.NodeCountAsync(), await graph.EdgeCountAsync());

        await index.MergeAliasesAsync(new JudgeModel("City of Nanjing", "Nanjing", "Kosova", "Kosovo"));

        foreach (var (passage, count) in mentions)
            (await graph.NeighborsAsync($"doc:{passage}")).Count.ShouldBe(count);
        (await graph.EdgeCountAsync()).ShouldBe(edges + 2, "the two same_as edges are added");
        (await graph.NodeCountAsync()).ShouldBe(nodes + 3, "a node per judged pair is added");
    }

    [Test]
    public async Task MergeAliasesAsync_AReplyWithASentenceAfterItsJson_IsRead()
    {
        var index = await IndexAsync(new InMemoryKnowledgeGraph());

        var result = await index.MergeAliasesAsync(new JudgeModel("Kosova", "Kosovo") { After = "\n\nEvery pair is answered." });

        (result.Same, result.Different, result.Unjudged).ShouldBe((1, 2, 0));
        (await index.PassagesOfAsync("Kosovo")).ShouldBe(["p-kosova", "p-kosovo"]);
    }

    [Test]
    public async Task AddAsync_AWriteOfThePendingNamesFails_AddingThePassageAgainKeepsItsNamesForTheAliasPass()
    {
        var graph = new PendingWriteFailsOnce();
        var index = new EntityIndex(graph);
        await index.AddAsync(Read("p-kosovo", "Kosovo"));
        await index.MergeAliasesAsync(new JudgeModel());
        graph.Armed = true;

        await Should.ThrowAsync<IOException>(() => index.AddAsync(Read("p-kosova", "Kosova")));
        await index.AddAsync(Read("p-kosova", "Kosova"));
        var model = new JudgeModel("Kosova", "Kosovo");
        await index.MergeAliasesAsync(model);

        model.Asked.ShouldBe([("Kosova", "Kosovo")]);
        (await index.PassagesOfAsync("Kosovo")).ShouldBe(["p-kosova", "p-kosovo"]);
    }

    [Test]
    public async Task AddAsync_NamesUnderAKeyWithNamesForThePass_LeaveTheListOfKeysAsItIs()
    {
        var graph = new PendingWriteFailsOnce();
        var index = new EntityIndex(graph);

        for (var n = 0; n < 20; n++)
            await index.AddAsync(Read($"p{n}", $"Kosovo {(char)('A' + n)}"));

        graph.PendingWrites.ShouldBe(1, "only the first name makes the key one with names for the pass");
    }

    /// <summary>An in-memory graph that counts the writes of the list of keys, and whose next one, once armed, throws.</summary>
    private sealed class PendingWriteFailsOnce : IKnowledgeGraph
    {
        private readonly InMemoryKnowledgeGraph _inner = new();

        public bool Armed { get; set; }

        public int PendingWrites { get; private set; }

        public Task UpsertNodeAsync(GraphNode node, CancellationToken ct = default)
        {
            if (node.Id == "entity-aliases:pending")
                PendingWrites++;
            if (Armed && node.Id == "entity-aliases:pending")
            {
                Armed = false;
                throw new IOException("the write failed");
            }
            return _inner.UpsertNodeAsync(node, ct);
        }

        public Task UpsertEdgeAsync(GraphEdge edge, CancellationToken ct = default) => _inner.UpsertEdgeAsync(edge, ct);

        public Task<GraphNode?> GetNodeAsync(string id, CancellationToken ct = default) => _inner.GetNodeAsync(id, ct);

        public Task<IReadOnlyList<GraphEdge>> NeighborsAsync(string nodeId, string? relation = null, CancellationToken ct = default) =>
            _inner.NeighborsAsync(nodeId, relation, ct);

        public Task<IReadOnlyList<GraphNode>> ExpandAsync(IReadOnlyList<string> seedNodeIds, int hops, int maxNodes, CancellationToken ct = default) =>
            _inner.ExpandAsync(seedNodeIds, hops, maxNodes, ct);

        public Task<int> NodeCountAsync(CancellationToken ct = default) => _inner.NodeCountAsync(ct);

        public Task<int> EdgeCountAsync(CancellationToken ct = default) => _inner.EdgeCountAsync(ct);
    }

    /// <summary>Judges the pairs named one thing (given two names at a time) as one, every other pair as two.</summary>
    private sealed partial class JudgeModel(params string[] same) : IAgentModel
    {
        public int Calls { get; private set; }

        public List<(string, string)> Asked { get; } = [];

        public string? Reply { get; init; }

        public string After { get; init; } = "";

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Calls++;
            var answers = new JsonArray();
            foreach (Match line in PairLine().Matches(request.Messages[0].Content!))
            {
                var (a, b) = (line.Groups[2].Value, line.Groups[3].Value);
                Asked.Add((a, b));
                var isSame = Enumerable.Range(0, same.Length / 2).Any(k => (same[2 * k], same[2 * k + 1]) == (a, b));
                answers.Add(new JsonObject { ["pair"] = line.Groups[1].Value, ["same"] = isSame });
            }
            return Task.FromResult(new AgentResponse { Text = Reply ?? new JsonObject { ["pairs"] = answers }.ToJsonString() + After });
        }

        [GeneratedRegex("^(\\d+)\\. \"(.*)\" and \"(.*)\"$", RegexOptions.Multiline)]
        private static partial Regex PairLine();
    }
}
