using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Tests;
using Qdrant.Client.Grpc;
using Shouldly;

namespace Ananke.Qdrant.Tests.Containers;

/// <summary>
/// <see cref="MetadataUpdateCases"/> on <see cref="QdrantKnowledgeStore"/>; a change made in one write; points written
/// without the metadata hash; and the hash kept out of the chunk's metadata.
/// </summary>
[TestFixture]
public class QdrantMetadataUpdateTests
{
    private const string Id = "doc-a:note:1";
    private const string Text = "The release ships on Friday";

    private static readonly KnowledgeFilter Source = new() { ["source"] = "doc-a" };

    private static QdrantKnowledgeStore NewStore() => NewStore(QdrantServer.NewCollection("updates"));

    private static QdrantKnowledgeStore NewStore(string collection) =>
        new(QdrantServer.Require(), new InMemoryEmbedder(), collection, vectorSize: 64);

    private static Dictionary<string, string> Sorted(IReadOnlyDictionary<string, string> metadata) =>
        metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary();

    [Test]
    public Task UpdateMetadata_AsListed_ReplacesTheMetadataAndKeepsTheText() =>
        MetadataUpdateCases.UpdateMetadata_AsListed_ReplacesTheMetadataAndKeepsTheText(NewStore());

    [Test]
    public Task UpdateMetadata_WrittenSinceListed_KeepsTheWrite() =>
        MetadataUpdateCases.UpdateMetadata_WrittenSinceListed_KeepsTheWrite(NewStore());

    [Test]
    public Task UpdateMetadata_KeyAddedSinceListed_KeepsTheWrite() =>
        MetadataUpdateCases.UpdateMetadata_KeyAddedSinceListed_KeepsTheWrite(NewStore());

    [Test]
    public Task UpdateMetadata_DeletedSinceListed_StaysDeleted() =>
        MetadataUpdateCases.UpdateMetadata_DeletedSinceListed_StaysDeleted(NewStore());

    /// <summary>
    /// Flips a chunk between two metadata, each setting one key and removing the other, while another task lists it: no
    /// listing sees both keys or neither.
    /// </summary>
    [Test]
    public async Task UpdateMetadata_SetsOneKeyAndRemovesAnother_NoListingSeesHalfOfIt()
    {
        var store = NewStore();
        Dictionary<string, string> first = new() { ["source"] = "doc-a", ["first"] = "1" };
        Dictionary<string, string> second = new() { ["source"] = "doc-a", ["second"] = "1" };
        await store.UpsertAsync([new KnowledgeDocument { Id = Id, Text = Text, Metadata = first }]);

        using var done = new CancellationTokenSource();
        var seen = new List<IReadOnlyDictionary<string, string>>();
        var reader = Task.Run(async () =>
        {
            while (!done.IsCancellationRequested)
                seen.Add((await store.ListAsync(Source)).Single().Metadata);
        });

        for (var i = 0; i < 100; i++)
        {
            var listed = (await store.ListAsync(Source)).Single();
            await store.UpdateMetadataAsync(listed, i % 2 == 0 ? second : first);
        }

        await done.CancelAsync();
        await reader.WaitAsync(TimeSpan.FromMinutes(1));

        seen.ShouldNotBeEmpty();
        seen.Where(m => m.ContainsKey("first") == m.ContainsKey("second")).ShouldBeEmpty();
        Sorted((await store.ListAsync(Source)).Single().Metadata).ShouldBe(Sorted(first));
    }

    /// <summary>
    /// A point written without the metadata hash, as this store wrote them before it kept one, is updated while its
    /// listed keys and text are as listed, and gets the hash.
    /// </summary>
    [Test]
    public async Task UpdateMetadata_APointWithoutTheHash_IsUpdatedWhileItsListedKeysAreUnchanged()
    {
        var (store, client, collection) = await StoreWithAPointWithoutTheHashAsync();
        var listed = (await store.ListAsync(Source)).Single();
        Dictionary<string, string> marked = new() { ["source"] = "doc-a", ["passage_gone"] = "true" };

        await store.UpdateMetadataAsync(listed, marked);

        var stored = (await store.ListAsync(Source)).Single();
        stored.Text.ShouldBe(Text);
        Sorted(stored.Metadata).ShouldBe(Sorted(marked));
        var point = (await client.ScrollAsync(collection, payloadSelector: true)).Result.Single();
        point.Payload[QdrantKnowledgeStore.MetadataHashPayloadKey].StringValue.ShouldBe(QdrantKnowledgeStore.MetadataHash(marked));
    }

    /// <summary>A point written without the metadata hash is left as it is when a listed key changed since the listing.</summary>
    [Test]
    public async Task UpdateMetadata_APointWithoutTheHashWhoseListedKeyChanged_IsLeftAsItIs()
    {
        var (store, client, collection) = await StoreWithAPointWithoutTheHashAsync();
        var listed = (await store.ListAsync(Source)).Single();
        await client.SetPayloadAsync(collection, new Dictionary<string, Value> { ["kind"] = "b" }, Conditions.MatchKeyword("_id", Id));

        await store.UpdateMetadataAsync(listed, new Dictionary<string, string> { ["source"] = "doc-a", ["passage_gone"] = "true" });

        var stored = (await store.ListAsync(Source)).Single();
        Sorted(stored.Metadata).ShouldBe(new Dictionary<string, string> { ["kind"] = "b", ["source"] = "doc-a" });
    }

    /// <summary>A point written without the metadata hash is left as it is when it was given a key since the listing.</summary>
    [Test]
    public async Task UpdateMetadata_APointWithoutTheHashGivenAKey_IsLeftAsItIs()
    {
        var (store, client, collection) = await StoreWithAPointWithoutTheHashAsync();
        var listed = (await store.ListAsync(Source)).Single();
        await client.SetPayloadAsync(collection, new Dictionary<string, Value> { ["reviewed"] = "true" }, Conditions.MatchKeyword("_id", Id));

        await store.UpdateMetadataAsync(listed, new Dictionary<string, string> { ["source"] = "doc-a", ["passage_gone"] = "true" });

        var stored = (await store.ListAsync(Source)).Single();
        Sorted(stored.Metadata).ShouldBe(new Dictionary<string, string> { ["kind"] = "a", ["reviewed"] = "true", ["source"] = "doc-a" });
    }

    /// <summary>
    /// A point whose metadata was changed without its hash, as an earlier version of this store's update did, is still
    /// updated from a listing made after that change.
    /// </summary>
    [Test]
    public async Task UpdateMetadata_APointWhoseHashIsStale_IsUpdated()
    {
        var collection = QdrantServer.NewCollection("stale");
        var store = NewStore(collection);
        await store.UpsertAsync([new KnowledgeDocument
        {
            Id = Id,
            Text = Text,
            Metadata = new Dictionary<string, string> { ["source"] = "doc-a", ["kind"] = "a" },
        }]);
        await QdrantServer.Require().SetPayloadAsync(collection, new Dictionary<string, Value> { ["kind"] = "b" }, Conditions.MatchKeyword("_id", Id));
        var listed = (await store.ListAsync(Source)).Single();
        Dictionary<string, string> marked = new() { ["kind"] = "b", ["passage_gone"] = "true", ["source"] = "doc-a" };

        await store.UpdateMetadataAsync(listed, marked);

        Sorted((await store.ListAsync(Source)).Single().Metadata).ShouldBe(marked);
    }

    /// <summary>A point written without the metadata hash is left as it is when its text changed since the listing.</summary>
    [Test]
    public async Task UpdateMetadata_APointWithoutTheHashWhoseTextChanged_IsLeftAsItIs()
    {
        var (store, client, collection) = await StoreWithAPointWithoutTheHashAsync();
        var listed = (await store.ListAsync(Source)).Single();
        await client.SetPayloadAsync(collection, new Dictionary<string, Value> { ["_text"] = "The release ships on Monday" }, Conditions.MatchKeyword("_id", Id));

        await store.UpdateMetadataAsync(listed, new Dictionary<string, string> { ["source"] = "doc-a", ["passage_gone"] = "true" });

        var stored = (await store.ListAsync(Source)).Single();
        stored.Text.ShouldBe("The release ships on Monday");
        stored.Metadata.ShouldNotContainKey("passage_gone");
    }

    /// <summary>The metadata hash is in no chunk's metadata, from a search or a listing, after an upsert or an update.</summary>
    [Test]
    public async Task SearchAndList_AfterUpsertAndUpdate_HoldOnlyTheMetadataWritten()
    {
        var store = NewStore();
        Dictionary<string, string> written = new() { ["source"] = "doc-a", ["kind"] = "a" };
        await store.UpsertAsync([new KnowledgeDocument { Id = Id, Text = Text, Metadata = written }]);

        Sorted((await store.SearchAsync(Text, new SearchOptions { Mode = SearchMode.Dense })).Single().Metadata).ShouldBe(Sorted(written));
        var listed = (await store.ListAsync(Source)).Single();
        Sorted(listed.Metadata).ShouldBe(Sorted(written));

        Dictionary<string, string> updated = new() { ["source"] = "doc-a", ["kind"] = "b" };
        await store.UpdateMetadataAsync(listed, updated);

        Sorted((await store.SearchAsync(Text, new SearchOptions { Mode = SearchMode.Dense })).Single().Metadata).ShouldBe(Sorted(updated));
        Sorted((await store.ListAsync(Source)).Single().Metadata).ShouldBe(Sorted(updated));
    }

    /// <summary>A store holding one point, <c>source</c> and <c>kind</c> in its metadata, whose hash was taken away.</summary>
    private static async Task<(QdrantKnowledgeStore Store, global::Qdrant.Client.QdrantClient Client, string Collection)> StoreWithAPointWithoutTheHashAsync()
    {
        var collection = QdrantServer.NewCollection("unhashed");
        var store = NewStore(collection);
        var client = QdrantServer.Require();
        await store.UpsertAsync([new KnowledgeDocument
        {
            Id = Id,
            Text = Text,
            Metadata = new Dictionary<string, string> { ["source"] = "doc-a", ["kind"] = "a" },
        }]).ConfigureAwait(false);
        await client.DeletePayloadAsync(collection, [QdrantKnowledgeStore.MetadataHashPayloadKey], Conditions.MatchKeyword("_id", Id))
            .ConfigureAwait(false);
        (await client.ScrollAsync(collection, payloadSelector: true).ConfigureAwait(false)).Result.Single().Payload
            .ShouldNotContainKey(QdrantKnowledgeStore.MetadataHashPayloadKey);
        return (store, client, collection);
    }
}
