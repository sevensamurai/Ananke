using Ananke.Learning.EntityMemory;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Catalog;
using Ananke.Orchestration.Knowledge.Documents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Linking;
using Shouldly;

#pragma warning disable ANNKEEXP004 // records steps and the processor's Records are experimental

namespace Ananke.Learning.Tests;

/// <summary>
/// <see cref="CompositeDocumentRecords"/> and <see cref="DocumentProcessor.Records"/> see through an
/// <see cref="EntityScopedKnowledgeStore"/> to the store it scopes: steps that reach the same records there are refused,
/// and steps scoped to different entities are not.
/// </summary>
[TestFixture]
public class EntityScopedKnowledgeStoreRecordsTests
{
    private InMemoryKnowledgeStore _shared = null!;

    [SetUp]
    public void SetUp() => _shared = new InMemoryKnowledgeStore(new InMemoryEmbedder());

    private EntityScopedKnowledgeStore Scoped(string entityId, IKnowledgeStore? inner = null) => new(inner ?? _shared, entityId);

    private LinkedKnowledgeStore Linked(IKnowledgeStore inner) => new(inner, new InMemoryDocumentLinkGraph());

    private static CatalogAwareKnowledgeStore CatalogAware(IKnowledgeStore inner) =>
        new(inner, new InMemoryKnowledgeCatalog(new InMemoryEmbedder()));

    [Test]
    public void Constructor_ScopedStepBesideOneOfItsTypeOnTheStoreItScopes_Throws()
    {
        var error = Should.Throw<ArgumentException>(() =>
            new CompositeDocumentRecords(new Step(Scoped("org-a"), "decision"), new Step(_shared, "decision")));

        error.Message.ShouldContain("'decision'");
        error.Message.ShouldContain(nameof(InMemoryKnowledgeStore));
        Should.Throw<ArgumentException>(() => new CompositeDocumentRecords(new Step(_shared, null), new Step(Scoped("org-a"), "decision")))
            .Message.ShouldContain(nameof(InMemoryKnowledgeStore));
    }

    [Test]
    public void Constructor_StepsOfOneTypeScopedToDifferentEntities_AreAccepted()
    {
        new CompositeDocumentRecords(new Step(Scoped("org-a"), "decision"), new Step(Scoped("org-b"), "decision")).Owns.Count.ShouldBe(2);
        new CompositeDocumentRecords(new Step(Scoped("org-a"), null), new Step(Scoped("org-b"), null)).Owns.Count.ShouldBe(2);
    }

    [Test]
    public void Constructor_StepsOfOneTypeScopedToTheSameEntity_Throws()
    {
        Should.Throw<ArgumentException>(() =>
                new CompositeDocumentRecords(new Step(Scoped("org-a"), "decision"), new Step(Scoped("org-a"), "decision")))
            .Message.ShouldContain("'decision'");
        Should.Throw<ArgumentException>(() =>
            new CompositeDocumentRecords(new Step(Scoped("org-a"), null), new Step(Scoped("org-a"), "question")));
    }

    [Test]
    public void Constructor_ScopedStoreBehindOrInFrontOfLinkedAndCatalogAwareStores_IsSeenThrough()
    {
        var outside = CatalogAware(Linked(Scoped("org-a")));
        var inside = Scoped("org-a", Linked(CatalogAware(_shared)));
        var otherInside = Scoped("org-b", CatalogAware(Linked(_shared)));

        Should.Throw<ArgumentException>(() => new CompositeDocumentRecords(new Step(outside, "decision"), new Step(_shared, "decision")));
        Should.Throw<ArgumentException>(() => new CompositeDocumentRecords(new Step(inside, "decision"), new Step(Linked(_shared), "decision")));
        Should.Throw<ArgumentException>(() => new CompositeDocumentRecords(new Step(outside, "decision"), new Step(inside, "decision")));
        new CompositeDocumentRecords(new Step(outside, "decision"), new Step(otherInside, "decision")).Owns.Count.ShouldBe(2);
        new CompositeDocumentRecords(new Step(CatalogAware(Scoped("org-b")), "decision"), new Step(inside, "decision")).Owns.Count.ShouldBe(2);
    }

    [Test]
    public void Records_StepThatReachesTheProcessorsChunksThroughAScopedStore_IsRefused()
    {
        Should.Throw<ArgumentException>(() => Processor(_shared, new Step(Scoped("org-a"), "decision")));
        Should.Throw<ArgumentException>(() => Processor(Scoped("org-a"), new Step(Linked(_shared), "decision")));
        Should.Throw<ArgumentException>(() => Processor(CatalogAware(Scoped("org-a")), new Step(Scoped("org-a", Linked(_shared)), "decision")));
        Processor(Scoped("org-a"), new Step(Scoped("org-b"), "decision")).Records.ShouldNotBeNull();
    }

    private static DocumentProcessor Processor(IKnowledgeStore chunks, IDocumentRecords records) =>
        new(new HttpClient(), [], new SlidingWindowChunker(), chunks) { Records = records };

    /// <summary>A records step that replaces <paramref name="recordType"/> in <paramref name="store"/>; never run.</summary>
    private sealed class Step(IKnowledgeStore store, string? recordType) : IDocumentRecords
    {
        public IReadOnlyList<(IKnowledgeStore Store, string? RecordType)> Owns => [(store, recordType)];

        public IReadOnlyList<IKnowledgeStore> WritesTo => [store];

        public Task<(int Stored, int Refused)> ExtractAsync(
            string sourceId, ExtractedDocument document, IReadOnlyDictionary<string, string> header, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }
}
