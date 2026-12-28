using System.Collections.Concurrent;
using System.Globalization;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Embeddings;
using Ananke.Orchestration.Knowledge.Tests;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Qdrant.Client;
using Qdrant.Client.Grpc;
using Shouldly;

namespace Ananke.Qdrant.Tests.Containers;

/// <summary>
/// The dates Qdrant's datetime index reads, checked against a real Qdrant: <see cref="DateForms"/> as the index reads
/// it, and a listing by date of points in one of its forms.
/// </summary>
[TestFixture]
public class QdrantDateFormTests
{
    private const string Key = "effective_at";

    /// <summary>
    /// Each value of <see cref="DateForms"/> is read by the index as the table says: a date the store reads at the
    /// instant <see cref="QdrantKnowledgeStore.DateIn"/> gives, to the microsecond the index holds; a value left out a
    /// date to the index only; any other value no date to either.
    /// </summary>
    [Test]
    public async Task DatetimeIndex_DateForms_ReadsEachAsTheTableSays()
    {
        var client = QdrantServer.Require();
        var collection = QdrantServer.NewCollection("forms");
        string[] values = [.. DateForms.Read.Select(f => f.Value), .. DateForms.ReadBefore.Select(f => f.Value), .. DateForms.NotRead, .. DateForms.LeftOut];
        await client.CreateCollectionAsync(collection, new VectorParams { Size = 2, Distance = Distance.Cosine });
        await client.CreatePayloadIndexAsync(collection, Key, PayloadSchemaType.Datetime, wait: true);
        await client.UpsertAsync(collection, [.. values.Select((value, i) => new PointStruct
        {
            Id = (ulong)i + 1,
            Vectors = new[] { 1f, 0f },
            Payload = { [Key] = value },
        })]);

        // Ordering by the index lists only the points it reads a date from, each with that date in microseconds.
        var page = await client.ScrollAsync(
            collection, limit: (uint)values.Length + 1, payloadSelector: true,
            orderBy: new OrderBy { Key = Key, Direction = Direction.Desc });
        var indexed = page.Result.ToDictionary(p => p.Payload[Key].StringValue, p => p.OrderValue.Int);

        foreach (var (value, at) in DateForms.Read.Concat(DateForms.ReadBefore))
        {
            var payload = new Dictionary<string, Value> { [Key] = value };
            var date = QdrantKnowledgeStore.DateIn(payload, Key);
            date.ShouldBe(Microseconds(DateTimeOffset.Parse(at, CultureInfo.InvariantCulture)), value);
            indexed.ShouldContainKey(value, value);
            Microseconds(indexed[value]).ShouldBe(date, value);
        }

        foreach (var value in DateForms.LeftOut)
            indexed.ShouldContainKey(value, value);
        foreach (var value in DateForms.NotRead)
            indexed.ShouldNotContainKey(value, value);
    }

    private static DateTime Microseconds(DateTimeOffset at) =>
        new(at.UtcTicks - (at.UtcTicks % 10), DateTimeKind.Utc);

    private static DateTime? Microseconds(long sinceEpoch) =>
        sinceEpoch >= (DateTime.MinValue - DateTime.UnixEpoch).Ticks / 10 && sinceEpoch <= (DateTime.MaxValue - DateTime.UnixEpoch).Ticks / 10
            ? DateTime.UnixEpoch.AddTicks(sinceEpoch * 10)
            : null;

    /// <summary>
    /// 3,000 points dated with a space for the <c>T</c> are listed newest first over pages of 256, each once, and the
    /// points a page leaves out by id are those at the date the one before it ended on, not every point met so far.
    /// </summary>
    [Test]
    public async Task ListAsync_ManyPointsWithASpaceForTheT_ListsEachOnceAndLeavesOutOnlyThoseAtThePageDate()
    {
        QdrantServer.Require();
        var scrolls = new ScrollRecorder();
        using var channel = GrpcChannel.ForAddress(QdrantServer.Address!);
        var invoker = channel.Intercept(scrolls).Intercept(m =>
        {
            m.Add("api-key", QdrantServer.ApiKey);
            return m;
        });
        using var client = new QdrantClient(new QdrantGrpcClient(invoker));
        var store = new QdrantKnowledgeStore(client, new InMemoryEmbedder(), QdrantServer.NewCollection("space-dates"), vectorSize: 64);
        var first = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await store.UpsertAsync([.. Enumerable.Range(0, 3000).Select(i => new KnowledgeDocument
        {
            Id = $"p{i:D4}",
            Text = $"Point {i}",
            Metadata = new Dictionary<string, string> { [Key] = first.AddHours(i).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
        })]);
        scrolls.Requests.Clear();

        var listed = await store.ListAsync(new KnowledgeFilter(), limit: 5000, order: new KnowledgeDateOrder(Key));

        listed.Select(c => c.Id).ShouldBe(Enumerable.Range(0, 3000).Reverse().Select(i => $"p{i:D4}"));
        var byDate = scrolls.Requests.Where(r => r.OrderBy is not null).ToList();
        byDate.Count.ShouldBeGreaterThanOrEqualTo(12);
        byDate.Max(r => r.Filter.MustNot.Where(c => c.HasId is not null).Sum(c => c.HasId.HasId.Count)).ShouldBeLessThanOrEqualTo(1);
    }

    /// <summary>Keeps a copy of each scroll request sent.</summary>
    private sealed class ScrollRecorder : Interceptor
    {
        public ConcurrentQueue<ScrollPoints> Requests { get; } = new();

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
            TRequest request, ClientInterceptorContext<TRequest, TResponse> context, AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
        {
            if (request is ScrollPoints scroll)
                Requests.Enqueue(scroll.Clone());
            return continuation(request, context);
        }
    }
}
