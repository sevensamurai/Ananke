using System.Text.RegularExpressions;
using Ananke.Abstractions.Graph;
using Neo4j.Driver;

namespace Ananke.Graph.Memgraph;

/// <summary>
/// <see cref="IKnowledgeGraph"/> backed by Memgraph via the Neo4j Bolt driver.
/// </summary>
/// <remarks>
/// <para>
/// Nodes are stored as Cypher nodes with label <c>:Node</c> and properties
/// <c>id</c>, <c>kind</c>, and one property per entry in
/// <see cref="GraphNode.Properties"/>.
/// </para>
/// <para>
/// Edges are stored as Cypher relationships whose type matches
/// <see cref="GraphEdge.Relation"/> (upper-cased).  Additional metadata
/// (<c>weight</c>, <c>provenance</c>, <c>observedAt</c>, and custom properties)
/// are stored as relationship properties.
/// </para>
/// <para>
/// On upsert, weight uses <c>max(existing, incoming)</c> semantics.
/// Provenance is only promoted, never demoted:
/// <see cref="EdgeProvenance.Inferred"/> → <see cref="EdgeProvenance.Extracted"/>
/// is allowed; the reverse is silently ignored.
/// </para>
/// </remarks>
/// <param name="factory">Opens sessions against the Memgraph instance.</param>
/// <param name="timeProvider">
/// Clock read for an edge stored without <c>observedAt</c>. Defaults to <see cref="TimeProvider.System"/>.
/// </param>
public sealed class MemgraphKnowledgeGraph(MemgraphSessionFactory factory, TimeProvider? timeProvider = null) : IKnowledgeGraph
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // ── Schema bootstrap ──────────────────────────────────────────────────────

    /// <summary>
    /// Creates indexes required for efficient node lookup and edge traversal.
    /// Call once at application startup (idempotent).
    /// </summary>
    public async Task EnsureSchemaAsync(CancellationToken ct = default)
    {
        // Memgraph refuses index changes inside an explicit transaction, so each runs on its own (auto-commit).
        await using var session = factory.OpenSession();
        foreach (var statement in (string[])["CREATE INDEX ON :Node(id);", "CREATE INDEX ON :Node(kind);"])
        {
            ct.ThrowIfCancellationRequested();
            var cursor = await session.RunAsync(statement).ConfigureAwait(false);
            await cursor.ConsumeAsync().ConfigureAwait(false);
        }
    }

    // ── IKnowledgeGraph ───────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task UpsertNodeAsync(GraphNode node, CancellationToken ct = default)
    {
        await using var session = factory.OpenSession();
        var props = BuildNodeProps(node);
        var labels = node.EffectiveLabels.Select(ValidateNodeLabel).ToList();

        // Match purely on the structural :Node label + id, so a node's labels can change
        // between upserts without ever creating a duplicate node. Labels can't be bound as
        // query parameters, so the validated set is interpolated into a second SET clause.
        var cypher = $"MERGE (n:Node {{id: $id}}) SET n += $props SET n:{string.Join(':', labels)}";

        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(cypher, new { id = node.Id, props }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task UpsertEdgeAsync(GraphEdge edge, CancellationToken ct = default)
    {
        await using var session = factory.OpenSession();

        var relation = ValidateRelationLabel(edge.Relation);

        // Provenance ordinal: Extracted=0, Inferred=1, Ambiguous=2. A lower one wins, so an edge is never demoted.
        var provOrdinal = (int)edge.Provenance;

        await session.ExecuteWriteAsync(async tx =>
        {
            await tx.RunAsync(
                $$"""
                MATCH (a:Node {id: $fromId}), (b:Node {id: $toId})
                MERGE (a)-[r:{{relation}}]->(b)
                ON CREATE SET
                    r.weight      = $weight,
                    r.provenance  = $prov,
                    r.observedAt  = $observedAt,
                    r += $props
                ON MATCH SET
                    r.weight      = CASE WHEN $weight > r.weight THEN $weight ELSE r.weight END,
                    r.provenance  = CASE WHEN $prov  < r.provenance THEN $prov ELSE r.provenance END,
                    r += $props
                """,
                new
                {
                    fromId = edge.FromId,
                    toId = edge.ToId,
                    weight = (double)edge.Weight,
                    prov = provOrdinal,
                    observedAt = edge.ObservedAt.ToUnixTimeMilliseconds(),
                    props = BuildEdgeProps(edge),
                }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<GraphNode?> GetNodeAsync(string id, CancellationToken ct = default)
    {
        await using var session = factory.OpenSession();

        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                "MATCH (n:Node {id: $id}) RETURN n",
                new { id }).ConfigureAwait(false);

            var records = await cursor.ToListAsync(ct).ConfigureAwait(false);
            return records.Count == 0 ? null : RecordToNode(records[0]["n"].As<INode>());
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<GraphEdge>> NeighborsAsync(
        string nodeId,
        string? relation = null,
        CancellationToken ct = default)
    {
        await using var session = factory.OpenSession();

        return await session.ExecuteReadAsync(async tx =>
        {
            IResultCursor cursor;

            if (relation is null)
            {
                cursor = await tx.RunAsync(
                    "MATCH (n:Node {id: $id})-[r]-(m:Node) RETURN r, startNode(r).id AS fromId, endNode(r).id AS toId",
                    new { id = nodeId }).ConfigureAwait(false);
            }
            else
            {
                var label = ValidateRelationLabel(relation);
                cursor = await tx.RunAsync(
                    $"MATCH (n:Node {{id: $id}})-[r:{label}]-(m:Node) RETURN r, startNode(r).id AS fromId, endNode(r).id AS toId",
                    new { id = nodeId }).ConfigureAwait(false);
            }

            var records = await cursor.ToListAsync(ct).ConfigureAwait(false);
            return records
                .Select(r => RecordToEdge(r["r"].As<IRelationship>(), r["fromId"].As<string>(), r["toId"].As<string>()))
                .ToList();
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Uses variable-length path matching: <c>MATCH (seed)-[*1..k]-(m)</c>.
    /// When MAGE is available, replace this with
    /// <c>CALL bfs.get(seed, maxHops, ...) YIELD node</c> for better performance
    /// on large graphs.
    /// </remarks>
    public async Task<IReadOnlyList<GraphNode>> ExpandAsync(
        IReadOnlyList<string> seedNodeIds,
        int hops,
        int maxNodes,
        CancellationToken ct = default)
    {
        if (seedNodeIds.Count == 0)
            return [];

        hops = Math.Clamp(hops, 1, 10);
        await using var session = factory.OpenSession();

        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync(
                $$"""
                UNWIND $seeds AS seedId
                MATCH (seed:Node {id: seedId})-[*1..{{hops}}]-(m:Node)
                RETURN DISTINCT m
                LIMIT $maxNodes
                """,
                new { seeds = (IList<string>)seedNodeIds, maxNodes }).ConfigureAwait(false);

            var records = await cursor.ToListAsync(ct).ConfigureAwait(false);
            return records.Select(r => RecordToNode(r["m"].As<INode>())).ToList();
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> NodeCountAsync(CancellationToken ct = default)
    {
        await using var session = factory.OpenSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync("MATCH (n:Node) RETURN count(n) AS c").ConfigureAwait(false);
            var records = await cursor.ToListAsync(ct).ConfigureAwait(false);
            return records[0]["c"].As<int>();
        }).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> EdgeCountAsync(CancellationToken ct = default)
    {
        await using var session = factory.OpenSession();
        return await session.ExecuteReadAsync(async tx =>
        {
            var cursor = await tx.RunAsync("MATCH ()-[r]->() RETURN count(r) AS c").ConfigureAwait(false);
            var records = await cursor.ToListAsync(ct).ConfigureAwait(false);
            return records[0]["c"].As<int>();
        }).ConfigureAwait(false);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static readonly Regex RelationLabelPattern =
        new(@"^[A-Z][A-Z0-9_]*$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Normalises <paramref name="relation"/> to upper-case, replaces spaces with underscores,
    /// then validates the result is a safe Cypher relationship-type identifier.
    /// Throws <see cref="ArgumentException"/> if the result would allow injection.
    /// </summary>
    private static string ValidateRelationLabel(string relation)
    {
        var label = relation.ToUpperInvariant().Replace(' ', '_');
        if (!RelationLabelPattern.IsMatch(label))
            throw new ArgumentException(
                $"Relation '{relation}' produces an unsafe Cypher identifier '{label}'. " +
                "Only letters, digits, and underscores are permitted.",
                nameof(relation));
        return label;
    }

    private static readonly Regex NodeLabelPattern =
        new(@"^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(100));

    /// <summary>
    /// Validates that <paramref name="label"/> is a safe Cypher node-label identifier.
    /// Unlike <see cref="ValidateRelationLabel"/>, no case transformation is applied — node-label
    /// convention is PascalCase, not SCREAMING_SNAKE_CASE — and the literal <c>"Node"</c> label is
    /// rejected, since it is reserved for the structural label every node already carries.
    /// </summary>
    private static string ValidateNodeLabel(string label)
    {
        if (label == "Node")
            throw new ArgumentException(
                "Label 'Node' is reserved for the structural node label.", nameof(label));
        if (!NodeLabelPattern.IsMatch(label))
            throw new ArgumentException(
                $"Label '{label}' is not a valid Cypher identifier. Only letters, digits, and " +
                "underscores are permitted, and it must not start with a digit.",
                nameof(label));
        return label;
    }

    private static Dictionary<string, object?> BuildNodeProps(GraphNode node)
    {
        var d = new Dictionary<string, object?>
        {
            ["id"] = node.Id,
            ["kind"] = node.Kind,
        };
        foreach (var (k, v) in node.Properties)
            d[k] = v;
        return d;
    }

    private static Dictionary<string, object?> BuildEdgeProps(GraphEdge edge)
    {
        var d = new Dictionary<string, object?>();
        foreach (var (k, v) in edge.Properties)
            d[k] = v;
        return d;
    }

    private static GraphNode RecordToNode(INode n)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal) { "id", "kind" };
        var props = n.Properties
            .Where(p => !reserved.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value?.ToString() ?? string.Empty);

        var kind = n["kind"].As<string>();
        var otherLabels = n.Labels
            .Where(l => l != "Node" && l != kind)
            .OrderBy(l => l, StringComparer.Ordinal);

        return new GraphNode
        {
            Id = n["id"].As<string>(),
            Kind = kind,
            Labels = [kind, .. otherLabels],
            Properties = props,
        };
    }

    private GraphEdge RecordToEdge(IRelationship r, string fromId, string toId)
    {
        var reserved = new HashSet<string>(StringComparer.Ordinal)
            { "weight", "provenance", "observedAt" };

        var props = r.Properties
            .Where(p => !reserved.Contains(p.Key))
            .ToDictionary(p => p.Key, p => p.Value?.ToString() ?? string.Empty);

        var prov = r.Properties.TryGetValue("provenance", out var provVal)
            ? (EdgeProvenance)provVal.As<int>()
            : EdgeProvenance.Inferred;

        var observedAt = r.Properties.TryGetValue("observedAt", out var oaVal)
            ? DateTimeOffset.FromUnixTimeMilliseconds(oaVal.As<long>())
            : _timeProvider.GetUtcNow();

        return new GraphEdge
        {
            FromId = fromId,
            ToId = toId,
            Relation = r.Type,
            Provenance = prov,
            Weight = r.Properties.TryGetValue("weight", out var wVal)
                             ? (float)wVal.As<double>()
                             : 1f,
            ObservedAt = observedAt,
            Properties = props,
        };
    }
}
