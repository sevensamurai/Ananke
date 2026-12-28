namespace Ananke.Abstractions.Graph.Algorithms;

/// <summary>
/// <see cref="ICentralityScorer"/> that ranks nodes by normalised degree
/// (the number of edges a node has, in or out, divided by the highest such number among the scored nodes).
/// A self-loop counts once.
/// This is the default scorer; swap in <see cref="PageRankCentralityScorer"/>
/// for a propagation-based alternative.
/// </summary>
/// <remarks>
/// It scores a graph that lists its nodes, an <see cref="IListableKnowledgeGraph"/>, and throws
/// <see cref="NotSupportedException"/> for any other graph, never returning an empty result for it.
/// </remarks>
public sealed class DegreeCentralityScorer : ICentralityScorer
{
    /// <inheritdoc/>
    /// <exception cref="NotSupportedException"><paramref name="graph"/> is not an <see cref="IListableKnowledgeGraph"/>.</exception>
    public async Task<IReadOnlyDictionary<string, float>> ScoreAsync(
        IKnowledgeGraph graph,
        string? nodeKindFilter = null,
        CancellationToken ct = default)
    {
        var nodes = await CentralityNodes.ListAsync(graph, nodeKindFilter, nameof(DegreeCentralityScorer), ct)
            .ConfigureAwait(false);

        var degrees = new Dictionary<string, int>(nodes.Count);
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            var edges = await graph.NeighborsAsync(node.Id, ct: ct).ConfigureAwait(false);
            degrees[node.Id] = edges.Count;
        }

        var maxDegree = degrees.Count == 0 ? 0 : degrees.Values.Max();

        var result = new Dictionary<string, float>(degrees.Count);
        foreach (var (id, deg) in degrees)
            result[id] = maxDegree > 0 ? deg / (float)maxDegree : 0f;

        return result;
    }
}
