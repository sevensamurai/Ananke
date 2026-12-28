using Ananke.Abstractions.Graph;

namespace Ananke.Abstractions.Tests.Graph;

/// <summary>An <see cref="IKnowledgeGraph"/> that holds nodes and edges but does not list its nodes.</summary>
internal sealed class UnlistedKnowledgeGraph : IKnowledgeGraph
{
    private readonly InMemoryKnowledgeGraph _inner = new();

    public Task UpsertNodeAsync(GraphNode node, CancellationToken ct = default) => _inner.UpsertNodeAsync(node, ct);

    public Task UpsertEdgeAsync(GraphEdge edge, CancellationToken ct = default) => _inner.UpsertEdgeAsync(edge, ct);

    public Task<GraphNode?> GetNodeAsync(string id, CancellationToken ct = default) => _inner.GetNodeAsync(id, ct);

    public Task<IReadOnlyList<GraphEdge>> NeighborsAsync(string nodeId, string? relation = null, CancellationToken ct = default) =>
        _inner.NeighborsAsync(nodeId, relation, ct);

    public Task<IReadOnlyList<GraphNode>> ExpandAsync(
        IReadOnlyList<string> seedNodeIds, int hops, int maxNodes, CancellationToken ct = default) =>
        _inner.ExpandAsync(seedNodeIds, hops, maxNodes, ct);

    public Task<int> NodeCountAsync(CancellationToken ct = default) => _inner.NodeCountAsync(ct);

    public Task<int> EdgeCountAsync(CancellationToken ct = default) => _inner.EdgeCountAsync(ct);
}
