using Ananke.Orchestration.Knowledge.Catalog;
using Ananke.Orchestration.Knowledge.Embeddings;
using DotNet.Testcontainers.Builders;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using Shouldly;

namespace Ananke.Qdrant.Tests.Containers;

/// <summary><see cref="QdrantKnowledgeCatalog.GetReplacingAsync"/> against Qdrant.</summary>
[TestFixture]
public class QdrantKnowledgeCatalogReplacingTests
{
    private static CatalogEntry Entry(string source, string[] replaces, string? supersededBy = null) => new()
    {
        Source = source,
        Summary = $"Summary of {source}",
        Keywords = [],
        IndexedAt = new DateTimeOffset(2026, 11, 24, 0, 0, 0, TimeSpan.Zero),
        ChunkCount = 1,
        SupersededBy = supersededBy,
        Replaces = replaces,
    };

    [Test]
    public async Task GetReplacingAsync_SeveralEntriesNameTheSource_ReturnsThoseEntries()
    {
        var catalog = new QdrantKnowledgeCatalog(
            QdrantServer.Require(), new InMemoryEmbedder(), QdrantServer.NewCollection("catalog"), vectorSize: 64);
        await catalog.IndexAsync(Entry("7230.md", ["2616.md"]));
        await catalog.IndexAsync(Entry("7231.md", ["2616.md", "notes/\"draft\" 2617.md"], supersededBy: "9110.md"));
        await catalog.IndexAsync(Entry("9110.md", ["7231.md", "old/2616.md", "2616.md.bak"]));

        (await catalog.GetReplacingAsync("2616.md")).Select(e => e.Source).ShouldBe(["7230.md", "7231.md"], ignoreOrder: true);
        (await catalog.GetReplacingAsync("notes/\"draft\" 2617.md")).Select(e => e.Source).ShouldBe(["7231.md"]);
        (await catalog.GetReplacingAsync("2618.md")).ShouldBeEmpty();
    }

    [Test]
    public async Task GetReplacingAsync_ACollectionMadeWithoutTheIndex_GetsAFullTextIndexAndFindsItsEntries()
    {
        var client = QdrantServer.Require();
        var collection = QdrantServer.NewCollection("catalog");
        await new QdrantKnowledgeCatalog(client, new InMemoryEmbedder(), collection, vectorSize: 64)
            .IndexAsync(Entry("9110.md", ["Old Notes/éàü 7230.md", "---"]));
        (await client.GetCollectionInfoAsync(collection)).PayloadSchema.ShouldNotContainKey("replaces");

        var catalog = new QdrantKnowledgeCatalog(client, new InMemoryEmbedder(), collection, vectorSize: 64);

        (await catalog.GetReplacingAsync("Old Notes/éàü 7230.md")).Single().Source.ShouldBe("9110.md");
        (await client.GetCollectionInfoAsync(collection)).PayloadSchema["replaces"].DataType.ShouldBe(PayloadSchemaType.Text);
        (await catalog.GetReplacingAsync("---")).Single().Source.ShouldBe("9110.md");
        (await catalog.GetReplacingAsync("7230.md")).ShouldBeEmpty();
        (await catalog.GetReplacingAsync("old notes/éàü 7230.md")).ShouldBeEmpty();
    }

    [Test]
    public async Task GetReplacingAsync_AClientThatMayOnlyRead_FindsTheEntriesWithAndWithoutTheIndex()
    {
        // A Qdrant of its own, with API keys; the shared one has none. Require() ignores the test without Docker.
        QdrantServer.Require();
        await using var container = new ContainerBuilder("qdrant/qdrant:v1.19.2")
            .WithEnvironment("QDRANT__SERVICE__API_KEY", "writes")
            .WithEnvironment("QDRANT__SERVICE__READ_ONLY_API_KEY", "reads")
            .WithPortBinding(6334, assignRandomHostPort: true)
            .WithPortBinding(6333, assignRandomHostPort: true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(6333).ForPath("/readyz")))
            .Build();
        await container.StartAsync().WaitAsync(TimeSpan.FromMinutes(3));
        using var writes = new QdrantClient(container.Hostname, container.GetMappedPublicPort(6334), apiKey: "writes");
        using var reads = new QdrantClient(container.Hostname, container.GetMappedPublicPort(6334), apiKey: "reads");
        QdrantKnowledgeCatalog Catalog(QdrantClient client) => new(client, new InMemoryEmbedder(), "catalog", vectorSize: 64);
        await Catalog(writes).IndexAsync(Entry("9110.md", ["7230.md"]));

        (await Catalog(reads).GetReplacingAsync("7230.md")).Single().Source.ShouldBe("9110.md");
        await Catalog(writes).GetReplacingAsync("7230.md");
        (await Catalog(reads).GetReplacingAsync("7230.md")).Single().Source.ShouldBe("9110.md");

        // Browsing by a document's own date needs its index, which a client that may only read finds made.
        var byDate = new CatalogBrowseOptions { Order = CatalogBrowseOrder.EffectiveAt };
        await Catalog(writes).BrowseAsync(byDate);
        (await Catalog(reads).BrowseAsync(byDate)).Single().Source.ShouldBe("9110.md");
    }
}
