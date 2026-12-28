namespace Ananke.Abstractions.Graph.Algorithms;

/// <summary>The nodes a centrality scorer scores: every node of a graph that lists them, optionally of one kind.</summary>
internal static class CentralityNodes
{
    public static async Task<List<GraphNode>> ListAsync(
        IKnowledgeGraph graph, string? nodeKindFilter, string scorer, CancellationToken ct)
    {
#pragma warning disable ANNKEEXP005 // lists through the experimental node listing
        if (graph is not IListableKnowledgeGraph listable)
            throw new NotSupportedException(
                $"{scorer} scores a graph that lists its nodes: {graph.GetType().Name} does not implement {nameof(IListableKnowledgeGraph)}.");

        var nodes = await listable.ListNodesAsync(ct).ConfigureAwait(false);
#pragma warning restore ANNKEEXP005
        return [.. nodes.Where(n => nodeKindFilter is null || n.EffectiveLabels.Contains(nodeKindFilter))];
    }
}
