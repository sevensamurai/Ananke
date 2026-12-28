using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Entities;
using Shouldly;

#pragma warning disable ANNKEEXP004 // DocumentProcessor.Entities and the entity index are experimental

namespace Ananke.Orchestration.Knowledge.Tests.Documents;

[TestFixture]
public partial class DocumentProcessorEntitiesTests
{
    private const string Visit = "Deshin Shekpa was induced by the Ming court to visit Nanjing by April 1407.";
    private const string Population = "The population of the City of Nanjing reached 8 million in 2010.";
    private const string Kosovo = "Telemundo broadcast the match from Kosovo.";

    private static ExtractedDocument Document(params string[] paragraphs) =>
        new([.. paragraphs.Select(p => new ExtractedSection(p))], new Dictionary<string, string> { ["title"] = "Nanjing" });

    private static DocumentProcessor Processor(ExtractedDocument document, IKnowledgeStore store, DocumentEntityOptions? entities) =>
        new(new HttpClient(), [new Extractor(document)], new SectionChunker(), store) { Entities = entities };

    [Test]
    public async Task ProcessAsync_EntitiesSet_ReadsTheStoredChunksIntoTheEntityIndex()
    {
        var model = new FakeModel();
        var graph = new InMemoryKnowledgeGraph();
        var index = new EntityIndex(graph);
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());

        await Processor(Document(Visit, Population), store, new(new ModelEntityReader(model), index))
            .ProcessAsync(new MemoryStream(), ".md", "nanjing.md");

        model.Requests.Count.ShouldBe(1);
        model.Requests[0].ShouldContain("Title: Nanjing\n");
        var chunks = await store.ListAsync(new KnowledgeFilter { ["source"] = "nanjing.md" }, 10);
        var visit = chunks.Single(c => c.Text == Visit).Id;
        var population = chunks.Single(c => c.Text == Population).Id;
        (await index.PassagesOfAsync("Nanjing")).ShouldBe(new[] { visit, population }.Order(StringComparer.Ordinal));
        (await index.EntitiesOfAsync(visit)).Select(e => e.Name).ShouldBe(["Deshin Shekpa", "Nanjing"]);
        (await index.IsReadAsync(visit)).ShouldBeTrue();
    }

    [Test]
    public async Task ProcessAsync_EntitiesNotSet_IngestsAsBeforeAndWritesNoEntities()
    {
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());

        var result = await Processor(Document(Visit, Population), store, null).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");

        result.Chunks.ShouldBe(2);
        (await store.ListAsync(new KnowledgeFilter { ["source"] = "nanjing.md" }, 10)).Count.ShouldBe(2);
    }

    [Test]
    public async Task ProcessAsync_TheSameDocumentAgain_MakesNoModelCall()
    {
        var model = new FakeModel();
        var options = new DocumentEntityOptions(new ModelEntityReader(model), new EntityIndex(new InMemoryKnowledgeGraph()));
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        await Processor(Document(Visit, Population), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");
        model.Requests.Clear();

        await Processor(Document(Visit, Population), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");

        model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task ProcessAsync_TheSameDocumentAgainOnAStoreThatDoesNotList_MakesNoModelCall()
    {
        var model = new FakeModel();
        var options = new DocumentEntityOptions(new ModelEntityReader(model), new EntityIndex(new InMemoryKnowledgeGraph()));
        var store = new NonListingStore();
        await Processor(Document(Visit, Population), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");
        model.Requests.Clear();

        await Processor(Document(Visit, Population), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");

        model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task ProcessAsync_AChangedDocument_ReadsOnlyItsNewChunks()
    {
        var model = new FakeModel();
        var index = new EntityIndex(new InMemoryKnowledgeGraph());
        var options = new DocumentEntityOptions(new ModelEntityReader(model), index);
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        await Processor(Document(Visit, Population), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");
        model.Requests.Clear();

        await Processor(Document(Visit, Kosovo), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");

        model.Requests.Count.ShouldBe(1);
        model.Requests[0].ShouldContain(Kosovo);
        model.Requests[0].ShouldNotContain(Visit);
        var kosovo = (await store.ListAsync(new KnowledgeFilter { ["source"] = "nanjing.md" }, 10)).Single(c => c.Text == Kosovo).Id;
        (await index.PassagesOfAsync("Kosovo")).ShouldBe([kosovo]);
    }

    [Test]
    public async Task ProcessAsync_AChunkWhoseReadFailed_IsReadAgainNextTime()
    {
        var model = new FakeModel { Broken = true };
        var index = new EntityIndex(new InMemoryKnowledgeGraph());
        var options = new DocumentEntityOptions(new ModelEntityReader(model), index);
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        await Processor(Document(Visit), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");
        model.Broken = false;
        model.Requests.Clear();

        await Processor(Document(Visit), store, options).ProcessAsync(new MemoryStream(), ".md", "nanjing.md");

        model.Requests.Count.ShouldBe(1);
        (await index.PassagesOfAsync("Nanjing")).Count.ShouldBe(1);
    }

    [Test]
    public async Task ProcessAsync_TheReadersModelThrows_StoresTheRecordsFirst()
    {
        var model = new FakeModel { Throws = true };
        var records = new CountingRecords();
        var store = new InMemoryKnowledgeStore(new InMemoryEmbedder());
        var processor = new DocumentProcessor(new HttpClient(), [new Extractor(Document(Visit))], new SectionChunker(), store)
        {
            Entities = new(new ModelEntityReader(model), new EntityIndex(new InMemoryKnowledgeGraph())),
            Records = records,
        };

        await Should.ThrowAsync<InvalidOperationException>(() => processor.ProcessAsync(new MemoryStream(), ".md", "nanjing.md"));

        records.Calls.ShouldBe(1);
    }

    /// <summary>
    /// Replies, for each passage shown, with the known names its text holds; or, when <see cref="Broken"/>, with text that
    /// is not JSON; or, when <see cref="Throws"/>, throws.
    /// </summary>
    private sealed partial class FakeModel : IAgentModel
    {
        private static readonly string[] Names = ["Deshin Shekpa", "Nanjing", "Kosovo"];

        public List<string> Requests { get; } = [];

        public bool Broken { get; set; }

        public bool Throws { get; set; }

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var shown = request.Messages[0].Content!;
            Requests.Add(shown);
            if (Throws)
                throw new InvalidOperationException("the model's budget is spent");
            if (Broken)
                return Task.FromResult(new AgentResponse { Text = "no entities today", StopReason = AgentStopReason.EndTurn });

            var entities = new JsonArray();
            foreach (Match passage in PassagePattern().Matches(shown))
                foreach (var name in Names.Where(passage.Groups["text"].Value.Contains))
                    entities.Add(new JsonObject { ["passage"] = passage.Groups["id"].Value, ["name"] = name, ["kind"] = "place", ["quote"] = name });
            return Task.FromResult(new AgentResponse
            {
                Text = new JsonObject { ["entities"] = entities }.ToJsonString(),
                StopReason = AgentStopReason.EndTurn,
            });
        }

        [GeneratedRegex("<passage id=\"(?<id>\\d+)\">\\n(?<text>.*?)</passage>", RegexOptions.Singleline)]
        private static partial Regex PassagePattern();
    }

    /// <summary>A records step that stores nothing and counts its calls.</summary>
    private sealed class CountingRecords : IDocumentRecords
    {
        public int Calls { get; private set; }

        public IReadOnlyList<(IKnowledgeStore Store, string? RecordType)> Owns => [];

        public IReadOnlyList<IKnowledgeStore> WritesTo => [];

        public Task<(int Stored, int Refused)> ExtractAsync(
            string sourceId, ExtractedDocument document, IReadOnlyDictionary<string, string> header, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult((0, 0));
        }
    }

    private sealed class Extractor(ExtractedDocument document) : IDocumentExtractor
    {
        public bool CanExtract(string fileExtension) => true;

        public Task<ExtractedDocument> ExtractAsync(Stream data, CancellationToken ct = default) => Task.FromResult(document);
    }

    /// <summary>One chunk per section.</summary>
    private sealed class SectionChunker : IDocumentChunker
    {
        public IReadOnlyList<DocumentChunk> Chunk(ExtractedDocument document, ChunkingOptions? options = null) =>
            [.. document.Sections.Select(s => new DocumentChunk(s.Text, new Dictionary<string, string>()))];
    }

    /// <summary>A store that doesn't list, so every chunk of a source is deleted and written again.</summary>
    private sealed class NonListingStore : IKnowledgeStore
    {
        public Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<KnowledgeChunk>>([]);

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) => Task.CompletedTask;
    }
}
