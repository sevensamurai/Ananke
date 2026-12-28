using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;

namespace Ananke.Orchestration.Knowledge.Entities;

/// <summary>
/// Passages' entities on an <see cref="IKnowledgeGraph"/>: each passage's entities kept as <c>mentions</c> edges from
/// <c>doc:{passage id}</c> to <c>entity:{name}</c>, the ids and relation <c>DocumentStructureBuilder</c> writes, and
/// looked up both ways. The alias pass (<see cref="MergeAliasesAsync"/>) records names of one thing (<c>City of
/// Nanjing</c>, <c>Nanjing</c>) as <c>same_as</c> edges, which every lookup follows.
/// </summary>
/// <remarks>
/// <para>
/// Only <see cref="IKnowledgeGraph"/>'s members are used, and nothing is deleted: a node the graph already holds is not
/// written again, and an edge is only ever added. What the alias pass and <see cref="IsReadAsync"/> read besides the entities is kept on nodes with
/// no edges, so no expansion reaches them: one per name key (<c>entity-key:{key}</c>, kind <c>entity_key</c>), listing
/// the names that hold it and those of them added since the last pass; one per pair judged
/// (<c>entity-pair:["{name}","{name}"]</c>, kind <c>entity_pair</c>, property <c>same</c>); one per passage read
/// (<c>entity-read:{passage id}</c>, kind <c>entity_read</c>); and
/// <c>entity-aliases:pending</c> (kind <c>entity_aliases</c>), listing the keys with names added since the last pass.
/// A write rewrites one key's list, or that list of keys when a key is first given a name since the last pass.
/// </para>
/// <para>
/// One instance takes the writes of a graph's entities in turn. Two instances adding to one graph at once can lose a
/// name from a list the alias pass reads (its edges are kept): such a name is not proposed in a pair.
/// </para>
/// </remarks>
/// <param name="graph">The graph the entities are kept on.</param>
/// <param name="timeProvider">Clock that stamps each edge's <see cref="GraphEdge.ObservedAt"/>. Defaults to <see cref="TimeProvider.System"/>.</param>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed class EntityIndex(IKnowledgeGraph graph, TimeProvider? timeProvider = null)
{
    private const string DocPrefix = "doc:";
    private const string EntityPrefix = "entity:";
    private const string KeyPrefix = "entity-key:";
    private const string PairPrefix = "entity-pair:";
    private const string ReadPrefix = "entity-read:";
    private const string PendingId = "entity-aliases:pending";
    private const string Mentions = "mentions";
    private const string SameAs = "same_as";
    private const string NamesProperty = "names";
    private const string PendingProperty = "pending";
    private const string KeysProperty = "keys";
    private const string SameProperty = "same";

    private const string JudgePrompt =
        """
        Each numbered line below is a pair of names found in documents. For each pair, say whether both names are of one
        and the same thing, one person, organisation, titled work, place or date written two ways: "City of Nanjing" and
        "Nanjing" are one city, "Kosova" and "Kosovo" one country. Two things that are related, or one a part of the
        other, are not one thing: "Nanjing University" and "Nanjing" are two, as are "April 1407" and "1407". Answer
        every pair, by its number.
        """;

    private readonly IKnowledgeGraph _graph = graph ?? throw new ArgumentNullException(nameof(graph));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _write = new(1, 1);

    /// <summary>
    /// Keeps the entities of one read passage: a <c>mentions</c> edge from the passage to each entity, by its name, and,
    /// unless its <see cref="TextEntities.Error"/> is set, the passage as read (<see cref="IsReadAsync"/>), with
    /// entities or none. Adding a passage again adds nothing.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="passage"/> is a text read on its own, with no passage id.</exception>
    public async Task AddAsync(TextEntities passage, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(passage);
        var docId = DocPrefix + (passage.PassageId
            ?? throw new ArgumentException("A text read on its own has no passage to keep its entities on.", nameof(passage)));
        var names = passage.Entities.Select(e => e.Name).Distinct(StringComparer.Ordinal).ToList();
        if (names.Count == 0)
        {
            if (passage.Error is null)
                await AddNodeAsync(ReadPrefix + passage.PassageId, "entity_read", ct).ConfigureAwait(false);
            return;
        }

        var observedAt = _timeProvider.GetUtcNow();
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await AddNodeAsync(docId, "document", ct).ConfigureAwait(false);
            var keys = new Dictionary<string, KeyNames>(StringComparer.Ordinal);
            var idle = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                await AddNodeAsync(EntityPrefix + name, "entity", ct).ConfigureAwait(false);
                await _graph.UpsertEdgeAsync(new GraphEdge
                {
                    FromId = docId,
                    ToId = EntityPrefix + name,
                    Relation = Mentions,
                    Provenance = EdgeProvenance.Extracted,
                    ObservedAt = observedAt,
                }, ct).ConfigureAwait(false);
                foreach (var key in Keys(name))
                {
                    if (!keys.TryGetValue(key, out var listed))
                    {
                        keys[key] = listed = await ReadKeyAsync(key, ct).ConfigureAwait(false);
                        if (listed.Pending.Count == 0)
                            idle.Add(key);
                    }
                    if (!listed.Names.Contains(name, StringComparer.Ordinal))
                        keys[key] = listed with { Names = [.. listed.Names, name], Pending = [.. listed.Pending, name], Changed = true };
                }
            }

            // The list of keys first, the keys after: a write that fails between them leaves the name unlisted, so
            // adding the passage again lists it and keeps it for the pass.
            var newlyPending = keys.Where(k => k.Value.Changed && idle.Contains(k.Key)).Select(k => k.Key).ToList();
            if (newlyPending.Count > 0)
            {
                var pending = await ReadListAsync(PendingId, KeysProperty, ct).ConfigureAwait(false);
                if (newlyPending.Except(pending, StringComparer.Ordinal).Any())
                    await WritePendingKeysAsync([.. pending.Union(newlyPending, StringComparer.Ordinal)], ct).ConfigureAwait(false);
            }
            foreach (var (key, listed) in keys)
                if (listed.Changed)
                    await WriteKeyAsync(key, listed, ct).ConfigureAwait(false);

            // Read last, so a write that fails before it leaves the passage to be read and added again.
            if (passage.Error is null)
                await AddNodeAsync(ReadPrefix + passage.PassageId, "entity_read", ct).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>
    /// Whether the passage <paramref name="passageId"/> was added as read (<see cref="AddAsync"/>), whether or not it
    /// holds an entity.
    /// </summary>
    public async Task<bool> IsReadAsync(string passageId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(passageId);
        return await _graph.GetNodeAsync(ReadPrefix + passageId, ct).ConfigureAwait(false) is not null;
    }

    /// <summary>
    /// The ids of the passages that hold the entity <paramref name="name"/>, or any name recorded as one with it,
    /// ordered by id (ordinal).
    /// </summary>
    public async Task<IReadOnlyList<string>> PassagesOfAsync(string name, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(name);
        var passages = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entityId in await NamesOfOneAsync(EntityPrefix + name, ct).ConfigureAwait(false))
            foreach (var edge in await _graph.NeighborsAsync(entityId, Mentions, ct).ConfigureAwait(false))
                if (edge.ToId == entityId && edge.FromId.StartsWith(DocPrefix, StringComparison.Ordinal))
                    passages.Add(edge.FromId[DocPrefix.Length..]);
        return [.. passages];
    }

    /// <summary>
    /// The entities the passage <paramref name="passageId"/> holds, ordered by name (ordinal), each with how many
    /// passages hold it, those of the names recorded as one with it included.
    /// </summary>
    public async Task<IReadOnlyList<MentionedEntity>> EntitiesOfAsync(string passageId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(passageId);
        var docId = DocPrefix + passageId;
        var names = (await _graph.NeighborsAsync(docId, Mentions, ct).ConfigureAwait(false))
            .Where(e => e.FromId == docId && e.ToId.StartsWith(EntityPrefix, StringComparison.Ordinal))
            .Select(e => e.ToId[EntityPrefix.Length..])
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);
        var entities = new List<MentionedEntity>();
        foreach (var name in names)
            entities.Add(new MentionedEntity(name, (await PassagesOfAsync(name, ct).ConfigureAwait(false)).Count));
        return entities;
    }

    /// <summary>
    /// The alias pass over the names added since the last one: each is paired with the names that may be one thing
    /// with it, among those sharing a key with it (the first four letters of a word of four letters or more that is not
    /// a number), compared ignoring case, accents and punctuation: the words of one are all words of the other
    /// (<c>Nanjing</c>, <c>City of Nanjing</c>), or they differ by at most one letter in four of the shorter
    /// (<c>Kosovo</c>, <c>Kosova</c>). Every pair not judged before is put to
    /// <paramref name="model"/>, <paramref name="pairsPerCall"/> pairs a call, and each judgment is recorded on the
    /// graph: a pair judged one thing as an <see cref="EdgeProvenance.Inferred"/> <c>same_as</c> edge, and either way as
    /// judged, so it is not asked again. A name whose pairs were not all judged (a reply that could not be read, or
    /// that left a pair out) stays for the next pass. An exception from the model itself is not caught.
    /// </summary>
    public async Task<AliasPassResult> MergeAliasesAsync(IAgentModel model, int pairsPerCall = 50, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(pairsPerCall, 1);

        var pendingKeys = await ReadListAsync(PendingId, KeysProperty, ct).ConfigureAwait(false);
        var keys = new Dictionary<string, KeyNames>(StringComparer.Ordinal);
        foreach (var key in pendingKeys)
            keys[key] = await ReadKeyAsync(key, ct).ConfigureAwait(false);
        var pending = keys.Values.SelectMany(k => k.Pending).Distinct(StringComparer.Ordinal).ToList();
        var pairs = new List<(string A, string B)>();
        var pairsOf = new Dictionary<string, List<(string A, string B)>>(StringComparer.Ordinal);
        var seen = new HashSet<(string, string)>();
        foreach (var name in pending)
        {
            var own = pairsOf[name] = [];
            foreach (var key in Keys(name))
            {
                if (!keys.TryGetValue(key, out var listed))
                    keys[key] = listed = await ReadKeyAsync(key, ct).ConfigureAwait(false);
                foreach (var other in listed.Names)
                {
                    if (!MayBeOne(name, other))
                        continue;
                    var pair = string.CompareOrdinal(name, other) < 0 ? (name, other) : (other, name);
                    if (own.Contains(pair))
                        continue;
                    if (seen.Contains(pair) || await _graph.GetNodeAsync(PairId(pair), ct).ConfigureAwait(false) is null)
                    {
                        own.Add(pair);
                        if (seen.Add(pair))
                            pairs.Add(pair);
                    }
                }
            }
        }

        var judged = new HashSet<(string, string)>();
        var (calls, same) = (0, 0);
        foreach (var call in pairs.Chunk(pairsPerCall))
        {
            calls++;
            foreach (var (k, isSame) in await JudgeAsync(model, call, ct).ConfigureAwait(false))
            {
                var pair = call[k];
                await RecordAsync(pair, isSame, ct).ConfigureAwait(false);
                judged.Add(pair);
                same += isSame ? 1 : 0;
            }
        }

        var done = pending.Where(n => pairsOf[n].All(judged.Contains)).ToHashSet(StringComparer.Ordinal);
        if (done.Count > 0)
        {
            await _write.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // The keys' names first, the list of keys after, so a key is never dropped from it while it has names.
                var cleared = new HashSet<string>(StringComparer.Ordinal);
                foreach (var key in pendingKeys)
                {
                    var listed = await ReadKeyAsync(key, ct).ConfigureAwait(false);
                    List<string> left = [.. listed.Pending.Where(n => !done.Contains(n))];
                    if (left.Count < listed.Pending.Count)
                        await WriteKeyAsync(key, listed with { Pending = left }, ct).ConfigureAwait(false);
                    if (left.Count == 0)
                        cleared.Add(key);
                }
                if (cleared.Count > 0)
                {
                    var now = await ReadListAsync(PendingId, KeysProperty, ct).ConfigureAwait(false);
                    await WritePendingKeysAsync([.. now.Where(k => !cleared.Contains(k))], ct).ConfigureAwait(false);
                }
            }
            finally
            {
                _write.Release();
            }
        }
        return new AliasPassResult(pending.Count, pairs.Count, calls, same, judged.Count - same, pairs.Count - judged.Count);
    }

    /// <summary>Whether two names may be one thing, as <see cref="MergeAliasesAsync"/> proposes them.</summary>
    private static bool MayBeOne(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.Ordinal))
            return false;
        var (wa, wb) = (Words(a), Words(b));
        if (wa.Count == 0 || wb.Count == 0)
            return false;
        if (wa.All(wb.Contains) || wb.All(wa.Contains))
            return true;
        var (sa, sb) = (string.Join(' ', wa), string.Join(' ', wb));
        return Distance(sa, sb, Math.Max(1, Math.Min(sa.Length, sb.Length) / 4)) is not null;
    }

    /// <summary>The keys a name is listed under for the alias pass; a name with none (<c>1407</c>, <c>UN</c>) is never paired.</summary>
    private static IEnumerable<string> Keys(string name) =>
        Words(name).Where(w => w.Length >= 4 && !w.All(char.IsDigit)).Select(w => w[..4]).Distinct(StringComparer.Ordinal);

    /// <summary>A name's words, lower-cased, without accents, split at anything that is not a letter or a digit.</summary>
    private static List<string> Words(string name)
    {
        var text = new StringBuilder(name.Length);
        foreach (var c in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            text.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return [.. text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)];
    }

    /// <summary>The edit distance between <paramref name="a"/> and <paramref name="b"/>, or null when above <paramref name="max"/>.</summary>
    private static int? Distance(string a, string b, int max)
    {
        if (Math.Abs(a.Length - b.Length) > max)
            return null;
        var previous = Enumerable.Range(0, b.Length + 1).ToArray();
        var current = new int[b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            var rowMin = i;
            for (var j = 1; j <= b.Length; j++)
            {
                current[j] = Math.Min(Math.Min(current[j - 1], previous[j]) + 1, previous[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                rowMin = Math.Min(rowMin, current[j]);
            }
            if (rowMin > max)
                return null;
            (previous, current) = (current, previous);
        }
        return previous[b.Length] <= max ? previous[b.Length] : null;
    }

    /// <summary>The ids of the entities recorded as one with <paramref name="entityId"/>, itself included.</summary>
    private async Task<IReadOnlyCollection<string>> NamesOfOneAsync(string entityId, CancellationToken ct)
    {
        var found = new HashSet<string>(StringComparer.Ordinal) { entityId };
        var frontier = new Queue<string>([entityId]);
        while (frontier.TryDequeue(out var id))
            foreach (var edge in await _graph.NeighborsAsync(id, SameAs, ct).ConfigureAwait(false))
            {
                var other = edge.FromId == id ? edge.ToId : edge.FromId;
                if (other.StartsWith(EntityPrefix, StringComparison.Ordinal) && found.Add(other))
                    frontier.Enqueue(other);
            }
        return found;
    }

    private async Task RecordAsync((string A, string B) pair, bool same, CancellationToken ct)
    {
        if (same)
            await _graph.UpsertEdgeAsync(new GraphEdge
            {
                FromId = EntityPrefix + pair.A,
                ToId = EntityPrefix + pair.B,
                Relation = SameAs,
                Provenance = EdgeProvenance.Inferred,
                ObservedAt = _timeProvider.GetUtcNow(),
            }, ct).ConfigureAwait(false);
        await _graph.UpsertNodeAsync(new GraphNode
        {
            Id = PairId(pair),
            Kind = "entity_pair",
            Properties = new Dictionary<string, string> { [SameProperty] = same ? "true" : "false" },
        }, ct).ConfigureAwait(false);
    }

    /// <summary>The judgments of a reply, by the index of the pair in <paramref name="call"/>; none when it cannot be read.</summary>
    private static async Task<IReadOnlyList<(int Pair, bool Same)>> JudgeAsync(IAgentModel model, (string A, string B)[] call, CancellationToken ct)
    {
        var lines = new StringBuilder();
        for (var k = 0; k < call.Length; k++)
            lines.Append(CultureInfo.InvariantCulture, $"{k + 1}. \"{call[k].A}\" and \"{call[k].B}\"\n");
        var response = await model.GenerateAsync(new AgentRequest
        {
            SystemPrompt = JudgePrompt,
            Messages = [AgentMessage.User(lines.ToString())],
            ResponseFormat = new AgentResponseFormat("pairs", JudgeSchema(call.Length)),
        }, ct).ConfigureAwait(false);
        try
        {
            var answers = (JsonNode.Parse(ModelEntityReader.JsonOf(response.Text ?? throw new JsonException("the reply is empty")))?["pairs"]
                ?? throw new JsonException("the reply has no pairs")).AsArray();
            var judged = new Dictionary<int, bool>();
            foreach (var item in answers)
            {
                var id = item?["pair"]?.ToString() ?? throw new JsonException("an answer has no pair");
                if (!int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > call.Length)
                    throw new JsonException($"an answer is for pair '{id}', which the call did not hold");
                judged.TryAdd(n - 1, item?["same"]?.GetValue<bool>() ?? throw new JsonException("an answer has no same"));
            }
            return [.. judged.Select(j => (j.Key, j.Value))];
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            return [];
        }
    }

    private static string JudgeSchema(int pairs) => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["pairs"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["pair"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray([.. Enumerable.Range(1, pairs).Select(n => (JsonNode?)n.ToString(CultureInfo.InvariantCulture))]),
                            ["description"] = "The number of the pair",
                        },
                        ["same"] = new JsonObject { ["type"] = "boolean", ["description"] = "Whether both names are of one thing" },
                    },
                    ["required"] = new JsonArray("pair", "same"),
                    ["additionalProperties"] = false,
                },
            },
        },
        ["required"] = new JsonArray("pairs"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    private static string PairId((string A, string B) pair) => PairPrefix + JsonSerializer.Serialize<string[]>([pair.A, pair.B]);

    /// <summary>Writes a node with no properties unless the graph already holds one with that id.</summary>
    private async Task AddNodeAsync(string id, string kind, CancellationToken ct)
    {
        if (await _graph.GetNodeAsync(id, ct).ConfigureAwait(false) is null)
            await _graph.UpsertNodeAsync(new GraphNode { Id = id, Kind = kind }, ct).ConfigureAwait(false);
    }

    private async Task<KeyNames> ReadKeyAsync(string key, CancellationToken ct)
    {
        var node = await _graph.GetNodeAsync(KeyPrefix + key, ct).ConfigureAwait(false);
        return new KeyNames(List(node, NamesProperty), List(node, PendingProperty));
    }

    private Task WriteKeyAsync(string key, KeyNames listed, CancellationToken ct) =>
        _graph.UpsertNodeAsync(new GraphNode
        {
            Id = KeyPrefix + key,
            Kind = "entity_key",
            Properties = new Dictionary<string, string>
            {
                [NamesProperty] = JsonSerializer.Serialize(listed.Names),
                [PendingProperty] = JsonSerializer.Serialize(listed.Pending),
            },
        }, ct);

    private async Task<IReadOnlyList<string>> ReadListAsync(string id, string property, CancellationToken ct) =>
        List(await _graph.GetNodeAsync(id, ct).ConfigureAwait(false), property);

    private Task WritePendingKeysAsync(IReadOnlyList<string> keys, CancellationToken ct) =>
        _graph.UpsertNodeAsync(new GraphNode
        {
            Id = PendingId,
            Kind = "entity_aliases",
            Properties = new Dictionary<string, string> { [KeysProperty] = JsonSerializer.Serialize(keys) },
        }, ct);

    private static IReadOnlyList<string> List(GraphNode? node, string property) =>
        node?.Properties.TryGetValue(property, out var list) == true ? JsonSerializer.Deserialize<string[]>(list) ?? [] : [];

    /// <summary>The names a key lists, those of them added since the last pass, and whether this write changed them.</summary>
    private sealed record KeyNames(IReadOnlyList<string> Names, IReadOnlyList<string> Pending, bool Changed = false);
}

/// <summary>An entity a passage holds, by its name, and how many passages hold it, its aliases' included.</summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record MentionedEntity(string Name, int Passages);

/// <summary>
/// What an alias pass did: the names it read as added since the last pass, the pairs of names it put to the model, in
/// how many calls, and how many of those were judged one thing, judged two, or left unjudged for the next pass.
/// </summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record AliasPassResult(int Names, int Pairs, int Calls, int Same, int Different, int Unjudged);
