using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge.Catalog;
using Ananke.Orchestration.Knowledge.Embeddings;
using Shouldly;

namespace Ananke.Orchestration.Knowledge.Tests.Catalog;

/// <summary>A re-index that writes only some of a document's chunks keeps the document's whole entry.</summary>
[TestFixture]
public class CatalogPartialReindexTests
{
    private InMemoryKnowledgeStore _inner = null!;
    private InMemoryKnowledgeCatalog _catalog = null!;
    private CountingModel _model = null!;

    [SetUp]
    public void SetUp()
    {
        var embedder = new InMemoryEmbedder();
        _inner = new InMemoryKnowledgeStore(embedder);
        _catalog = new InMemoryKnowledgeCatalog(embedder);
        _model = new CountingModel();
    }

    [Test]
    public async Task UpsertAsync_OneOfThreeChunksWrittenAgain_KeepsTheCountAndTheFirstSummaryWithNoExtractorCall()
    {
        var store = Store(_inner);
        await store.UpsertAsync([Chunk("a1", "one"), Chunk("a2", "two"), Chunk("a3", "three")]);
        var first = (await _catalog.GetAsync("doc-a"))!;

        await store.UpsertAsync([Chunk("a2", "two, edited")]);

        var entry = (await _catalog.GetAsync("doc-a"))!;
        entry.ChunkCount.ShouldBe(3);
        entry.Summary.ShouldBe(first.Summary);
        entry.Keywords.ShouldBe(first.Keywords);
        entry.Category.ShouldBe(first.Category);
        _model.Calls.ShouldBe(1);
    }

    [Test]
    public async Task UpsertAsync_AFirstIndex_BuildsTheEntryFromTheBatch()
    {
        await Store(_inner).UpsertAsync([Chunk("a1", "one"), Chunk("a2", "two"), Chunk("a3", "three")]);

        var entry = (await _catalog.GetAsync("doc-a"))!;
        entry.ChunkCount.ShouldBe(3);
        entry.Summary.ShouldBe("summary 1");
        _model.Calls.ShouldBe(1);
    }

    [Test]
    public async Task UpsertAsync_EveryChunkOfTheSourceWrittenAgain_BuildsTheEntryFromTheBatch()
    {
        var store = Store(_inner);
        await store.UpsertAsync([Chunk("a1", "one"), Chunk("a2", "two"), Chunk("a3", "three")]);

        await store.UpsertAsync([Chunk("a1", "one, edited"), Chunk("a2", "two, edited"), Chunk("a3", "three, edited")]);

        var entry = (await _catalog.GetAsync("doc-a"))!;
        entry.ChunkCount.ShouldBe(3);
        entry.Summary.ShouldBe("summary 2");
        _model.Calls.ShouldBe(2);
        _model.LastText!.ShouldContain("one, edited");
    }

    [Test]
    public async Task UpsertAsync_OverAStoreThatCantList_BuildsTheEntryFromTheBatch()
    {
        var store = Store(new SearchOnly(_inner));
        await store.UpsertAsync([Chunk("a1", "one"), Chunk("a2", "two"), Chunk("a3", "three")]);

        await store.UpsertAsync([Chunk("a2", "two, edited")]);

        var entry = (await _catalog.GetAsync("doc-a"))!;
        entry.ChunkCount.ShouldBe(1);
        entry.Summary.ShouldBe("summary 2");
        _model.Calls.ShouldBe(2);
    }

    [Test]
    public async Task UpsertAsync_SomeChunksOfASourceWithAnEmptyEntry_CallsTheExtractor()
    {
        await _inner.UpsertAsync([Chunk("a1", "one"), Chunk("a2", "two"), Chunk("a3", "three")]);
        await _catalog.IndexAsync(new CatalogEntry
        {
            Source = "doc-a",
            Summary = string.Empty,
            Keywords = [],
            IndexedAt = DateTimeOffset.UnixEpoch,
            ChunkCount = 3,
        });

        await Store(_inner).UpsertAsync([Chunk("a2", "two, edited")]);

        var entry = (await _catalog.GetAsync("doc-a"))!;
        entry.Summary.ShouldBe("summary 1");
        entry.ChunkCount.ShouldBe(3);
        _model.Calls.ShouldBe(1);
    }

    [Test]
    public async Task UpsertAsync_SomeChunksOfASourceWithNoEntry_CountsTheChunksStored()
    {
        await _inner.UpsertAsync([Chunk("a1", "one"), Chunk("a2", "two"), Chunk("a3", "three")]);

        await Store(_inner).UpsertAsync([Chunk("a2", "two, edited")]);

        var entry = (await _catalog.GetAsync("doc-a"))!;
        entry.ChunkCount.ShouldBe(3);
        _model.Calls.ShouldBe(1);
    }

    [Test]
    public async Task DeleteAsync_NarrowedToSomeChunks_CountsTheChunksLeft()
    {
        var store = Store(_inner);
        await store.UpsertAsync([Chunk("a1", "one"), Chunk("a2", "two"), Chunk("a3", "three")]);

        await store.DeleteAsync(new KnowledgeFilter { ["source"] = "doc-a", ["id"] = "a3" });

        (await _catalog.GetAsync("doc-a"))!.ChunkCount.ShouldBe(2);
    }

    private CatalogAwareKnowledgeStore Store(IKnowledgeStore inner) =>
        new(inner, _catalog, new CatalogKeywordExtractor(_model));

    private static KnowledgeDocument Chunk(string id, string text) => new()
    {
        Id = id,
        Text = text,
        Metadata = new Dictionary<string, string> { ["source"] = "doc-a", ["id"] = id },
    };

    /// <summary>A model that answers each call with a numbered summary, and counts the calls.</summary>
    private sealed class CountingModel : IAgentModel
    {
        public int Calls { get; private set; }

        public string? LastText { get; private set; }

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Calls++;
            LastText = request.Messages[0].Content;
            return Task.FromResult(new AgentResponse
            {
                Text = $$"""{"keywords":["k{{Calls}}"],"category":"c{{Calls}}","summary":"summary {{Calls}}"}""",
            });
        }
    }

    /// <summary>A store that searches but can't list.</summary>
    private sealed class SearchOnly(IKnowledgeStore inner) : IKnowledgeStore
    {
        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default) =>
            inner.SearchAsync(query, options, ct);

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) => inner.UpsertAsync(documents, ct);

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) => inner.DeleteAsync(filter, ct);
    }
}
