using System.Collections.Concurrent;
using Ananke.Abstractions.Graph.Algorithms;

namespace Ananke.Abstractions.Graph;

/// <summary>
/// Thread-safe, in-memory implementation of <see cref="IKnowledgeGraph"/>.
/// Suitable for tests and single-process workloads; replace with a persistent
/// backend by implementing <see cref="IKnowledgeGraph"/> for the target store.
/// A relation is stored, matched and returned upper-cased with its spaces as underscores, as Memgraph stores a
/// relationship type, so relations that differ only in case are one relation. A relation Memgraph refuses (one that,
/// so normalised, is not a letter followed by letters, digits and underscores) is refused here too, with an
/// <see cref="ArgumentException"/>.
/// </summary>
#pragma warning disable ANNKEEXP005 // implements the experimental node listing
public sealed class InMemoryKnowledgeGraph : IListableKnowledgeGraph
#pragma warning restore ANNKEEXP005
{
    private readonly ConcurrentDictionary<string, GraphNode> _nodes = new();

    // Forward adjacency: FromId -> edges
    private readonly ConcurrentDictionary<string, List<GraphEdge>> _outEdges = new();

    // Reverse adjacency: ToId -> edges (for symmetric NeighborsAsync)
    private readonly ConcurrentDictionary<string, List<GraphEdge>> _inEdges = new();

    // Edge dedup key -> canonical edge (for upsert semantics)
    private readonly ConcurrentDictionary<string, GraphEdge> _edgeIndex = new();

    private readonly object _edgeLock = new();

    /// <inheritdoc/>
    public Task UpsertNodeAsync(GraphNode node, CancellationToken ct = default)
    {
        RefuseReservedProperties(node.Properties, GraphNode.ReservedPropertyNames, nameof(node));
        _nodes[node.Id] = node;
        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task UpsertEdgeAsync(GraphEdge edge, CancellationToken ct = default)
    {
        RefuseReservedProperties(edge.Properties, GraphEdge.ReservedPropertyNames, nameof(edge));
        edge = edge with { Relation = NormalizeRelation(edge.Relation) };
        var key = EdgeKey(edge.FromId, edge.ToId, edge.Relation);

        lock (_edgeLock)
        {
            if (_edgeIndex.TryGetValue(key, out var existing))
            {
                var mergedWeight = Math.Max(existing.Weight, edge.Weight);
                var mergedProvenance = Promote(existing.Provenance, edge.Provenance);

                if (mergedWeight == existing.Weight && mergedProvenance == existing.Provenance)
                    return Task.CompletedTask;

                var merged = existing with { Weight = mergedWeight, Provenance = mergedProvenance };
                _edgeIndex[key] = merged;
                ReplaceInBucket(_outEdges, existing.FromId, existing, merged);
                ReplaceInBucket(_inEdges, existing.ToId, existing, merged);
            }
            else
            {
                _edgeIndex[key] = edge;
                AddToBucket(_outEdges, edge.FromId, edge);
                AddToBucket(_inEdges, edge.ToId, edge);
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public Task<GraphNode?> GetNodeAsync(string id, CancellationToken ct = default) =>
        Task.FromResult(_nodes.TryGetValue(id, out var node) ? node : null);

    /// <inheritdoc/>
    public Task<IReadOnlyList<GraphEdge>> NeighborsAsync(
        string nodeId,
        string? relation = null,
        CancellationToken ct = default)
    {
        List<GraphEdge> results = [];
        relation = relation is null ? null : NormalizeRelation(relation);

        if (_outEdges.TryGetValue(nodeId, out var outList))
        {
            lock (outList)
            {
                foreach (var e in outList)
                    if (relation is null || e.Relation == relation)
                        results.Add(e);
            }
        }

        if (_inEdges.TryGetValue(nodeId, out var inList))
        {
            lock (inList)
            {
                // A self-loop is in both lists; the outgoing pass above already returned it.
                foreach (var e in inList)
                    if (e.FromId != nodeId && (relation is null || e.Relation == relation))
                        results.Add(e);
            }
        }

        return Task.FromResult<IReadOnlyList<GraphEdge>>(results);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<GraphNode>> ExpandAsync(
        IReadOnlyList<string> seedNodeIds,
        int hops,
        int maxNodes,
        CancellationToken ct = default) =>
        await BreadthFirstExpansion.ExpandAsync(this, seedNodeIds, hops, maxNodes, ct)
            .ConfigureAwait(false);

    /// <inheritdoc/>
    public Task<int> NodeCountAsync(CancellationToken ct = default) =>
        Task.FromResult(_nodes.Count);

    /// <inheritdoc/>
    public Task<int> EdgeCountAsync(CancellationToken ct = default) =>
        Task.FromResult(_edgeIndex.Count);

    /// <inheritdoc/>
    public Task<IReadOnlyList<GraphNode>> ListNodesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<GraphNode>>([.. _nodes.Values.OrderBy(n => n.Id, StringComparer.Ordinal)]);

    // ── helpers ─────────────────────────────────────────────────────────────

    private static string NormalizeRelation(string relation)
    {
        var label = relation.ToUpperInvariant().Replace(' ', '_');
        if (label.Length == 0 || label[0] is < 'A' or > 'Z' || !label.All(c => c is (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_'))
            throw new ArgumentException(
                $"Relation '{relation}' normalises to '{label}', which Memgraph refuses as a relationship type. " +
                "Only letters, digits, and underscores are permitted, starting with a letter.",
                nameof(relation));
        return label;
    }

    private static void RefuseReservedProperties(
        IReadOnlyDictionary<string, string> properties, IReadOnlySet<string> reserved, string paramName)
    {
        var key = properties.Keys.FirstOrDefault(reserved.Contains);
        if (key is not null)
            throw new ArgumentException(
                $"Property '{key}' is reserved for the graph's own field of that name and cannot be set in Properties.",
                paramName);
    }

    private static string EdgeKey(string from, string to, string relation) =>
        $"{from}\0{to}\0{relation}";

    private static EdgeProvenance Promote(EdgeProvenance existing, EdgeProvenance incoming)
    {
        // Provenance promotion only; never demote Extracted to anything lower.
        if (existing == EdgeProvenance.Extracted)
            return EdgeProvenance.Extracted;
        if (incoming == EdgeProvenance.Extracted)
            return EdgeProvenance.Extracted;
        if (existing == EdgeProvenance.Inferred || incoming == EdgeProvenance.Inferred)
            return EdgeProvenance.Inferred;
        return EdgeProvenance.Ambiguous;
    }

    private static void AddToBucket(
        ConcurrentDictionary<string, List<GraphEdge>> dict,
        string key,
        GraphEdge edge)
    {
        var bucket = dict.GetOrAdd(key, _ => []);
        lock (bucket)
            bucket.Add(edge);
    }

    private static void ReplaceInBucket(
        ConcurrentDictionary<string, List<GraphEdge>> dict,
        string key,
        GraphEdge old,
        GraphEdge replacement)
    {
        if (!dict.TryGetValue(key, out var bucket))
            return;
        lock (bucket)
        {
            var idx = bucket.IndexOf(old);
            if (idx >= 0)
                bucket[idx] = replacement;
        }
    }
}
