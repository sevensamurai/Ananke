using System.Globalization;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge.Catalog;
using Grpc.Core;
using Qdrant.Client;
using Qdrant.Client.Grpc;

namespace Ananke.Qdrant;

/// <summary>
/// Qdrant-backed <see cref="IKnowledgeCatalog"/> storing one point per source document
/// in a dedicated catalog collection. The point vector is the embedding of the summary
/// and keywords, enabling semantic discovery via <see cref="DiscoverAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// Point IDs are deterministic UUIDs derived from the source string, matching the
/// convention used by <see cref="QdrantKnowledgeStore"/>.
/// </para>
/// <para>
/// Catalog metadata is stored as Qdrant payload fields:
/// <c>source</c>, <c>keywords</c> (comma-separated), <c>category</c>,
/// <c>indexed_at</c> and optional <c>effective_at</c> (Unix seconds), <c>chunk_count</c>, and optional <c>superseded_by</c>.
/// </para>
/// </remarks>
public sealed class QdrantKnowledgeCatalog : IKnowledgeCatalog
{
    private const string TextPayloadKey = "_text";
    private const string SourcePayloadKey = "source";
    private const string KeywordsPayloadKey = "keywords";
    private const string CategoryPayloadKey = "category";
    private const string IndexedAtPayloadKey = "indexed_at";
    private const string EffectiveAtPayloadKey = "effective_at";
    private const string ReplacesPayloadKey = "replaces";
    private const string ChunkCountPayloadKey = "chunk_count";
    private const string SupersededByPayloadKey = "superseded_by";
    private const string FieldsPayloadKey = "fields";

    /// <summary>The payload key holding each header field as <c>key=value</c>, lower case, so browsing can match one.</summary>
    internal const string FieldValuesPayloadKey = "field_values";

    private readonly QdrantClient _client;
    private readonly IEmbeddingModel _embedder;
    private readonly string _collectionName;
    private readonly uint _vectorSize;
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _initialized;
    private bool _effectiveAtIndexed;
    private bool _replacesIndexed;

    /// <summary>
    /// Creates a Qdrant-backed knowledge catalog.
    /// </summary>
    /// <param name="client">Qdrant gRPC client instance.</param>
    /// <param name="embedder">Embedding model for vectorizing catalog summaries.</param>
    /// <param name="collectionName">
    /// Qdrant collection name for catalog entries. Default is <c>"knowledge_catalog"</c>.
    /// </param>
    /// <param name="vectorSize">
    /// Dimensionality of the embedding vectors. Must match the embedding model output.
    /// Default is <c>1536</c>.
    /// </param>
    public QdrantKnowledgeCatalog(
        QdrantClient client,
        IEmbeddingModel embedder,
        string collectionName = "knowledge_catalog",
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
    public async Task IndexAsync(CatalogEntry entry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);

        var embeddingText = BuildEmbeddingText(entry);
        var embedding = await _embedder.EmbedAsync(embeddingText, ct).ConfigureAwait(false);

        var payload = BuildPayload(entry, embeddingText);

        var point = new PointStruct
        {
            Id = ToPointId(entry.Source),
            Vectors = embedding.ToArray(),
            Payload = { payload }
        };

        await _client.UpsertAsync(_collectionName, [point], cancellationToken: ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string source, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);

        await _client.DeleteAsync(
            _collectionName,
            [ToPointId(source)],
            cancellationToken: ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<CatalogEntry?> GetAsync(string source, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);

        var points = await _client.RetrieveAsync(
            _collectionName,
            [ToPointId(source)],
            withPayload: true,
            cancellationToken: ct).ConfigureAwait(false);

        var point = points.FirstOrDefault();
        return point is null ? null : MapRetrievedPoint(point);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CatalogEntry>> GetManyAsync(IEnumerable<string> sources, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var names = sources.Distinct(StringComparer.Ordinal).ToArray();
        foreach (var source in names)
            ArgumentException.ThrowIfNullOrWhiteSpace(source, nameof(sources));
        if (names.Length == 0)
            return [];

        await EnsureCollectionAsync(ct).ConfigureAwait(false);
        var points = await _client.RetrieveAsync(
            _collectionName,
            [.. names.Select(ToPointId)],
            withPayload: true,
            cancellationToken: ct).ConfigureAwait(false);
        return [.. points.Select(MapRetrievedPoint)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>replaces</c> holds the sources as a JSON array in one string, with a full-text index made the first time this is
    /// asked, on a collection made earlier too. The query matches the words of the source as JSON writes it, and each entry
    /// found is checked against its <see cref="CatalogEntry.Replaces"/>. A source with no letter or digit has no words for
    /// the index to match, so every entry is read and checked. A client that may only read does not make the index, and its
    /// query runs with or without one.
    /// </remarks>
    public async Task<IReadOnlyList<CatalogEntry>> GetReplacingAsync(string source, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);
        await EnsureReplacesIndexAsync(ct).ConfigureAwait(false);

        var written = System.Text.Json.JsonSerializer.Serialize(source);
        var filter = written.Any(char.IsLetterOrDigit)
            ? new Filter { Must = { Conditions.MatchText(ReplacesPayloadKey, written) } }
            : null;
        var entries = new List<CatalogEntry>();
        PointId? offset = null;
        do
        {
            var page = await _client.ScrollAsync(
                _collectionName, filter: filter, limit: 256, offset: offset, payloadSelector: true, cancellationToken: ct).ConfigureAwait(false);
            entries.AddRange(page.Result.Select(MapRetrievedPoint).Where(e => e.Replaces.Contains(source, StringComparer.Ordinal)));
            offset = page.NextPageOffset;
        }
        while (offset is not null);
        return entries;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CatalogSearchResult>> DiscoverAsync(
        string query, int topK = 5, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        await EnsureCollectionAsync(ct).ConfigureAwait(false);

        var queryEmbedding = await _embedder.EmbedAsync(query, ct).ConfigureAwait(false);

        // Filter out superseded entries (where 'superseded_by' is null)
        var filter = new Filter
        {
            Must = { Conditions.IsNull(SupersededByPayloadKey) }
        };

        var results = await _client.QueryAsync(
            collectionName: _collectionName,
            query: queryEmbedding.ToArray(),
            filter: filter,
            limit: (ulong)topK,
            payloadSelector: true,
            cancellationToken: ct).ConfigureAwait(false);

        return results
            .Select(MapScoredPoint)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CatalogEntry>> BrowseAsync(
        CatalogBrowseOptions? options = null, CancellationToken ct = default)
    {
        await EnsureCollectionAsync(ct).ConfigureAwait(false);
        options ??= new CatalogBrowseOptions();

        var filter = new Filter();

        // Only show active entries
        filter.Must.Add(Conditions.IsNull(SupersededByPayloadKey));

        if (options.Category is not null)
        {
            filter.Must.Add(Conditions.MatchKeyword(CategoryPayloadKey, options.Category));
        }

        if (options.Field is not null)
        {
            filter.Must.Add(Conditions.MatchKeyword(FieldValuesPayloadKey, FieldValue(options.Field, options.Value ?? "")));
        }

        if (options.NotOlderThan is not null)
        {
            // indexed_at is held as Unix seconds.
            filter.Must.Add(Conditions.Range(
                IndexedAtPayloadKey,
                new global::Qdrant.Client.Grpc.Range { Gte = options.NotOlderThan.Value.ToUnixTimeSeconds() }));
        }

        if (options.Order == CatalogBrowseOrder.IndexedAt)
            return await ScrollAsync(filter, IndexedAtPayloadKey, options.Limit, ct).ConfigureAwait(false);

        // By each document's own date, else when it was indexed: the newest of those with a date, ordered by it, and of
        // those without, ordered by when they were indexed, hold the newest of all.
        await EnsureEffectiveAtIndexAsync(ct).ConfigureAwait(false);
        var dated = filter.Clone();
        dated.MustNot.Add(Conditions.IsEmpty(EffectiveAtPayloadKey));
        var undated = filter.Clone();
        undated.Must.Add(Conditions.IsEmpty(EffectiveAtPayloadKey));
        var both = await Task.WhenAll(
            ScrollAsync(dated, EffectiveAtPayloadKey, options.Limit, ct),
            ScrollAsync(undated, IndexedAtPayloadKey, options.Limit, ct)).ConfigureAwait(false);
        return [.. both.SelectMany(e => e).OrderByDescending(e => e.EffectiveAt ?? e.IndexedAt).Take(options.Limit)];
    }

    /// <summary>
    /// Makes the integer index on effective_at that ordering by it needs, once per catalog, the first time entries are
    /// browsed by it; a collection made earlier gets it too.
    /// </summary>
    private async Task EnsureEffectiveAtIndexAsync(CancellationToken ct)
    {
        if (_effectiveAtIndexed)
            return;

        await CreateIndexIfAllowedAsync(EffectiveAtPayloadKey, PayloadSchemaType.Integer, ct).ConfigureAwait(false);
        _effectiveAtIndexed = true;
    }

    /// <summary>Makes the full-text index on replaces, once per catalog.</summary>
    private async Task EnsureReplacesIndexAsync(CancellationToken ct)
    {
        if (_replacesIndexed)
            return;

        await CreateIndexIfAllowedAsync(ReplacesPayloadKey, PayloadSchemaType.Text, ct).ConfigureAwait(false);
        _replacesIndexed = true;
    }

    /// <summary>Makes a payload index and waits for it, unless the client is not allowed to.</summary>
    private async Task CreateIndexIfAllowedAsync(string key, PayloadSchemaType type, CancellationToken ct)
    {
        try
        {
            await _client.CreatePayloadIndexAsync(_collectionName, key, type, wait: true, cancellationToken: ct).ConfigureAwait(false);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.PermissionDenied)
        {
            // A client that may only read is refused even an index the collection has, which its query then uses.
        }
    }

    /// <summary>The entries matching <paramref name="filter"/>, newest first by the integer payload <paramref name="key"/>.</summary>
    private async Task<List<CatalogEntry>> ScrollAsync(Filter filter, string key, int limit, CancellationToken ct)
    {
        if (limit <= 0)
            return [];

        var scrolled = await _client.ScrollAsync(
            _collectionName,
            filter: filter,
            limit: (uint)limit,
            payloadSelector: true,
            orderBy: new OrderBy { Key = key, Direction = Direction.Desc },
            cancellationToken: ct).ConfigureAwait(false);
        return [.. scrolled.Result.Select(MapRetrievedPoint)];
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

                // Create payload indexes for efficient filtering
                await _client.CreatePayloadIndexAsync(
                    _collectionName,
                    SourcePayloadKey,
                    PayloadSchemaType.Keyword,
                    cancellationToken: ct).ConfigureAwait(false);

                await _client.CreatePayloadIndexAsync(
                    _collectionName,
                    KeywordsPayloadKey,
                    PayloadSchemaType.Keyword,
                    cancellationToken: ct).ConfigureAwait(false);

                await _client.CreatePayloadIndexAsync(
                    _collectionName,
                    CategoryPayloadKey,
                    PayloadSchemaType.Keyword,
                    cancellationToken: ct).ConfigureAwait(false);

                await _client.CreatePayloadIndexAsync(
                    _collectionName,
                    IndexedAtPayloadKey,
                    PayloadSchemaType.Integer, // Unix timestamp range support
                    cancellationToken: ct).ConfigureAwait(false);

                // SupersededBy needs fast IsNull check
                await _client.CreatePayloadIndexAsync(
                    _collectionName,
                    SupersededByPayloadKey,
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

    private static string BuildEmbeddingText(CatalogEntry entry)
    {
        var keywords = entry.Keywords.Count > 0
            ? string.Join(", ", entry.Keywords)
            : string.Empty;

        return $"{entry.Summary}\nKeywords: {keywords}\nCategory: {entry.Category}";
    }

    /// <summary>The point's payload for <paramref name="entry"/>, read back by <see cref="MapPayload"/>.</summary>
    internal static Dictionary<string, Value> BuildPayload(CatalogEntry entry, string embeddingText) => new()
    {
        [TextPayloadKey] = embeddingText,
        [SourcePayloadKey] = entry.Source,
        [KeywordsPayloadKey] = string.Join(",", entry.Keywords),
        [CategoryPayloadKey] = entry.Category,
        [IndexedAtPayloadKey] = entry.IndexedAt.ToUnixTimeSeconds(),
        [EffectiveAtPayloadKey] = entry.EffectiveAt is { } effectiveAt
            ? new Value { IntegerValue = effectiveAt.ToUnixTimeSeconds() }
            : new Value { NullValue = default },
        [ChunkCountPayloadKey] = entry.ChunkCount.ToString(),
        [ReplacesPayloadKey] = System.Text.Json.JsonSerializer.Serialize(entry.Replaces),
        [FieldsPayloadKey] = System.Text.Json.JsonSerializer.Serialize(entry.Fields),
        [FieldValuesPayloadKey] = new Value
        {
            ListValue = new ListValue { Values = { entry.Fields.Select(f => new Value { StringValue = FieldValue(f.Key, f.Value) }) } },
        },
        [SupersededByPayloadKey] = entry.SupersededBy is not null
            ? new Value { StringValue = entry.SupersededBy }
            : new Value { NullValue = default }
    };

    /// <summary>A header field as <see cref="FieldValuesPayloadKey"/> holds it: <c>key=value</c>, lower case.</summary>
    private static string FieldValue(string key, string value) =>
        $"{key.ToLowerInvariant()}={value.ToLowerInvariant()}";

    internal static CatalogEntry MapPayload(IReadOnlyDictionary<string, Value> payload)
    {
        var source = payload.TryGetValue(SourcePayloadKey, out var s) ? s.StringValue : string.Empty;
        var keywords = payload.TryGetValue(KeywordsPayloadKey, out var kw)
            ? kw.StringValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList()
            : [];
        var category = payload.TryGetValue(CategoryPayloadKey, out var cat) ? cat.StringValue : string.Empty;

        var indexedAt = DateTimeOffset.MinValue;
        if (payload.TryGetValue(IndexedAtPayloadKey, out var ts))
        {
            if (ts.KindCase == Value.KindOneofCase.IntegerValue)
                indexedAt = DateTimeOffset.FromUnixTimeSeconds(ts.IntegerValue);
            else if (ts.KindCase == Value.KindOneofCase.DoubleValue)
                indexedAt = DateTimeOffset.FromUnixTimeSeconds((long)ts.DoubleValue);
            else if (ts.KindCase == Value.KindOneofCase.StringValue && DateTimeOffset.TryParse(ts.StringValue, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                indexedAt = parsed;
        }

        DateTimeOffset? effectiveAt = payload.TryGetValue(EffectiveAtPayloadKey, out var ea)
                                      && ea.KindCase == Value.KindOneofCase.IntegerValue
            ? DateTimeOffset.FromUnixTimeSeconds(ea.IntegerValue)
            : null;

        var chunkCount = payload.TryGetValue(ChunkCountPayloadKey, out var cc)
                         && int.TryParse(cc.StringValue, out var count)
            ? count
            : 0;
        var supersededBy = payload.TryGetValue(SupersededByPayloadKey, out var sb)
                           && sb.KindCase == Value.KindOneofCase.StringValue
                           && sb.StringValue.Length > 0
            ? sb.StringValue
            : null;

        // Summary is reconstructed from the embedded text or from the source payload
        var summary = payload.TryGetValue(TextPayloadKey, out var text)
            ? text.StringValue.Split('\n')[0]
            : string.Empty;

        return new CatalogEntry
        {
            Source = source,
            Summary = summary,
            Keywords = keywords,
            Category = category,
            IndexedAt = indexedAt,
            EffectiveAt = effectiveAt,
            Replaces = payload.TryGetValue(ReplacesPayloadKey, out var rp) && rp.KindCase == Value.KindOneofCase.StringValue
                ? System.Text.Json.JsonSerializer.Deserialize<string[]>(rp.StringValue) ?? []
                : [],
            Fields = payload.TryGetValue(FieldsPayloadKey, out var fp) && fp.KindCase == Value.KindOneofCase.StringValue
                ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(fp.StringValue) ?? []
                : [],
            ChunkCount = chunkCount,
            SupersededBy = supersededBy
        };
    }

    private static CatalogEntry MapRetrievedPoint(RetrievedPoint point) =>
        MapPayload(point.Payload);

    private static CatalogSearchResult MapScoredPoint(ScoredPoint point) =>
        new()
        {
            Entry = MapPayload(point.Payload),
            Score = point.Score
        };

    private static PointId ToPointId(string source) =>
        new() { Uuid = ToUuidV5(source).ToString("D") };

    private static Guid ToUuidV5(string name)
    {
        var namespaceId = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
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
