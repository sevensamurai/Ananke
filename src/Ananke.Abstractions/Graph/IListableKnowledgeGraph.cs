using System.Diagnostics.CodeAnalysis;

namespace Ananke.Abstractions.Graph;

/// <summary>
/// A knowledge graph that can list every node it holds, as <see cref="Algorithms.DegreeCentralityScorer"/> and
/// <see cref="Algorithms.PageRankCentralityScorer"/> need to score a whole graph.
/// </summary>
/// <remarks>
/// <see cref="InMemoryKnowledgeGraph"/> and <c>MemgraphKnowledgeGraph</c> implement it.
/// </remarks>
[Experimental(ExperimentalApis.GraphListing, Message = ExperimentalApis.GraphListingMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public interface IListableKnowledgeGraph : IKnowledgeGraph
{
    /// <summary>Returns every node in the graph, ordered by <see cref="GraphNode.Id"/> (ordinal).</summary>
    Task<IReadOnlyList<GraphNode>> ListNodesAsync(CancellationToken ct = default);
}
