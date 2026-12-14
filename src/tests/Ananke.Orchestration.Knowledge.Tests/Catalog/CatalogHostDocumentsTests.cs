using Ananke.Orchestration.Knowledge.Catalog;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Shouldly;

namespace Ananke.Orchestration.Knowledge.Tests.Catalog;

/// <summary>
/// A source's catalog entry is built and counted only from the chunks DocumentProcessor wrote, so a document of the
/// host's own stored under the source leaves it as it is.
/// </summary>
[TestFixture]
#pragma warning disable ANNKEEXP004 // the header keys are experimental
public class CatalogHostDocumentsTests
{
    private InMemoryKnowledgeStore _inner = null!;
    private InMemoryKnowledgeCatalog _catalog = null!;
    private Clock _clock = null!;
    private CatalogAwareKnowledgeStore _store = null!;

    [SetUp]
    public void SetUp()
    {
        var embedder = new InMemoryEmbedder();
        _inner = new InMemoryKnowledgeStore(embedder);
        _catalog = new InMemoryKnowledgeCatalog(embedder);
        _clock = new Clock { Now = DateTimeOffset.Parse("2026-12-01T00:00:00Z") };
        _store = new CatalogAwareKnowledgeStore(_inner, _catalog, timeProvider: _clock);
    }

    [Test]
    public async Task UpsertAsync_ANoteUnderAnIndexedSource_LeavesItsEntryAsItWas()
    {
        await _store.UpsertAsync([Processed("adr-9:chunk:a", "Use Postgres 17"), Processed("adr-9:chunk:b", "Because of JSON")]);
        var before = (await _catalog.GetAsync("adr-9"))!;
        _clock.Now += TimeSpan.FromDays(1);

        await _store.UpsertAsync([Note("adr-9:note", "Reviewed by the platform team")]);

        var after = (await _catalog.GetAsync("adr-9"))!;
        after.ChunkCount.ShouldBe(2);
        after.Summary.ShouldBe(before.Summary);
        after.IndexedAt.ShouldBe(before.IndexedAt);
        after.EffectiveAt.ShouldBe(DateTimeOffset.Parse("2026-11-20T00:00:00Z"));
        after.Replaces.ShouldBe(["adr-7"]);
        after.Fields.ShouldBe(before.Fields);
        (await _catalog.GetAsync("adr-7"))!.SupersededBy.ShouldBe("adr-9");
    }

    [Test]
    public async Task UpsertAsync_ANoteBesideTheProcessorsChunks_IsNotCounted()
    {
        await _store.UpsertAsync([Note("adr-9:note", "Reviewed"), Processed("adr-9:chunk:a", "Use Postgres 17")]);

        var entry = (await _catalog.GetAsync("adr-9"))!;
        entry.ChunkCount.ShouldBe(1);
        entry.EffectiveAt.ShouldBe(DateTimeOffset.Parse("2026-11-20T00:00:00Z"));
    }

    [Test]
    public async Task UpsertAsync_ASourceWithNoProcessorsChunks_GetsAnEntryFromEverything()
    {
        await _store.UpsertAsync([Note("adr-9:1", "one"), Note("adr-9:2", "two")]);
        await _store.UpsertAsync([Note("adr-9:3", "three")]);

        (await _catalog.GetAsync("adr-9"))!.ChunkCount.ShouldBe(3);
    }

    [Test]
    public async Task DeleteAsync_TheProcessorsChunksWithANoteLeft_RemovesTheEntry()
    {
        await _store.UpsertAsync([Processed("adr-9:chunk:a", "Use Postgres 17"), Note("adr-9:note", "Reviewed")]);

        await _store.DeleteAsync(new KnowledgeFilter { ["source"] = "adr-9", [DocumentHeaderOptions.DocumentChunkKey] = "true" });

        (await _catalog.GetAsync("adr-9")).ShouldBeNull();
        (await _inner.ListAsync(new KnowledgeFilter { ["source"] = "adr-9" })).Count.ShouldBe(1);
    }

    [Test]
    public async Task DeleteAsync_OneOfTheProcessorsChunksWithANoteLeft_CountsTheProcessorsChunksLeft()
    {
        await _store.UpsertAsync([Processed("adr-9:chunk:a", "one"), Processed("adr-9:chunk:b", "two"), Note("adr-9:note", "Reviewed")]);

        await _store.DeleteAsync(new KnowledgeFilter { ["source"] = "adr-9", ["id"] = "adr-9:chunk:b" });

        (await _catalog.GetAsync("adr-9"))!.ChunkCount.ShouldBe(1);
    }

    [Test]
    public async Task DeleteAsync_TheLastProcessorsChunkByIdWithANoteLeft_RemovesTheEntry()
    {
        await _store.UpsertAsync([Processed("adr-9:chunk:a", "Use Postgres 17"), Note("adr-9:note", "Reviewed")]);

        await _store.DeleteAsync(new KnowledgeFilter { ["source"] = "adr-9", ["id"] = "adr-9:chunk:a" });

        (await _catalog.GetAsync("adr-9")).ShouldBeNull();
        (await _inner.ListAsync(new KnowledgeFilter { ["source"] = "adr-9" })).Count.ShouldBe(1);
    }

    [Test]
    public async Task DeleteAsync_TheProcessorsChunksOfASourceWithNone_LeavesItsEntry()
    {
        await _store.UpsertAsync([Note("adr-9:1", "one"), Note("adr-9:2", "two")]);

        await _store.DeleteAsync(new KnowledgeFilter { ["source"] = "adr-9", [DocumentHeaderOptions.DocumentChunkKey] = "true" });

        (await _catalog.GetAsync("adr-9"))!.ChunkCount.ShouldBe(2);
    }

    private static KnowledgeDocument Processed(string id, string text) => new()
    {
        Id = id,
        Text = text,
        Metadata = new Dictionary<string, string>
        {
            ["source"] = "adr-9",
            ["id"] = id,
            [DocumentHeaderOptions.DocumentChunkKey] = "true",
            [DocumentHeaderOptions.EffectiveAtKey] = "2026-11-20",
            [DocumentHeaderOptions.HeaderFieldsKey] = """["status"]""",
            ["status"] = "accepted",
            [DocumentHeaderOptions.ReplacesSourcesKey] = """["adr-7"]""",
        },
    };

    private static KnowledgeDocument Note(string id, string text) => new()
    {
        Id = id,
        Text = text,
        Metadata = new Dictionary<string, string> { ["source"] = "adr-9", ["id"] = id },
    };

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
#pragma warning restore ANNKEEXP004
