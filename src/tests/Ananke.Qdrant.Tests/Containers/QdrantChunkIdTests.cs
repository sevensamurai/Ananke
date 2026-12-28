using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Tests;
using Qdrant.Client.Grpc;
using Shouldly;

namespace Ananke.Qdrant.Tests.Containers;

/// <summary><see cref="ChunkIdCases"/> on <see cref="QdrantKnowledgeStore"/>, and a point stored without the document's id.</summary>
[TestFixture]
public class QdrantChunkIdTests
{
    private const string Text = "Written before the id was kept";

    private static QdrantKnowledgeStore NewStore(string collection) =>
        new(QdrantServer.Require(), new InMemoryEmbedder(), collection, vectorSize: 64);

    [Test]
    public Task SearchAndList_ADocument_ReturnTheIdUpserted() =>
        ChunkIdCases.SearchAndList_ADocument_ReturnTheIdUpserted(NewStore(QdrantServer.NewCollection("ids")));

    [Test]
    public async Task SearchAndList_AMetadataKeyNamedLikeTheId_ReturnTheIdUpserted()
    {
        var store = NewStore(QdrantServer.NewCollection("reserved"));
        const string text = "Metadata that names the id";
        await store.UpsertAsync([new KnowledgeDocument
        {
            Id = "doc-b:record:0",
            Text = text,
            Metadata = new Dictionary<string, string> { ["source"] = "doc-b", ["_id"] = "other", ["_text"] = "other" },
        }]);

        var found = await store.SearchAsync(text, new SearchOptions { Mode = SearchMode.Dense });
        found.Select(c => c.Id).ShouldBe(["doc-b:record:0"]);
        found[0].Text.ShouldBe(text);
    }

    [Test]
    public async Task SearchAndList_APointWithoutTheIdInItsPayload_ReturnItWithItsPointId()
    {
        var (store, pointId) = await NewStoreWithPointWithoutIdAsync("legacy");

        var found = await store.SearchAsync(Text, new SearchOptions { Mode = SearchMode.Dense });
        found.Select(c => c.Id).ShouldBe([pointId]);
        found[0].Text.ShouldBe(Text);

        var listed = await store.ListAsync(new KnowledgeFilter { ["source"] = "old.md" });
        listed.Select(c => c.Id).ShouldBe([pointId]);
    }

    [Test]
    public async Task UpdateMetadata_APointWithoutTheIdInItsPayload_ChangesThatPoint()
    {
        var (store, pointId) = await NewStoreWithPointWithoutIdAsync("legacy-update");
        var listed = (await store.ListAsync(new KnowledgeFilter { ["source"] = "old.md" })).ShouldHaveSingleItem();

        await store.UpdateMetadataAsync(listed, new Dictionary<string, string> { ["source"] = "old.md", ["mark"] = "seen" });

        var updated = (await store.ListAsync(new KnowledgeFilter { ["mark"] = "seen" })).ShouldHaveSingleItem();
        updated.Id.ShouldBe(pointId);
        updated.Text.ShouldBe(listed.Text);
        (await store.ListAsync(new KnowledgeFilter { ["source"] = "old.md" })).Count.ShouldBe(1);
    }

    [Test]
    public async Task Delete_AnIdFilterOfAPointWithoutTheIdInItsPayload_RemovesIt()
    {
        var (store, pointId) = await NewStoreWithPointWithoutIdAsync("legacy-delete");

        await store.DeleteAsync(new KnowledgeFilter { ["id"] = pointId });

        (await store.ListAsync(new KnowledgeFilter { ["source"] = "old.md" })).ShouldBeEmpty();
    }

    /// <summary>A store whose collection holds one point with <c>_text</c> and <c>source</c> but no <c>_id</c>.</summary>
    private static async Task<(QdrantKnowledgeStore Store, string PointId)> NewStoreWithPointWithoutIdAsync(string prefix)
    {
        var collection = QdrantServer.NewCollection(prefix);
        var store = NewStore(collection);
        await store.UpsertAsync([]).ConfigureAwait(false);
        var pointId = Guid.NewGuid().ToString("D");
        await QdrantServer.Require().UpsertAsync(collection, [new PointStruct
        {
            Id = new PointId { Uuid = pointId },
            Vectors = (await new InMemoryEmbedder().EmbedAsync(Text).ConfigureAwait(false)).ToArray(),
            Payload = { ["_text"] = Text, ["source"] = "old.md" },
        }]).ConfigureAwait(false);
        return (store, pointId);
    }
}
