using Ananke.Orchestration.Knowledge;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge.Embeddings;
using Grpc.Core;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace Ananke.Qdrant;

/// <summary>
/// Qdrant-backed <see cref="IKnowledgeStore"/> for persistent, distributed vector search.
/// Automatically creates the collection on first use if it does not exist.
/// </summary>
/// <remarks>
/// <para>
/// Point IDs are deterministic UUIDs derived from the document ID string via
/// <see cref="Guid"/> namespace-based hashing, ensuring stable upsert/dedup behavior.
/// </para>
/// <para>
/// All document metadata is stored as Qdrant payload fields (keyword type).
/// The original text is stored in a <c>_text</c> payload field and returned with search results.
/// The document ID is stored in an <c>_id</c> payload field and returned as the chunk's ID; a point written without
/// one is returned with its point ID. The key <c>id</c> in a filter matches the chunk's ID through its point ID, not a
/// metadata key: the ID's hash, or the ID itself when it is a UUID, so a point written without <c>_id</c> is matched by the
/// ID it is returned with. A hash of the metadata is stored in a <c>_metadata_hash</c> payload field, written with every write and
/// never returned in the chunk's metadata.
/// </para>
/// </remarks>
#pragma warning disable ANNKEEXP004 // implements the experimental listing
public sealed class QdrantKnowledgeStore : IListableKnowledgeStore
#pragma warning restore ANNKEEXP004
{
    private const string TextPayloadKey = "_text";
    private const string IdPayloadKey = "_id";

    /// <summary>The payload field holding <see cref="MetadataHash"/> of the point's metadata.</summary>
    internal const string MetadataHashPayloadKey = "_metadata_hash";

    /// <summary>
    /// The filter key read as the chunk's ID: matched on the point ID derived from it, which Qdrant looks up directly,
    /// rather than on <c>_id</c>, which has no payload index.
    /// </summary>
    private const string IdFilterKey = "id";

    // RFC 4122 §4.3 — predefined DNS namespace UUID used for deterministic v5 UUID generation
    private static readonly Guid UuidNamespaceDns = new("6ba7b810-9dad-11d1-80b4-00c04fd430c8");

    private readonly QdrantClient _client;
    private readonly IEmbeddingModel _embedder;
    private readonly string _collectionName;
    private readonly uint _vectorSize;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _dateIndexes = new(StringComparer.Ordinal);
    private bool _initialized;

    /// <summary>
    /// Creates a Qdrant-backed knowledge store.
    /// </summary>
    /// <param name="client">Qdrant gRPC client instance.</param>
    /// <param name="embedder">Embedding model for vectorizing documents and queries.</param>
    /// <param name="collectionName">Qdrant collection name. Default is <c>"knowledge"</c>.</param>
    /// <param name="vectorSize">
    /// Dimensionality of the embedding vectors. Must match the embedding model output.
    /// Default is <c>1536</c> (OpenAI text-embedding-3-small).
    /// </param>
    public QdrantKnowledgeStore(
        QdrantClient client,
        IEmbeddingModel embedder,
        string collectionName = "knowledge",
        uint vectorSize = 1536)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(embedder);
        ArgumentException.ThrowIfNullOrWhiteSpace(collectionName);

        _client = client;
        _embedder = embedder;
        _collectionName = collectionName;
        _vectorSize = vectorSize;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(
        string query, SearchOptions? options = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        options ??= new SearchOptions();
        if (options.Mode != SearchMode.Dense)
        {
            throw new NotSupportedException(
                $"QdrantKnowledgeStore searches by embedding only; SearchMode.{options.Mode} is not supported.");
        }

        await EnsureCollectionAsync(ct).ConfigureAwait(false);
        var queryEmbedding = await _embedder.EmbedAsync(query, ct).ConfigureAwait(false);
        var filter = BuildFilter(options.Filter);

        var results = await _client.QueryAsync(
            collectionName: _collectionName,
            query: queryEmbedding.ToArray(),
            filter: filter,
#pragma warning disable ANNKEEXP004 // limits per source, an experimental option
            limit: (ulong)options.Candidates(),
#pragma warning restore ANNKEEXP004
            scoreThreshold: options.ScoreThreshold,
            payloadSelector: true,
            cancellationToken: ct).ConfigureAwait(false);

#pragma warning disable ANNKEEXP004 // limits per source, an experimental option
        return results
            .Select(MapScoredPoint)
            .LimitPerSource(options);
#pragma warning restore ANNKEEXP004
    }

    /// <inheritdoc />
    public async Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);

        var docList = documents.ToList();
        if (docList.Count == 0) return;

        // Process in batches to prevent timeouts or hitting rate limits
        // 25 chunks per batch is a reasonable default for typical embedding APIs
        const int BatchSize = 25;

        for (var i = 0; i < docList.Count; i += BatchSize)
        {
            var batch = docList.Skip(i).Take(BatchSize).ToList();
            var texts = batch.Select(d => d.Text).ToList();
            var embeddings = await _embedder.EmbedBatchAsync(texts, ct).ConfigureAwait(false);

            var points = new List<PointStruct>(batch.Count);
            for (var j = 0; j < batch.Count; j++)
            {
                var doc = batch[j];
                points.Add(new PointStruct
                {
                    Id = ToPointId(doc.Id),
                    Vectors = embeddings[j].ToArray(),
                    Payload = { NewPayload(doc.Id, doc.Text, doc.Metadata) }
                });
            }

            await _client.UpsertAsync(_collectionName, points, cancellationToken: ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
#pragma warning disable ANNKEEXP004 // reads the experimental AnyOf
        if (filter.Count == 0 && filter.AnyOf.Count == 0)
            throw new ArgumentException("A delete with an empty filter would remove every document; name what to delete.", nameof(filter));
#pragma warning restore ANNKEEXP004
        await EnsureCollectionAsync(ct).ConfigureAwait(false);

        await _client.DeleteAsync(_collectionName, BuildFilter(filter)!, cancellationToken: ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Without <paramref name="order"/>, Qdrant scrolls by point id, a hash of the chunk's id. With it, the store makes a
    /// datetime payload index on its key the first time it is asked, scrolls the dated points by it, newest first, and,
    /// when there is room left and no lower bound, adds the points whose value Qdrant's index reads as a date and
    /// <see cref="KnowledgeDateOrder.ReadDate"/> doesn't, then the points without a date (or whose value isn't one) by
    /// point id.
    /// </remarks>
#pragma warning disable ANNKEEXP004 // implements the experimental listing
    public async Task<IReadOnlyList<KnowledgeChunk>> ListAsync(
        KnowledgeFilter filter, int limit = 1000, KnowledgeDateOrder? order = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);
        if (limit == 0)
            return [];
        if (order is null)
            return await ScrollAsync(BuildFilter(filter), limit, ct).ConfigureAwait(false);

        ArgumentException.ThrowIfNullOrWhiteSpace(order.Key, nameof(order));
        await EnsureDateIndexAsync(order.Key, ct).ConfigureAwait(false);

        var (listed, notDates) = await ScrollByDateAsync(filter, order, limit, ct).ConfigureAwait(false);
        if (listed.Count >= limit || order.Since is not null)
            return listed;

        listed.AddRange(notDates.Take(limit - listed.Count));
        var undated = BuildFilter(filter) ?? new Filter();
        undated.MustNot.Add(Conditions.DatetimeRange(PayloadPath(order.Key), gte: DateTimeOffset.MinValue.UtcDateTime));
        listed.AddRange(await ScrollAsync(undated, limit - listed.Count, ct).ConfigureAwait(false));
        return listed;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The point is read, and left as it is unless its text and metadata are exactly as listed. Its whole payload is then
    /// replaced in one write, filtered on the point id, the listed text, each listed key and value, and the
    /// <c>_metadata_hash</c> it was read with (or none), so a point upserted, updated or deleted by this store in between
    /// matches nothing and that write is kept. Metadata keys <c>_text</c>, <c>_id</c> and <c>_metadata_hash</c> are left
    /// out, as in <see cref="UpsertAsync"/>.
    /// </remarks>
    public async Task UpdateMetadataAsync(KnowledgeChunk listed, IReadOnlyDictionary<string, string> metadata, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(metadata);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);

        var points = await _client.RetrieveAsync(_collectionName, [.. PointIds(listed.Id).Select(id => new PointId { Uuid = id.ToString("D") })],
            withPayload: true, withVectors: false, cancellationToken: ct).ConfigureAwait(false);
        // The point at the ID's hash answers first; the ID itself as a point ID only when none is there.
        var hashed = ToPointId(listed.Id).Uuid;
        var point = points
            .Where(p => MapPayload(p.Id, p.Payload, 0f).Id == listed.Id)
            .OrderBy(p => p.Id.Uuid == hashed ? 0 : 1)
            .FirstOrDefault();
        if (point is null)
            return;

        var pointId = Guid.Parse(point.Id.Uuid);
        var payload = point.Payload;
        var stored = MapPayload(point.Id, payload, 0f);
        var expected = listed.Metadata.Where(kv => Kept(kv.Key)).ToList();
        if (stored.Text != listed.Text
            || stored.Metadata.Count != expected.Count
            || expected.Any(kv => !(stored.Metadata.TryGetValue(kv.Key, out var value) && value == kv.Value)))
        {
            return;
        }

        var hash = payload.TryGetValue(MetadataHashPayloadKey, out var held) ? held.StringValue : null;
        await _client.OverwritePayloadAsync(_collectionName, NewPayload(listed.Id, listed.Text, metadata), Unchanged(pointId, listed.Text, expected, hash), cancellationToken: ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Point <paramref name="pointId"/>, while it has <paramref name="text"/>, each key and value of
    /// <paramref name="metadata"/>, and <paramref name="hash"/> as its metadata hash (no hash when it is
    /// <see langword="null"/>). A key holding <c>"</c> or <c>\</c>, which Qdrant refuses in a filter, is not matched.
    /// </summary>
    private static Filter Unchanged(Guid pointId, string text, IEnumerable<KeyValuePair<string, string>> metadata, string? hash) => new()
    {
        Must =
        {
            Conditions.HasId(pointId),
            Conditions.MatchKeyword(TextPayloadKey, text),
            hash is null ? Conditions.IsEmpty(MetadataHashPayloadKey) : Conditions.MatchKeyword(MetadataHashPayloadKey, hash),
            metadata.Where(kv => !kv.Key.Contains('"') && !kv.Key.Contains('\\'))
                .Select(kv => Conditions.MatchKeyword(PayloadPath(kv.Key), kv.Value)),
        },
    };

    /// <summary>
    /// The payload of a point: <paramref name="metadata"/> without the keys the store keeps for itself, the text, the
    /// id and the hash of that metadata.
    /// </summary>
    private static Dictionary<string, Value> NewPayload(string id, string text, IEnumerable<KeyValuePair<string, string>> metadata)
    {
        var kept = metadata.Where(kv => Kept(kv.Key)).ToList();
        var payload = kept.ToDictionary(kv => kv.Key, kv => (Value)kv.Value);
        payload[TextPayloadKey] = text;
        payload[IdPayloadKey] = id;
        payload[MetadataHashPayloadKey] = MetadataHash(kept);
        return payload;
    }

    /// <summary>Whether <paramref name="key"/> is a metadata key, not a payload field the store keeps for itself.</summary>
    private static bool Kept(string key) => key is not (TextPayloadKey or IdPayloadKey or MetadataHashPayloadKey);

    /// <summary>
    /// SHA-256 of <paramref name="metadata"/>'s keys and values in ordinal order of the keys, each prefixed by its length,
    /// as hex: equal for equal metadata whatever the order it is given in.
    /// </summary>
    internal static string MetadataHash(IEnumerable<KeyValuePair<string, string>> metadata)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[4];
        foreach (var (key, value) in metadata.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            foreach (var part in (string[])[key, value])
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(part);
                System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
                hash.AppendData(length);
                hash.AppendData(bytes);
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>
    /// The dated points matching <paramref name="filter"/>, newest first by <paramref name="order"/>'s key, at most
    /// <paramref name="limit"/>, 256 to a page; and apart, those Qdrant's index dates whose value isn't a date as
    /// <see cref="KnowledgeDateOrder.ReadDate"/> reads it, in the order they were met. Ordered scrolling has no page
    /// offset, so each page starts at the oldest date the one before reached and leaves out the points already met that
    /// the index may date at it: those listed at that date, and those set apart since the dated point before it. Once a
    /// point has been set apart, pages are 256 whatever is left of the limit, as set-apart points don't count toward it.
    /// </summary>
    private async Task<(List<KnowledgeChunk> Dated, List<KnowledgeChunk> NotDates)> ScrollByDateAsync(
        KnowledgeFilter filter, KnowledgeDateOrder order, int limit, CancellationToken ct)
    {
        var since = (order.Since ?? DateTimeOffset.MinValue).UtcDateTime;
        var listed = new List<KnowledgeChunk>();
        var notDates = new List<KnowledgeChunk>();
        var atOldest = new List<Guid>();
        var sinceLastDated = new List<Guid>();
        DateTime? oldest = null;
        while (listed.Count < limit)
        {
            var dated = BuildFilter(filter) ?? new Filter();
            dated.Must.Add(Conditions.DatetimeRange(PayloadPath(order.Key), gte: since, lte: oldest));
            if (atOldest.Count + sinceLastDated.Count > 0)
                dated.MustNot.Add(Conditions.HasId([.. atOldest, .. sinceLastDated]));

            var size = notDates.Count == 0 ? Math.Min(256, limit - listed.Count) : 256;
            var page = await _client.ScrollAsync(
                _collectionName,
                filter: dated,
                limit: (uint)size,
                payloadSelector: true,
                orderBy: new OrderBy { Key = PayloadPath(order.Key), Direction = Direction.Desc },
                cancellationToken: ct).ConfigureAwait(false);

            foreach (var point in page.Result)
            {
                var id = Guid.Parse(point.Id.Uuid);
                var chunk = MapPayload(point.Id, point.Payload, 0f);
                if (DateIn(point.Payload, order.Key) is not { } date)
                {
                    notDates.Add(chunk);
                    sinceLastDated.Add(id);
                    continue;
                }

                if (listed.Count == limit)
                    break;

                listed.Add(chunk);

                // Points set apart before this one are dated by the index at this date or later: a later one is left out
                // by the next page's upper bound, one at this date only by its id.
                if (date != oldest)
                {
                    oldest = date;
                    atOldest.Clear();
                }

                atOldest.AddRange(sinceLastDated);
                sinceLastDated.Clear();
                atOldest.Add(id);
            }

            if (page.Result.Count < size)
                break;
        }

        return (listed, notDates);
    }

    /// <summary>
    /// The date under <paramref name="key"/> in UTC, to the microsecond as Qdrant holds it; none when it isn't one as
    /// <see cref="KnowledgeDateOrder.ReadDate"/> reads it.
    /// </summary>
    internal static DateTime? DateIn(IDictionary<string, Value> payload, string key) =>
        payload.TryGetValue(key, out var value) && KnowledgeDateOrder.ReadDate(value.StringValue) is { } date
            ? new DateTime(date.UtcTicks - (date.UtcTicks % 10), DateTimeKind.Utc)
            : null;
#pragma warning restore ANNKEEXP004

    /// <summary>The points matching <paramref name="filter"/>, by point id, at most <paramref name="limit"/>.</summary>
    private async Task<List<KnowledgeChunk>> ScrollAsync(Filter? filter, int limit, CancellationToken ct)
    {
        var listed = new List<KnowledgeChunk>();
        PointId? offset = null;
        while (listed.Count < limit)
        {
            var page = await _client.ScrollAsync(
                _collectionName,
                filter: filter,
                limit: (uint)Math.Min(256, limit - listed.Count),
                offset: offset,
                payloadSelector: true,
                cancellationToken: ct).ConfigureAwait(false);
            listed.AddRange(page.Result.Select(p => MapPayload(p.Id, p.Payload, 0f)));
            if (page.NextPageOffset is null || page.Result.Count == 0)
                break;
            offset = page.NextPageOffset;
        }

        return listed;
    }

    /// <summary>
    /// Makes a datetime payload index on <paramref name="key"/>, once per store; ordering by a key needs one. A client that
    /// may only read is refused even an index the collection has, which its listing then uses.
    /// </summary>
    private async Task EnsureDateIndexAsync(string key, CancellationToken ct)
    {
        if (_dateIndexes.ContainsKey(key))
            return;

        try
        {
            await _client.CreatePayloadIndexAsync(_collectionName, PayloadPath(key), PayloadSchemaType.Datetime, wait: true, cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.PermissionDenied)
        {
        }

        _dateIndexes.TryAdd(key, true);
    }

    private async Task EnsureCollectionAsync(CancellationToken ct)
    {
        if (_initialized) return;

        await _initLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_initialized) return;

            var exists = await _client.CollectionExistsAsync(_collectionName, ct).ConfigureAwait(false);
            if (!exists)
            {
                await _client.CreateCollectionAsync(
                    _collectionName,
                    new VectorParams { Size = _vectorSize, Distance = Distance.Cosine },
                    cancellationToken: ct).ConfigureAwait(false);

                // Create payload index for source field to speed up deletion/filtering
                await _client.CreatePayloadIndexAsync(
                    _collectionName,
                    "source", // Assuming 'source' is the key used in metadata
                    PayloadSchemaType.Keyword,
                    cancellationToken: ct).ConfigureAwait(false);
            }

            _initialized = true;
        }
        finally
        {
            _initLock.Release();
        }
    }

    private static Filter? BuildFilter(KnowledgeFilter? filter)
    {
        if (filter is null)
            return null;

#pragma warning disable ANNKEEXP004 // applies the experimental AnyOf
        List<Condition> conditions =
        [
            .. filter.Select(kv => kv.Key == IdFilterKey
                ? Conditions.HasId([.. PointIds(kv.Value)])
                : Conditions.MatchKeyword(PayloadPath(kv.Key), kv.Value)),
            .. filter.AnyOf.Select(kv => kv.Key == IdFilterKey
                ? Conditions.HasId([.. kv.Value.SelectMany(PointIds)])
                : Conditions.Match(PayloadPath(kv.Key), kv.Value)),
        ];
#pragma warning restore ANNKEEXP004

        return conditions.Count == 0 ? null : new Filter { Must = { conditions } };
    }

    /// <summary>
    /// The path Qdrant reads as the top-level payload field <paramref name="key"/>, for a filter, an order or an index.
    /// A key is a path in which <c>.</c> steps into a nested field and only letters, digits, <c>_</c> and <c>-</c> may
    /// go unquoted, so a key holding any other character (<c>entity:document:notes/a.md</c>) is put in double quotes.
    /// Qdrant has no escape inside the quotes, so it refuses a key holding <c>"</c> or <c>\</c>.
    /// </summary>
    private static string PayloadPath(string key) =>
        key.All(c => char.IsLetterOrDigit(c) || c is '_' or '-') ? key : $"\"{key}\"";

    private static KnowledgeChunk MapScoredPoint(ScoredPoint point) => MapPayload(point.Id, point.Payload, point.Score);

    private static KnowledgeChunk MapPayload(PointId id, IDictionary<string, Value> payload, float score)
    {
        var metadata = new Dictionary<string, string>();
        var text = string.Empty;
        var documentId = id.Uuid;

        foreach (var (key, value) in payload)
        {
            var stringValue = value.StringValue;
            if (key == TextPayloadKey)
                text = stringValue;
            else if (key == IdPayloadKey)
                documentId = stringValue;
            else if (key != MetadataHashPayloadKey)
                metadata[key] = stringValue;
        }

        return new KnowledgeChunk
        {
            Id = documentId,
            Text = text,
            Score = score,
            Metadata = metadata
        };
    }

    private static PointId ToPointId(string documentId) =>
        new() { Uuid = ToUuidV5(documentId).ToString("D") };

    /// <summary>
    /// The point ids a chunk ID may be stored under: its hash, as <see cref="UpsertAsync"/> writes it, and the ID itself
    /// when it is a UUID, the point ID of a point written without <c>_id</c>.
    /// </summary>
    private static IEnumerable<Guid> PointIds(string id) =>
        Guid.TryParse(id, out var uuid) ? [ToUuidV5(id), uuid] : [ToUuidV5(id)];

    /// <summary>
    /// RFC 4122 §4.3 — generates a version 5 UUID using SHA-1 hashing of the namespace UUID and name.
    /// </summary>
    /// <param name="name">The name from which to generate the UUID.</param>
    /// <returns>A version 5 UUID.</returns>
    private static Guid ToUuidV5(string name)
    {
        var namespaceId = UuidNamespaceDns;
        var namespaceBytes = namespaceId.ToByteArray();
        SwapGuidBytes(namespaceBytes);

        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        var input = new byte[namespaceBytes.Length + nameBytes.Length];
        Buffer.BlockCopy(namespaceBytes, 0, input, 0, namespaceBytes.Length);
        Buffer.BlockCopy(nameBytes, 0, input, namespaceBytes.Length, nameBytes.Length);

        var hash = System.Security.Cryptography.SHA1.HashData(input);
        var result = new byte[16];
        Array.Copy(hash, result, 16);

        result[6] = (byte)((result[6] & 0x0F) | 0x50);
        result[8] = (byte)((result[8] & 0x3F) | 0x80);

        SwapGuidBytes(result);
        return new Guid(result);
    }

    private static void SwapGuidBytes(byte[] bytes)
    {
        (bytes[0], bytes[3]) = (bytes[3], bytes[0]);
        (bytes[1], bytes[2]) = (bytes[2], bytes[1]);
        (bytes[4], bytes[5]) = (bytes[5], bytes[4]);
        (bytes[6], bytes[7]) = (bytes[7], bytes[6]);
    }
}
