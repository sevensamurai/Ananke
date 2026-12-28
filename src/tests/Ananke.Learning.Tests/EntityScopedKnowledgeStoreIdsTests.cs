using Ananke.Abstractions.Agents;
using Ananke.Learning.EntityMemory;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Catalog;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Linking;
using Ananke.Orchestration.Knowledge.Records;
using Shouldly;

#pragma warning disable ANNKEEXP004 // records steps, listing and the processor's Records are experimental

namespace Ananke.Learning.Tests;

/// <summary>
/// <see cref="EntityScopedKnowledgeStore"/> puts its entity in the ids it writes, so chunks and records of one source
/// written through stores scoped to different entities over one store are kept apart, and gives each caller back the
/// ids it wrote.
/// </summary>
[TestFixture]
public class EntityScopedKnowledgeStoreIdsTests
{
    public sealed record Decision(string Statement);

    private static readonly ExtractedDocument Document = new([new ExtractedSection("# 0002\n\nWe decided things.")]);

    private InMemoryKnowledgeStore _chunks = null!;
    private InMemoryKnowledgeStore _records = null!;

    [SetUp]
    public void SetUp()
    {
        _chunks = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        _records = new InMemoryKnowledgeStore(new InMemoryEmbedder());
    }

    [Test]
    public async Task ExtractAsync_TwoStepsOfOneTypeOnOneSourceScopedToDifferentEntities_EachKeepsItsOwnRecords()
    {
        var steps = new CompositeDocumentRecords(
            Extractor(new EntityScopedKnowledgeStore(_records, "org-a"), "a decides"),
            Extractor(new EntityScopedKnowledgeStore(_records, "org-b"), "b decides"));

        await steps.ExtractAsync("0002.md", Document, new Dictionary<string, string>());

        (await RecordsOf("org-a")).ShouldBe([("0002.md:record:decision:0", "a decides", "org-a")]);
        (await RecordsOf("org-b")).ShouldBe([("0002.md:record:decision:0", "b decides", "org-b")]);
        (await _records.ListAsync(new KnowledgeFilter())).Count.ShouldBe(2);
    }

    [Test]
    public async Task ProcessAsync_AgainThroughOneScopedStore_ReplacesOnlyThatEntitysChunksAndRecords()
    {
        await Processor("org-a", "a decides", "one", "two").ProcessAsync(new MemoryStream(), ".md", "0002.md");
        await Processor("org-b", "b decides", "one", "two").ProcessAsync(new MemoryStream(), ".md", "0002.md");

        await Processor("org-a", "a decides again", "one", "three").ProcessAsync(new MemoryStream(), ".md", "0002.md");

        (await ChunksOf("org-a")).ShouldBe(["one", "three"], ignoreOrder: true);
        (await ChunksOf("org-b")).ShouldBe(["one", "two"], ignoreOrder: true);
        (await RecordsOf("org-a")).Select(r => r.Text).ShouldBe(["a decides again"]);
        (await RecordsOf("org-b")).Select(r => r.Text).ShouldBe(["b decides"]);
        (await _chunks.ListAsync(new KnowledgeFilter())).Count.ShouldBe(4);
    }

    [Test]
    public async Task ProcessAsync_EveryChunkChangedThroughAScopedStoreOverACatalog_BuildsTheEntryFromTheNewChunks()
    {
        var model = new Scripted("""{"keywords":["k"],"category":"c","summary":"summary 1"}""");
        var catalog = new InMemoryKnowledgeCatalog(new InMemoryEmbedder());
        var scoped = new EntityScopedKnowledgeStore(new CatalogAwareKnowledgeStore(_chunks, catalog, new CatalogKeywordExtractor(model)), "org-a");
        await Processor(scoped, "one", "two", "three").ProcessAsync(new MemoryStream(), ".md", "0002.md");
        model.Reply = """{"keywords":["k"],"category":"c","summary":"summary 2"}""";

        await Processor(scoped, "four", "five").ProcessAsync(new MemoryStream(), ".md", "0002.md");

        var entry = (await catalog.GetAsync("0002.md"))!;
        entry.Summary.ShouldBe("summary 2");
        entry.ChunkCount.ShouldBe(2);
    }

    [Test]
    public async Task ByIdThroughAScopedStore_OneIdInTwoEntities_ReachesOnlyItsOwn()
    {
        var mine = new EntityScopedKnowledgeStore(_chunks, "org-a");
        var theirs = new EntityScopedKnowledgeStore(_chunks, "org-b");
        await mine.UpsertAsync([new KnowledgeDocument { Id = "doc-1", Text = "a plan" }]);
        await theirs.UpsertAsync([new KnowledgeDocument { Id = "doc-1", Text = "b plan" }]);

        var listed = (await mine.ListAsync(new KnowledgeFilter { ["id"] = "doc-1" })).Single();
        listed.Id.ShouldBe("doc-1");
        (await mine.SearchAsync("plan", new SearchOptions { Mode = SearchMode.Sparse })).Select(c => c.Id).ShouldBe(["doc-1"]);
        await mine.UpdateMetadataAsync(listed, new Dictionary<string, string> { ["kind"] = "done" });
        await theirs.DeleteAsync(new KnowledgeFilter { AnyOf = { ["id"] = ["doc-1"] } });

        var left = (await mine.ListAsync(new KnowledgeFilter { ["id"] = "doc-1" })).Single();
        (left.Text, left.Metadata["kind"]).ShouldBe(("a plan", "done"));
        (await theirs.ListAsync(new KnowledgeFilter())).ShouldBeEmpty();
        (await _chunks.ListAsync(new KnowledgeFilter())).Single().Metadata["entity_id"].ShouldBe("org-a");
    }

    [Test]
    public async Task SearchAsync_LinkedStoreOverAScopedStore_FollowsLinksByTheIdsItWasGiven()
    {
        var graph = new InMemoryDocumentLinkGraph();
        var mine = new EntityScopedKnowledgeStore(_chunks, "org-a");
        await new EntityScopedKnowledgeStore(_chunks, "org-b").UpsertAsync([new KnowledgeDocument { Id = "plan", Text = "b plan" }]);
        await mine.UpsertAsync(
        [
            new KnowledgeDocument { Id = "plan", Text = "a plan" },
            new KnowledgeDocument { Id = "budget", Text = "a budget" },
        ]);
        await graph.AddLinkAsync("plan", "budget", "references", weight: 1f);

        var found = await new LinkedKnowledgeStore(mine, graph).SearchAsync("plan", new SearchOptions { Mode = SearchMode.Sparse });

        found.Select(c => (c.Id, c.Text)).ShouldBe([("plan", "a plan"), ("budget", "a budget")], ignoreOrder: true);
    }

    private async Task<IReadOnlyList<(string Id, string Text, string EntityId)>> RecordsOf(string entityId) =>
        [.. (await new EntityScopedKnowledgeStore(_records, entityId).ListAsync(new KnowledgeFilter()).ConfigureAwait(false))
            .Select(c => (c.Id, c.Text, c.Metadata["entity_id"]))];

    private async Task<IReadOnlyList<string>> ChunksOf(string entityId)
    {
        var chunks = await new EntityScopedKnowledgeStore(_chunks, entityId).ListAsync(new KnowledgeFilter { ["source"] = "0002.md" }).ConfigureAwait(false);
        chunks.ShouldAllBe(c => c.Metadata["entity_id"] == entityId);
        return [.. chunks.Select(c => c.Text)];
    }

    /// <summary>A processor whose chunks and records go to stores scoped to <paramref name="entityId"/>.</summary>
    private DocumentProcessor Processor(string entityId, string decision, params string[] texts) =>
        new(new HttpClient(), [new OneDocument()], new FixedChunker(texts), new EntityScopedKnowledgeStore(_chunks, entityId))
        {
            Records = Extractor(new EntityScopedKnowledgeStore(_records, entityId), decision),
        };

    private static DocumentProcessor Processor(IKnowledgeStore chunks, params string[] texts) =>
        new(new HttpClient(), [new OneDocument()], new FixedChunker(texts), chunks);

    private static DatedRecordExtractor<Decision> Extractor(IKnowledgeStore store, string statement) =>
        new(new Scripted($$"""{"records": [{"Statement": "{{statement}}"}]}"""), store, new DatedRecordOptions<Decision>
        {
            Instructions = "Extract the decisions this document records.",
            Text = d => d.Statement,
            RecordType = "decision",
        });

    private sealed class Scripted(string reply) : IAgentModel
    {
        public string Reply { get; set; } = reply;

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentResponse { Text = Reply });
    }

    private sealed class OneDocument : IDocumentExtractor
    {
        public bool CanExtract(string fileExtension) => true;

        public Task<ExtractedDocument> ExtractAsync(Stream data, CancellationToken ct = default) => Task.FromResult(Document);
    }

    private sealed class FixedChunker(string[] texts) : IDocumentChunker
    {
        public IReadOnlyList<DocumentChunk> Chunk(ExtractedDocument document, ChunkingOptions? options = null) =>
            [.. texts.Select(t => new DocumentChunk(t, new Dictionary<string, string>()))];
    }
}
