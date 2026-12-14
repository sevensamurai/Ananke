using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Catalog;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Tools;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary><see cref="KnowledgeSearchTool"/>'s results as the model reads them.</summary>
[TestFixture]
public class KnowledgeSearchToolTests
{
    private static KnowledgeChunk Chunk(Dictionary<string, string> metadata) =>
        new() { Id = "rfc7231:chunk:0", Text = "HTTP/1.1 semantics", Score = 0.9f, Metadata = metadata };

    [Test]
    public void FormatResults_ADatedSupersededResult_SaysItsDateAndWhatSupersedesIt()
    {
        var text = KnowledgeSearchTool.FormatResults([Chunk(new()
        {
            ["source"] = "rfc7231",
            ["effective_at"] = "2014-06-01T00:00:00.0000000+00:00",
            ["superseded_by"] = "rfc9110",
        })]);

        text.ShouldContain("Source: rfc7231\nDate: 2014-06-01\nSuperseded by: rfc9110\nHTTP/1.1 semantics", Case.Sensitive);
    }

    [Test]
    public void FormatResults_NeitherInTheMetadata_SaysNeither()
    {
        var text = KnowledgeSearchTool.FormatResults([Chunk(new() { ["source"] = "rfc9110" })]);

        text.ShouldNotContain("Date:");
        text.ShouldNotContain("Superseded by:");
    }

    [Test]
    public void FormatResults_ADateThatDoesNotParse_PrintsItAsItIs()
    {
        var text = KnowledgeSearchTool.FormatResults([Chunk(new() { ["effective_at"] = "before the second draft" })]);

        text.ShouldContain("Date: before the second draft");
    }

    [TestCase("03/04/2026", "03/04/2026")]
    [TestCase("today", "today")]
    [TestCase("2026-03-04", "2026-03-04")]
    [TestCase("2026-03-04T10:00:00Z", "2026-03-04")]
    public void FormatResults_ADate_IsADayOnlyAsTheListingReadsOne(string value, string printed)
    {
        var text = KnowledgeSearchTool.FormatResults([Chunk(new() { ["effective_at"] = value })]);

        text.ShouldContain($"Date: {printed}{Environment.NewLine}", Case.Sensitive);
    }

    [Test]
    public async Task SearchKnowledge_InKnowledgeTools_SaysWhatSupersedesAResult()
    {
        var store = new StubStore([Chunk(new() { ["source"] = "rfc7231", ["superseded_by"] = "rfc9110" })]);
        using var http = new HttpClient();
        var processor = new DocumentProcessor(http, [], new SlidingWindowChunker(), store);

        var result = await KnowledgeTools.Create(processor, store).Tools["search_knowledge"]
            .ExecuteAsync(new Dictionary<string, object?> { ["query"] = "HTTP semantics" });

        result.Value.ShouldContain("Superseded by: rfc9110");
    }

    [Test]
    public async Task SearchKnowledge_TheNewerDocumentDeleted_SaysNothingSupersedesTheOlder()
    {
        var store = new CatalogAwareKnowledgeStore(new InMemoryKnowledgeStore(new InMemoryEmbedder()), new InMemoryKnowledgeCatalog(new InMemoryEmbedder()));
        await store.UpsertAsync([Document("rfc7231", "HTTP/1.1 semantics")]);
        await store.UpsertAsync([Document("rfc9110", "HTTP semantics", new() { ["replaces_sources"] = "[\"rfc7231\"]" })]);
        await store.DeleteAsync(new KnowledgeFilter { ["source"] = "rfc9110" });
        using var http = new HttpClient();
        var processor = new DocumentProcessor(http, [], new SlidingWindowChunker(), store);

        var result = await KnowledgeTools.Create(processor, store).Tools["search_knowledge"]
            .ExecuteAsync(new Dictionary<string, object?> { ["query"] = "HTTP semantics" });

        result.Value.ShouldContain("Source: rfc7231");
        result.Value.ShouldNotContain("Superseded by:");
    }

    private static KnowledgeDocument Document(string source, string text, Dictionary<string, string>? metadata = null) =>
        new() { Id = $"{source}:chunk:0", Text = text, Metadata = new Dictionary<string, string>(metadata ?? []) { ["source"] = source } };

    private sealed class StubStore(IReadOnlyList<KnowledgeChunk> results) : IKnowledgeStore
    {
        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult(results);

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) => Task.CompletedTask;
    }
}
