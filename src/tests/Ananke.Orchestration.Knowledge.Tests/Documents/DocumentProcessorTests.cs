using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge.Catalog;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Shouldly;

#pragma warning disable ANNKEEXP004 // DocumentHeaderOptions' keys and listing are experimental

namespace Ananke.Orchestration.Knowledge.Tests.Documents;

[TestFixture]
public class DocumentProcessorTests
{
    private static Stream EmptyStream() => new MemoryStream();

    private static ExtractedDocument OneSection(string text = "hello world") =>
        new([new ExtractedSection(text)]);

    [Test]
    public void Constructor_NullHttpClient_Throws() =>
        Should.Throw<ArgumentNullException>(() =>
            new DocumentProcessor(null!, [], new FakeChunker([]), new FakeKnowledgeStore()));

    [Test]
    public void Constructor_NullExtractors_Throws() =>
        Should.Throw<ArgumentNullException>(() =>
            new DocumentProcessor(new HttpClient(), null!, new FakeChunker([]), new FakeKnowledgeStore()));

    [Test]
    public void Constructor_NullChunker_Throws() =>
        Should.Throw<ArgumentNullException>(() =>
            new DocumentProcessor(new HttpClient(), [], null!, new FakeKnowledgeStore()));

    [Test]
    public void Constructor_NullStore_Throws() =>
        Should.Throw<ArgumentNullException>(() =>
            new DocumentProcessor(new HttpClient(), [], new FakeChunker([]), null!));

    [Test]
    public async Task ProcessAsync_NullData_Throws()
    {
        var processor = new DocumentProcessor(new HttpClient(), [], new FakeChunker([]), new FakeKnowledgeStore());

        await Should.ThrowAsync<ArgumentNullException>(() =>
            processor.ProcessAsync(null!, ".md", "source-1"));
    }

    [Test]
    public async Task ProcessAsync_BlankFileExtension_Throws()
    {
        var processor = new DocumentProcessor(new HttpClient(), [], new FakeChunker([]), new FakeKnowledgeStore());

        await Should.ThrowAsync<ArgumentException>(() =>
            processor.ProcessAsync(EmptyStream(), "  ", "source-1"));
    }

    [Test]
    public async Task ProcessAsync_BlankSourceId_Throws()
    {
        var processor = new DocumentProcessor(new HttpClient(), [], new FakeChunker([]), new FakeKnowledgeStore());

        await Should.ThrowAsync<ArgumentException>(() =>
            processor.ProcessAsync(EmptyStream(), ".md", ""));
    }

    [Test]
    public async Task ProcessAsync_NoMatchingExtractor_ThrowsNamingRegisteredExtractors()
    {
        var extractor = new FakeExtractor(canExtract: false, OneSection());
        var processor = new DocumentProcessor(
            new HttpClient(), [extractor], new FakeChunker([]), new FakeKnowledgeStore());

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            processor.ProcessAsync(EmptyStream(), ".pdf", "source-1"));

        ex.Message.ShouldContain(".pdf");
        ex.Message.ShouldContain(nameof(FakeExtractor));
    }

    [Test]
    public async Task ProcessAsync_ExtractionYieldsZeroSections_Throws()
    {
        var extractor = new FakeExtractor(canExtract: true, new ExtractedDocument([]));
        var processor = new DocumentProcessor(
            new HttpClient(), [extractor], new FakeChunker([]), new FakeKnowledgeStore());

        await Should.ThrowAsync<InvalidOperationException>(() =>
            processor.ProcessAsync(EmptyStream(), ".md", "source-1"));
    }

    [Test]
    public async Task ProcessAsync_ChunkingYieldsZeroChunks_Throws()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var processor = new DocumentProcessor(
            new HttpClient(), [extractor], new FakeChunker([]), new FakeKnowledgeStore());

        await Should.ThrowAsync<InvalidOperationException>(() =>
            processor.ProcessAsync(EmptyStream(), ".md", "source-1"));
    }

    [Test]
    public async Task ProcessAsync_StoreThatCannotList_DeletesBySourceAndMarkerBeforeUpserting()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker([new DocumentChunk("chunk text", new Dictionary<string, string>())]);
        var store = new FakeKnowledgeStore();
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, store);

        await processor.ProcessAsync(EmptyStream(), ".md", "source-1");

        store.DeleteCalls.Count.ShouldBe(1);
        store.DeleteCalls[0].ShouldBe(new KnowledgeFilter
        {
            ["source"] = "source-1",
            [DocumentHeaderOptions.DocumentChunkKey] = "true",
        });
        store.UpsertCalls.Count.ShouldBe(1);
    }

    [Test]
    public async Task ProcessAsync_EveryChunk_CarriesTheMarker()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker(
        [
            new DocumentChunk("first", new Dictionary<string, string>()),
            new DocumentChunk("second", new Dictionary<string, string> { [DocumentHeaderOptions.DocumentChunkKey] = "no" }),
        ]);
        var store = new FakeKnowledgeStore();
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, store);

        await processor.ProcessAsync(EmptyStream(), ".md", "source-1",
            tags: new Dictionary<string, string> { [DocumentHeaderOptions.DocumentChunkKey] = "no" });

        store.UpsertCalls[0].ShouldAllBe(d => d.Metadata[DocumentHeaderOptions.DocumentChunkKey] == "true");
    }

    [Test]
    public async Task ProcessAsync_IndexedAgain_LeavesWhatElseIsStoredUnderTheSource()
    {
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        var processor = new DocumentProcessor(new HttpClient(), [new FakeExtractor(canExtract: true, OneSection())],
            new FakeChunker([new DocumentChunk("one", new Dictionary<string, string>()), new DocumentChunk("two", new Dictionary<string, string>())]),
            store);
        await processor.ProcessAsync(EmptyStream(), ".md", "source-1");
        await store.UpsertAsync([Unmarked("source-1:record:0"), Unmarked("source-1:note")]);

        var again = new DocumentProcessor(new HttpClient(), [new FakeExtractor(canExtract: true, OneSection())],
            new FakeChunker([new DocumentChunk("one, edited", new Dictionary<string, string>())]),
            store);
        await again.ProcessAsync(EmptyStream(), ".md", "source-1");

        var stored = await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" });
        stored.Select(c => c.Id).ShouldBe([Id("one edited"), "source-1:note", "source-1:record:0"], ignoreOrder: true);
        stored.Single(c => c.Id == Id("one edited")).Text.ShouldBe("one, edited");
    }

    [Test]
    public async Task ProcessAsync_ChunksIndexedWithPositionalIds_AreDeletedWithTheSourcesOwnOnly()
    {
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        await store.UpsertAsync(
        [
            // The first few as written when chunks carried the marker and their ids were still positions.
            .. Enumerable.Range(0, 300).Select(i => i < 3
                ? Unmarked($"source-1:chunk:{i}") with
                {
                    Metadata = new Dictionary<string, string> { ["source"] = "source-1", [DocumentHeaderOptions.DocumentChunkKey] = "true" },
                }
                : Unmarked($"source-1:chunk:{i}")),
            Unmarked("source-1:chunk:notes"),
            Unmarked("source-1:record:0"),
            Unmarked("source-2:chunk:3", source: "source-2"),
        ]);
        var processor = new DocumentProcessor(new HttpClient(), [new FakeExtractor(canExtract: true, OneSection())],
            new FakeChunker([new DocumentChunk("one", new Dictionary<string, string>()), new DocumentChunk("two", new Dictionary<string, string>())]),
            store);

        await processor.ProcessAsync(EmptyStream(), ".md", "source-1");

        (await store.ListAsync(new KnowledgeFilter())).Select(c => c.Id).ShouldBe(
            [Id("one"), Id("two"), "source-1:chunk:notes", "source-1:record:0", "source-2:chunk:3"], ignoreOrder: true);
    }

    /// <summary>A document stored under a source by something other than the processor: it carries no marker.</summary>
    private static KnowledgeDocument Unmarked(string id, string source = "source-1") => new()
    {
        Id = id,
        Text = $"stored as {id}",
        Metadata = new Dictionary<string, string> { ["source"] = source },
    };

    [Test]
    public async Task ProcessAsync_ChunkIds_AreTheSourceAndAHashOfTheNormalisedText()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker(
        [
            new DocumentChunk("first", new Dictionary<string, string>()),
            new DocumentChunk("  Hello,   WORLD!\n", new Dictionary<string, string>())
        ]);
        var store = new FakeKnowledgeStore();
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, store);

        await processor.ProcessAsync(EmptyStream(), ".md", "source-1");

        var upserted = store.UpsertCalls[0].ToList();
        upserted.Select(d => d.Id).ShouldBe([$"source-1:chunk:{Hash("first")}", $"source-1:chunk:{Hash("hello world")}"]);
        upserted[0].Text.ShouldBe("first");
        upserted[1].Text.ShouldBe("  Hello,   WORLD!\n");
    }

    [Test]
    public async Task ProcessAsync_TextDifferingInCasePunctuationSpacingOrHeaderDate_GivesTheSameIds()
    {
        var first = await IdsAsync(["The plan: ship on Monday.", "Second part, as before"], "2026-11-01");
        var second = await IdsAsync(["the PLAN — ship   on monday", "second part as before!"], "2026-12-08");

        second.ShouldBe(first);
        first.Distinct().Count().ShouldBe(2);

        static async Task<IReadOnlyList<string>> IdsAsync(string[] texts, string date)
        {
            var store = new FakeKnowledgeStore();
            var processor = new DocumentProcessor(new HttpClient(), [new FakeExtractor(canExtract: true, OneSection())],
                new FakeChunker([.. texts.Select(t => new DocumentChunk(t, new Dictionary<string, string>()))]), store)
            {
                Headers = new DocumentHeaderOptions { Read = _ => new Dictionary<string, string>(), Fields = ["Date"], DateField = "Date" },
            };
            await processor.ProcessAsync(EmptyStream(), ".md", "source-1", tags: new Dictionary<string, string> { ["Date"] = date });
            store.UpsertCalls[0].ShouldAllBe(d => d.Text.StartsWith($"[Date: {date}]\n"));
            return [.. store.UpsertCalls[0].Select(d => d.Id)];
        }
    }

    [Test]
    public async Task ProcessAsync_TextComposedOrDecomposedOrBeyondTheBasicPlane_GivesIdsByItsLetters()
    {
        var store = new FakeKnowledgeStore();
        var processor = Processor(store, "Café opens", "Café opens", "\U00010330\U00010331", "\U00010332\U00010333");

        await processor.ProcessAsync(EmptyStream(), ".md", "source-1");

        store.UpsertCalls[0].Select(d => d.Id).ShouldBe(
        [
            Id("café opens"), $"{Id("café opens")}-2", Id("\U00010330\U00010331"), Id("\U00010332\U00010333"),
        ]);
    }

    [Test]
    public async Task ProcessAsync_EditedDocumentIndexedAgain_WritesOnlyWhatChangedAndDeletesWhatIsGone()
    {
        var store = new CountingStore(new InMemoryKnowledgeStore(new InMemoryEmbedder()));
        await Processor(store, "one", "two", "three").ProcessAsync(EmptyStream(), ".md", "source-1");
        var before = (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).ToDictionary(c => c.Text, c => c.Id);
        store.Upserted.Clear();

        var result = await Processor(store, "one", "two, edited", "three", "four").ProcessAsync(EmptyStream(), ".md", "source-1");

        store.Upserted.ShouldBe([Id("two edited"), Id("four")], ignoreOrder: true);
        store.MetadataUpdates.ShouldBeEmpty();
        var after = (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).ToDictionary(c => c.Text, c => c.Id);
        after.Keys.ShouldBe(["one", "two, edited", "three", "four"], ignoreOrder: true);
        after["one"].ShouldBe(before["one"]);
        after["three"].ShouldBe(before["three"]);
        result.Chunks.ShouldBe(4);
    }

    [Test]
    public async Task ProcessAsync_UnchangedDocumentIndexedAgain_WritesNothing()
    {
        var store = new CountingStore(new InMemoryKnowledgeStore(new InMemoryEmbedder()));
        await Processor(store, "one", "two").ProcessAsync(EmptyStream(), ".md", "source-1");
        store.Upserted.Clear();
        store.Deletes.Clear();

        await Processor(store, "one", "two").ProcessAsync(EmptyStream(), ".md", "source-1");

        store.Upserted.ShouldBeEmpty();
        store.MetadataUpdates.ShouldBeEmpty();
        (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Count.ShouldBe(2);
    }

    [Test]
    public async Task ProcessAsync_KeptChunk_KeepsMetadataSomethingElseGaveItAndTakesTheProcessorsChanges()
    {
        var store = new CountingStore(new InMemoryKnowledgeStore(new InMemoryEmbedder()));
        await Processor(store, "one").ProcessAsync(EmptyStream(), ".md", "source-1",
            tags: new Dictionary<string, string> { ["team"] = "platform", ["owner"] = "ana" });
        var listed = (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Single();
        await store.UpdateMetadataAsync(listed, new Dictionary<string, string>(listed.Metadata) { ["note"] = "checked" });
        store.Upserted.Clear();
        store.MetadataUpdates.Clear();

        await Processor(store, "one").ProcessAsync(EmptyStream(), ".md", "source-1",
            tags: new Dictionary<string, string> { ["team"] = "search" });

        store.Upserted.ShouldBeEmpty();
        store.MetadataUpdates.ShouldBe([Id("one")]);
        var kept = (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Single();
        kept.Id.ShouldBe(listed.Id);
        kept.Metadata["note"].ShouldBe("checked");
        kept.Metadata["team"].ShouldBe("search");
        kept.Metadata.ShouldNotContainKey("owner");
    }

    [Test]
    public async Task ProcessAsync_KeptChunkWhoseHeaderChanged_IsWrittenWithTheMetadataSomethingElseGaveIt()
    {
        var store = new CountingStore(new InMemoryKnowledgeStore(new InMemoryEmbedder()));
        await Dated(store, "2026-11-01");
        var listed = (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Single();
        await store.UpdateMetadataAsync(listed, new Dictionary<string, string>(listed.Metadata) { ["note"] = "checked" });
        store.Upserted.Clear();

        await Dated(store, "2026-12-08");

        store.Upserted.ShouldBe([listed.Id]);
        var kept = (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Single();
        kept.Id.ShouldBe(listed.Id);
        kept.Text.ShouldBe("[Date: 2026-12-08]\none");
        kept.Metadata["Date"].ShouldBe("2026-12-08");
        kept.Metadata["note"].ShouldBe("checked");

        static Task Dated(IKnowledgeStore store, string date) =>
            new DocumentProcessor(new HttpClient(), [new FakeExtractor(canExtract: true, OneSection())],
                new FakeChunker([new DocumentChunk("one", new Dictionary<string, string>())]), store)
            {
                Headers = new DocumentHeaderOptions { Read = _ => new Dictionary<string, string>(), Fields = ["Date"], DateField = "Date" },
            }.ProcessAsync(EmptyStream(), ".md", "source-1", tags: new Dictionary<string, string> { ["Date"] = date });
    }

    [Test]
    public async Task ProcessAsync_SameTextTwice_GivesTwoIdsStableAcrossAReIndex()
    {
        var store = new CountingStore(new InMemoryKnowledgeStore(new InMemoryEmbedder()));
        await Processor(store, "repeat", "between", "Repeat.").ProcessAsync(EmptyStream(), ".md", "source-1");
        var first = (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Select(c => c.Id).ToList();
        store.Upserted.Clear();

        await Processor(store, "repeat", "between", "Repeat.").ProcessAsync(EmptyStream(), ".md", "source-1");

        first.ShouldBe([Id("between"), Id("repeat"), $"{Id("repeat")}-2"], ignoreOrder: true);
        (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Select(c => c.Id).ShouldBe(first, ignoreOrder: true);
        store.Upserted.ShouldBeEmpty();
    }

    [Test]
    public async Task ProcessAsync_UpsertThrowsOnAReIndex_KeepsEveryChunkStoredBefore()
    {
        var embedder = new FailingEmbedder();
        var store = new InMemoryKnowledgeStore(embedder);
        await Processor(store, "one", "two", "three").ProcessAsync(EmptyStream(), ".md", "source-1");
        await store.UpsertAsync([Unmarked("source-1:chunk:0")]);
        var before = await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" });
        embedder.Fail = true;

        await Should.ThrowAsync<InvalidOperationException>(() =>
            Processor(store, "one", "two, edited", "four").ProcessAsync(EmptyStream(), ".md", "source-1"));

        var after = await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" });
        after.Select(c => (c.Id, c.Text)).ShouldBe(before.Select(c => (c.Id, c.Text)), ignoreOrder: true);
        after.Count.ShouldBe(4);
    }

    [Test]
    public async Task ProcessAsync_EveryChunkChangedOnAReIndex_BuildsTheCatalogEntryFromTheNewChunks()
    {
        var model = new CountingModel();
        var catalog = new InMemoryKnowledgeCatalog(new InMemoryEmbedder());
        var store = new CatalogAwareKnowledgeStore(
            new InMemoryKnowledgeStore(new InMemoryEmbedder()), catalog, new CatalogKeywordExtractor(model));
        await Processor(store, "one", "two", "three").ProcessAsync(EmptyStream(), ".md", "source-1");

        await Processor(store, "four", "five").ProcessAsync(EmptyStream(), ".md", "source-1");

        var entry = (await catalog.GetAsync("source-1"))!;
        entry.Summary.ShouldBe("summary 2");
        entry.ChunkCount.ShouldBe(2);
        model.Calls.ShouldBe(2);
        model.LastText!.ShouldContain("four");
        (await store.ListAsync(new KnowledgeFilter { ["source"] = "source-1" })).Select(c => c.Text).ShouldBe(["four", "five"], ignoreOrder: true);
    }

    [Test]
    public async Task ProcessAsync_SomeChunksKeptOnAReIndex_KeepsTheCatalogSummaryAndCountsTheChunksLeft()
    {
        var model = new CountingModel();
        var catalog = new InMemoryKnowledgeCatalog(new InMemoryEmbedder());
        var store = new CatalogAwareKnowledgeStore(
            new InMemoryKnowledgeStore(new InMemoryEmbedder()), catalog, new CatalogKeywordExtractor(model));
        await Processor(store, "one", "two", "three").ProcessAsync(EmptyStream(), ".md", "source-1");

        await Processor(store, "one", "four").ProcessAsync(EmptyStream(), ".md", "source-1");

        var entry = (await catalog.GetAsync("source-1"))!;
        entry.Summary.ShouldBe("summary 1");
        entry.ChunkCount.ShouldBe(2);
        model.Calls.ShouldBe(1);
    }

    private static string Hash(string normalised) =>
        Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalised)))[..16];

    /// <summary>The id of a chunk of <c>source-1</c> whose text normalises to <paramref name="normalised"/>.</summary>
    private static string Id(string normalised) => $"source-1:chunk:{Hash(normalised)}";

    private static DocumentProcessor Processor(IKnowledgeStore store, params string[] texts) =>
        new(new HttpClient(), [new FakeExtractor(canExtract: true, OneSection())],
            new FakeChunker([.. texts.Select(t => new DocumentChunk(t, new Dictionary<string, string>()))]), store);

    [Test]
    public async Task ProcessAsync_DescriptionAndTags_AreMergedIntoChunkMetadata()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker(
            [new DocumentChunk("text", new Dictionary<string, string> { ["page"] = "1" })]);
        var store = new FakeKnowledgeStore();
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, store);

        await processor.ProcessAsync(
            EmptyStream(), ".md", "source-1",
            description: "a test doc",
            tags: new Dictionary<string, string> { ["team"] = "platform" });

        var metadata = store.UpsertCalls[0].Single().Metadata;
        metadata["source"].ShouldBe("source-1");
        metadata["page"].ShouldBe("1");
        metadata["description"].ShouldBe("a test doc");
        metadata["team"].ShouldBe("platform");
    }

    [Test]
    public async Task ProcessAsync_TagsDoNotOverwriteExistingChunkMetadata()
    {
        // The chunk itself already carries "source" from the chunker's own metadata (unusual,
        // but the merge order matters): DocumentProcessor's own "source" write happens first,
        // via TryAdd for tags — so a caller-supplied tag with the same key must lose.
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker(
            [new DocumentChunk("text", new Dictionary<string, string> { ["page"] = "1" })]);
        var store = new FakeKnowledgeStore();
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, store);

        await processor.ProcessAsync(
            EmptyStream(), ".md", "source-1",
            tags: new Dictionary<string, string> { ["source"] = "should-not-win" });

        store.UpsertCalls[0].Single().Metadata["source"].ShouldBe("source-1");
    }

    [Test]
    public async Task ProcessAsync_HappyPath_ReturnsCorrectProcessingResult()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker(
        [
            new DocumentChunk("a", new Dictionary<string, string>()),
            new DocumentChunk("b", new Dictionary<string, string>())
        ]);
        var store = new FakeKnowledgeStore();
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, store);

        var result = await processor.ProcessAsync(EmptyStream(), ".md", "source-1", description: "desc");

        result.Sections.ShouldBe(1);
        result.Chunks.ShouldBe(2);
        result.Source.ShouldBe("source-1");
        result.Description.ShouldBe("desc");
    }

    [Test]
    public async Task ProcessAsync_NoDescription_ReturnsEmptyStringNotNull()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker([new DocumentChunk("a", new Dictionary<string, string>())]);
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, new FakeKnowledgeStore());

        var result = await processor.ProcessAsync(EmptyStream(), ".md", "source-1");

        result.Description.ShouldBe(string.Empty);
    }

    [Test]
    public async Task ProcessAsync_CancellationToken_IsForwardedToExtractorAndStore()
    {
        var extractor = new FakeExtractor(canExtract: true, OneSection());
        var chunker = new FakeChunker([new DocumentChunk("a", new Dictionary<string, string>())]);
        var store = new FakeKnowledgeStore();
        var processor = new DocumentProcessor(new HttpClient(), [extractor], chunker, store);
        using var cts = new CancellationTokenSource();

        await processor.ProcessAsync(EmptyStream(), ".md", "source-1", ct: cts.Token);

        extractor.LastCancellationToken.ShouldBe(cts.Token);
        store.LastUpsertCancellationToken.ShouldBe(cts.Token);
        store.LastDeleteCancellationToken.ShouldBe(cts.Token);
    }

    // ── fakes ────────────────────────────────────────────────────────────────

    private sealed class FakeExtractor(bool canExtract, ExtractedDocument result) : IDocumentExtractor
    {
        public CancellationToken LastCancellationToken { get; private set; }

        public bool CanExtract(string fileExtension) => canExtract;

        public Task<ExtractedDocument> ExtractAsync(Stream data, CancellationToken ct = default)
        {
            LastCancellationToken = ct;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeChunker(IReadOnlyList<DocumentChunk> chunks) : IDocumentChunker
    {
        public IReadOnlyList<DocumentChunk> Chunk(ExtractedDocument document, ChunkingOptions? options = null) =>
            chunks;
    }

    /// <summary>A store that lists, recording the ids upserted and given new metadata, and each delete's filter.</summary>
    private sealed class CountingStore(InMemoryKnowledgeStore inner) : IListableKnowledgeStore
    {
        public List<string> Upserted { get; } = [];
        public List<string> MetadataUpdates { get; } = [];
        public List<KnowledgeFilter> Deletes { get; } = [];

        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default) =>
            inner.SearchAsync(query, options, ct);

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default)
        {
            var list = documents.ToList();
            Upserted.AddRange(list.Select(d => d.Id));
            return inner.UpsertAsync(list, ct);
        }

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default)
        {
            Deletes.Add(filter);
            return inner.DeleteAsync(filter, ct);
        }

        public Task<IReadOnlyList<KnowledgeChunk>> ListAsync(
            KnowledgeFilter filter, int limit = 1000, KnowledgeDateOrder? order = null, CancellationToken ct = default) =>
            inner.ListAsync(filter, limit, order, ct);

        public Task UpdateMetadataAsync(KnowledgeChunk listed, IReadOnlyDictionary<string, string> metadata, CancellationToken ct = default)
        {
            MetadataUpdates.Add(listed.Id);
            return inner.UpdateMetadataAsync(listed, metadata, ct);
        }
    }

    /// <summary>An embedder that throws once <see cref="Fail"/> is set.</summary>
    private sealed class FailingEmbedder : IEmbeddingModel
    {
        private readonly InMemoryEmbedder _inner = new();

        public bool Fail { get; set; }

        public Task<ReadOnlyMemory<float>> EmbedAsync(string text, CancellationToken ct = default) =>
            Fail ? throw new InvalidOperationException("The embedder is down.") : _inner.EmbedAsync(text, ct);

        public Task<IReadOnlyList<ReadOnlyMemory<float>>> EmbedBatchAsync(IReadOnlyList<string> texts, CancellationToken ct = default) =>
            Fail ? throw new InvalidOperationException("The embedder is down.") : _inner.EmbedBatchAsync(texts, ct);
    }

    /// <summary>A model that answers each call with a numbered summary, and counts the calls.</summary>
    private sealed class CountingModel : IAgentModel
    {
        public int Calls { get; private set; }

        public string? LastText { get; private set; }

        public Task<AgentResponse> GenerateAsync(
            AgentRequest request, CancellationToken ct = default)
        {
            Calls++;
            LastText = request.Messages[0].Content;
            return Task.FromResult(new AgentResponse
            {
                Text = $$"""{"keywords":["k{{Calls}}"],"category":"c{{Calls}}","summary":"summary {{Calls}}"}""",
            });
        }
    }

    private sealed class FakeKnowledgeStore : IKnowledgeStore
    {
        public List<KnowledgeFilter> DeleteCalls { get; } = [];
        public List<IReadOnlyList<KnowledgeDocument>> UpsertCalls { get; } = [];
        public CancellationToken LastDeleteCancellationToken { get; private set; }
        public CancellationToken LastUpsertCancellationToken { get; private set; }

        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(
            string query, SearchOptions? options = null, CancellationToken ct = default) =>
            throw new NotSupportedException("Not exercised by DocumentProcessor.");

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default)
        {
            UpsertCalls.Add(documents.ToList());
            LastUpsertCancellationToken = ct;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default)
        {
            DeleteCalls.Add(filter);
            LastDeleteCancellationToken = ct;
            return Task.CompletedTask;
        }
    }
}
