using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Catalog;

namespace Ananke.Learning.EntityMemory;

/// <summary>
/// Decorator that scopes an <see cref="IKnowledgeStore"/> to a specific entity
/// by injecting entity metadata on upsert and adding entity filters on search
/// and delete operations.
/// </summary>
/// <remarks>
/// <para>
/// A caller's filter is copied with its <see cref="KnowledgeFilter.AnyOf"/>, and the entity is added as an entry, which
/// a document must match whatever <see cref="KnowledgeFilter.AnyOf"/> holds, so a filter can't reach another entity.
/// </para>
/// <para>
/// Every id it writes starts with the entity in the inner store, <c>{entity}:{id}</c> (the entity escaped as in a URI),
/// so documents of one id written through stores scoped to different entities, such as the chunks and records of one
/// source, are kept apart. It gives back the ids it was given: search and listing return them without the entity, and
/// the key <c>id</c> of a filter, and the id of a chunk to update, name them as they were upserted. A
/// <c>LinkedKnowledgeStore</c> follows its graph by the ids the store it wraps gives, which are the ids a
/// <c>DocumentLinkExtractor</c> given this store links: put it over this store, not under it.
/// </para>
/// <para>
/// As an <see cref="IKnowledgeStoreDecorator"/> it names the store it scopes and the entity, so records steps on it and on
/// that store, or on another store scoped to the same entity, are refused together (<c>CompositeDocumentRecords</c>),
/// while steps scoped to different entities are not.
/// </para>
/// </remarks>
/// <param name="inner">The shared knowledge store.</param>
/// <param name="entityId">The entity to scope to.</param>
#pragma warning disable ANNKEEXP004 // implements the experimental listing and decorator
public sealed class EntityScopedKnowledgeStore(
    IKnowledgeStore inner, string entityId) : IListableKnowledgeStore, IKnowledgeStoreDecorator
{
    internal const string EntityIdMetadataKey = "entity_id";

    private const string IdKey = "id";

    /// <summary>
    /// What the id of every document upserted through this store starts with in the inner store: the entity, escaped so
    /// it holds no <c>:</c>, then <c>:</c>.
    /// </summary>
    private readonly string _idPrefix = $"{Uri.EscapeDataString(entityId)}:";

    /// <inheritdoc />
    public IKnowledgeStore Inner => inner;

    /// <inheritdoc />
    /// <remarks>The entity, as <c>entity_id</c>.</remarks>
    public IReadOnlyDictionary<string, string> Scope { get; } = new Dictionary<string, string> { [EntityIdMetadataKey] = entityId }.AsReadOnly();
#pragma warning restore ANNKEEXP004

    /// <inheritdoc />
    public async Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(
        string query, SearchOptions? options = null, CancellationToken ct = default)
    {
        options ??= new SearchOptions();
        var found = await inner.SearchAsync(query, options with { Filter = Scoped(options.Filter) }, ct).ConfigureAwait(false);
        return [.. found.Select(Unscoped)];
    }

    /// <inheritdoc />
    public async Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default)
    {
        var scoped = documents.Select(doc => doc with
        {
            Id = _idPrefix + doc.Id,
            Metadata = new Dictionary<string, string>(doc.Metadata) { [EntityIdMetadataKey] = entityId },
        });

        // The chunks a DocumentProcessor deletes after this upsert, named by the ids it listed through this store, are
        // named by their ids in the inner store for a CatalogAwareKnowledgeStore under it. Set here, the change lasts
        // only for this call.
        if (CatalogAwareKnowledgeStore.Deleting.Value is { Count: > 0 } deleting)
            CatalogAwareKnowledgeStore.Deleting.Value = deleting.Select(id => _idPrefix + id).ToHashSet(StringComparer.Ordinal);

        await inner.UpsertAsync(scoped, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
#pragma warning disable ANNKEEXP004 // reads the experimental AnyOf
        if (filter.Count == 0 && filter.AnyOf.Count == 0)
            throw new ArgumentException("A delete with an empty filter would remove every document; name what to delete.", nameof(filter));
#pragma warning restore ANNKEEXP004

        return inner.DeleteAsync(Scoped(filter), ct);
    }

    /// <inheritdoc />
#pragma warning disable ANNKEEXP004 // lists through the experimental listing
    public async Task<IReadOnlyList<KnowledgeChunk>> ListAsync(
        KnowledgeFilter filter, int limit = 1000, KnowledgeDateOrder? order = null, CancellationToken ct = default)
    {
        if (inner is not IListableKnowledgeStore listable)
            throw new NotSupportedException($"The store this one scopes ({inner.GetType().Name}) can't list.");

        var listed = await listable.ListAsync(Scoped(filter), limit, order, ct).ConfigureAwait(false);
        return [.. listed.Select(Unscoped)];
    }

    /// <inheritdoc />
    /// <remarks>
    /// The entity is set in both the listed metadata and the new one, as on upsert, so a chunk of another entity is
    /// never changed and a chunk never leaves this entity.
    /// </remarks>
    public Task UpdateMetadataAsync(KnowledgeChunk listed, IReadOnlyDictionary<string, string> metadata, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(listed);
        ArgumentNullException.ThrowIfNull(metadata);
        if (inner is not IListableKnowledgeStore listable)
            throw new NotSupportedException($"The store this one scopes ({inner.GetType().Name}) can't list.");

        var scoped = listed with
        {
            Id = _idPrefix + listed.Id,
            Metadata = new Dictionary<string, string>(listed.Metadata) { [EntityIdMetadataKey] = entityId },
        };
        return listable.UpdateMetadataAsync(scoped, new Dictionary<string, string>(metadata) { [EntityIdMetadataKey] = entityId }, ct);
    }

    /// <summary>
    /// <paramref name="filter"/> for the inner store: copied with this entity added as an entry, and the ids it names
    /// (its key <c>id</c>, as an entry or in <see cref="KnowledgeFilter.AnyOf"/>) as this store writes them.
    /// </summary>
    private KnowledgeFilter Scoped(KnowledgeFilter? filter)
    {
        var scoped = (filter ?? new KnowledgeFilter()).Copy();
        scoped[EntityIdMetadataKey] = entityId;
        if (scoped.TryGetValue(IdKey, out var id))
            scoped[IdKey] = _idPrefix + id;
        if (scoped.AnyOf.TryGetValue(IdKey, out var ids))
            scoped.AnyOf[IdKey] = [.. ids.Select(i => _idPrefix + i)];
        return scoped;
    }

    /// <summary><paramref name="chunk"/> with the id it was upserted with through this store.</summary>
    private KnowledgeChunk Unscoped(KnowledgeChunk chunk) =>
        chunk.Id.StartsWith(_idPrefix, StringComparison.Ordinal) ? chunk with { Id = chunk.Id[_idPrefix.Length..] } : chunk;
#pragma warning restore ANNKEEXP004
}
