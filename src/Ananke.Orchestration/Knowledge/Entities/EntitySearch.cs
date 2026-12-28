using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;

namespace Ananke.Orchestration.Knowledge.Entities;

/// <summary>
/// A search that follows entities: the store's search of the question, then, step by step, a model picks one of the
/// entities of the passages found and of the question, and the passages that hold it are added, ranked by the store's
/// search of the question among them.
/// </summary>
/// <remarks>
/// <para>
/// The passages are the store's chunks: the entity index's passage ids are the chunks' ids. The question is read into
/// entities by a <see cref="ModelEntityReader"/> over the model. Each step offers the entities, not followed yet, that
/// hold a passage not found yet and not known to be out of reach, deleted from the store or outside the caller's filter:
/// the question's first, then those of each passage in the order found, each once. Before the model is asked, the
/// passages not looked up yet are, by id, in one search of the store: up to 256, those of the entities with the fewest
/// passages first. One left for a later step counts as in reach. The model sees the question, the passages found with their
/// entities, and the entities offered, and names one. The reply's schema is the same at every step and lists no names, so
/// the name is checked against those offered (one that differs from a name offered only in capitals is taken as that
/// one). The passages the index holds for it, those already found left out, are searched with the question within the caller's filter, and up to
/// <see cref="EntitySearchOptions.PassagesPerStep"/> are added.
/// </para>
/// <para>
/// The store's results keep their order and none is dropped; followed passages come after them, in the order
/// followed. The search ends with what it has when the steps are used up, no entity is left to offer, the limit is
/// reached, or the model's reply names no entity offered. Every model call spends from the limit given to
/// <see cref="SearchAsync"/>; an exception from the model other than the limit's, or a cancellation, is not caught.
/// </para>
/// </remarks>
/// <param name="store">The store searched, holding the passages the index names.</param>
/// <param name="index">The passages' entities.</param>
/// <param name="model">The model that reads the question and picks the entity to follow.</param>
/// <param name="options">The steps and passages per step. Defaults to <see cref="EntitySearchOptions"/>'s.</param>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed class EntitySearch(IKnowledgeStore store, EntityIndex index, IAgentModel model, EntitySearchOptions? options = null)
{
    private const string PickPrompt =
        """
        A question is answered from passages of documents, found by a search. Some of what the question asks may be in
        passages not found yet. Below are the question, the passages found so far with the entities each names, and the
        entities whose passages can be added. Pick the one entity whose passages the question needs next: the thing the
        passages found lead to that the question still asks about, often one a passage found names as the answer to a
        part of the question. Only a name in the last list, the entities whose passages can be added, may be given, exactly
        as listed. An entity named under a passage but missing from that list has no passage left to add: its passages are
        all found already, or it was picked before.
        """;

    // The same at every step: a provider that compiles schemas delays the reply to one it has not seen.
    private const string PickSchema =
        """
        {"type":"object","properties":{"entity":{"type":"string","description":"The name of the entity whose passages the question needs next"}},"required":["entity"],"additionalProperties":false}
        """;

    // One search returns every passage looked up, with its text: more could pass a store's limit on a reply's size, or on
    // the rows an approximate index returns, and a passage missing from the reply is taken as out of reach.
    private const int LookedUpPerStep = 256;

    private readonly IKnowledgeStore _store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly EntityIndex _index = index ?? throw new ArgumentNullException(nameof(index));
    private readonly IAgentModel _model = model ?? throw new ArgumentNullException(nameof(model));
    private readonly EntitySearchOptions _options = Checked(options ?? new EntitySearchOptions());

    /// <summary>
    /// Searches the store with <paramref name="question"/>, then follows entities as the class describes, every model
    /// call spending from <paramref name="limit"/>.
    /// </summary>
    /// <param name="question">The question searched with.</param>
    /// <param name="limit">The limit every model call of this search spends from.</param>
    /// <param name="search">The store's search, used for the question and, within its filter, for each step.</param>
    /// <param name="ct">Cancels the search.</param>
    /// <exception cref="ArgumentException">
    /// <paramref name="search"/> joins a document's passages into one result (<see cref="SearchOptions.JoinPerSource"/>
    /// with <see cref="SearchOptions.MaxPerSource"/>): the entity index names passages one by one.
    /// </exception>
    public async Task<EntitySearchResult> SearchAsync(
        string question, SpendingLimit limit, SearchOptions? search = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);
        ArgumentNullException.ThrowIfNull(limit);
        search ??= new SearchOptions();
        if (search is { JoinPerSource: true, MaxPerSource: not null })
            throw new ArgumentException(
                "A result that joins a document's passages holds passages the entity index can't tell apart; search with JoinPerSource off.",
                nameof(search));

        var searched = await _store.SearchAsync(question, search, ct).ConfigureAwait(false);
        var found = new List<KnowledgeChunk>(searched);
        var foundIds = found.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var steps = new List<EntitySearchStep>();
        var limited = _model.WithSpendingLimit(limit);

        IReadOnlyList<string> asked;
        try
        {
            var read = await new ModelEntityReader(limited).ReadTextAsync(question, ct).ConfigureAwait(false);
            asked = [.. read.Entities.Select(e => e.Name).Distinct(StringComparer.Ordinal)];
        }
        catch (SpendingLimitExceededException)
        {
            return new EntitySearchResult(searched, [], steps, EntitySearchStop.LimitReached);
        }

        var entitiesOf = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var passagesOf = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var followed = new HashSet<string>(StringComparer.Ordinal);
        var lookedUp = new HashSet<string>(StringComparer.Ordinal);
        var outOfReach = new HashSet<string>(StringComparer.Ordinal);
        while (steps.Count < _options.Steps)
        {
            var candidates = new List<string>();
            foreach (var name in asked.Concat(await NamesOfAsync(found, entitiesOf, ct).ConfigureAwait(false)))
            {
                if (followed.Contains(name) || candidates.Contains(name, StringComparer.Ordinal))
                    continue;
                candidates.Add(name);
                if (!passagesOf.ContainsKey(name))
                    passagesOf[name] = await _index.PassagesOfAsync(name, ct).ConfigureAwait(false);
            }
            IReadOnlyList<string> unknown = [.. candidates.OrderBy(name => passagesOf[name].Count).SelectMany(name => passagesOf[name])
                .Where(p => !foundIds.Contains(p) && !lookedUp.Contains(p)).Distinct(StringComparer.Ordinal).Take(LookedUpPerStep)];
            var present = await SearchAmongAsync(question, unknown, unknown.Count, search, ct).ConfigureAwait(false);
            lookedUp.UnionWith(unknown);
            outOfReach.UnionWith(unknown.Except(present.Select(c => c.Id), StringComparer.Ordinal));
            var offered = candidates.FindAll(name => passagesOf[name].Any(p => !foundIds.Contains(p) && !outOfReach.Contains(p)));
            if (offered.Count == 0)
                return new EntitySearchResult(searched, asked, steps, EntitySearchStop.NothingToFollow);

            AgentResponse response;
            try
            {
                response = await limited.GenerateAsync(new AgentRequest
                {
                    SystemPrompt = PickPrompt,
                    Messages = [AgentMessage.User(Prompt(question, found, entitiesOf, offered))],
                    ResponseFormat = new AgentResponseFormat("entity", PickSchema),
                }, ct).ConfigureAwait(false);
            }
            catch (SpendingLimitExceededException)
            {
                return new EntitySearchResult(searched, asked, steps, EntitySearchStop.LimitReached);
            }

            var picked = OfferedName(Picked(response.Text), offered);
            if (picked is null)
            {
                steps.Add(new EntitySearchStep(offered, null, [], response.Text ?? ""));
                return new EntitySearchResult(searched, asked, steps, EntitySearchStop.Refused);
            }

            followed.Add(picked);
            IReadOnlyList<string> sought = [.. passagesOf[picked].Where(p => !foundIds.Contains(p) && !outOfReach.Contains(p))];
            var added = await SearchAmongAsync(question, sought, _options.PassagesPerStep, search, ct).ConfigureAwait(false);
            foreach (var chunk in added)
            {
                found.Add(chunk);
                foundIds.Add(chunk.Id);
            }
            // Fewer than a step's passages back: those sought and not returned are deleted or outside the caller's filter.
            if (added.Count < _options.PassagesPerStep)
                outOfReach.UnionWith(sought.Where(p => !foundIds.Contains(p)));
            steps.Add(new EntitySearchStep(offered, picked, added));
        }
        return new EntitySearchResult(searched, asked, steps, EntitySearchStop.StepsUsed);
    }

    /// <summary>The names of the entities of <paramref name="found"/>, passage by passage in the order found.</summary>
    private async Task<IEnumerable<string>> NamesOfAsync(
        List<KnowledgeChunk> found, Dictionary<string, IReadOnlyList<string>> entitiesOf, CancellationToken ct)
    {
        foreach (var chunk in found)
            if (!entitiesOf.ContainsKey(chunk.Id))
                entitiesOf[chunk.Id] = [.. (await _index.EntitiesOfAsync(chunk.Id, ct).ConfigureAwait(false)).Select(e => e.Name)];
        return found.SelectMany(c => entitiesOf[c.Id]);
    }

    /// <summary>
    /// The first <paramref name="count"/> of <paramref name="passages"/> by the store's search of the question among
    /// them, within the caller's filter, with no score threshold: a passage unlike the question is still the entity's. A
    /// keyword search leaves out a passage with no term of the question, so one in <see cref="SearchMode.Sparse"/>, or
    /// hybrid with no dense ranking, is made dense, unless the store can't search dense.
    /// </summary>
    private async Task<IReadOnlyList<KnowledgeChunk>> SearchAmongAsync(
        string question, IReadOnlyList<string> passages, int count, SearchOptions search, CancellationToken ct)
    {
        if (passages.Count == 0)
            return [];
        var filter = search.Filter?.Copy() ?? new KnowledgeFilter();
        filter.AnyOf["id"] = filter.AnyOf.TryGetValue("id", out var allowed)
            ? [.. passages.Where(p => allowed.Contains(p, StringComparer.Ordinal))]
            : passages;
        var among = search with
        {
            Filter = filter,
            TopK = count,
            ScoreThreshold = float.MinValue,
            MaxPerSource = null,
            JoinPerSource = false,
        };
        if (search is not ({ Mode: SearchMode.Sparse } or { Mode: SearchMode.Hybrid, DenseWeight: 0 }))
            return await _store.SearchAsync(question, among, ct).ConfigureAwait(false);
        try
        {
            return await _store.SearchAsync(question, among with { Mode = SearchMode.Dense }, ct).ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return await _store.SearchAsync(question, among, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The model's message: the question, each passage found with its entities, and the entities offered.</summary>
    internal static string Prompt(
        string question, IReadOnlyList<KnowledgeChunk> found, IReadOnlyDictionary<string, IReadOnlyList<string>> entitiesOf,
        IReadOnlyList<string> offered)
    {
        var text = new StringBuilder($"Question: {question}\n\nPassages found:\n");
        for (var i = 0; i < found.Count; i++)
        {
            var entities = entitiesOf.GetValueOrDefault(found[i].Id) ?? [];
            text.Append(CultureInfo.InvariantCulture, $"\n[{i + 1}] {found[i].Text}\nEntities: {string.Join(", ", entities)}\n");
        }
        text.Append("\nEntities whose passages can be added:\n");
        foreach (var name in offered)
            text.Append(CultureInfo.InvariantCulture, $"- {name}\n");
        return text.ToString();
    }

    /// <summary>The name a reply gives, or null when it can't be read.</summary>
    private static string? Picked(string? reply)
    {
        if (reply is null)
            return null;
        try
        {
            return JsonNode.Parse(JsonReply.Extract(reply))?["entity"]?.GetValue<string>().Trim();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The name offered that <paramref name="picked"/> is: the same name, else the only one that differs from it just in
    /// capitals, which a provider's structured output may change; null when there is none, or more than one.
    /// </summary>
    private static string? OfferedName(string? picked, List<string> offered)
    {
        if (picked is null || offered.Contains(picked, StringComparer.Ordinal))
            return picked;
        var alike = offered.FindAll(n => string.Equals(n, picked, StringComparison.OrdinalIgnoreCase));
        return alike.Count == 1 ? alike[0] : null;
    }

    private static EntitySearchOptions Checked(EntitySearchOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(options.Steps, 1, nameof(options));
        ArgumentOutOfRangeException.ThrowIfLessThan(options.PassagesPerStep, 1, nameof(options));
        return options;
    }
}

/// <summary>How far an <see cref="EntitySearch"/> follows entities.</summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record EntitySearchOptions
{
    /// <summary>At most this many entities are picked and followed, one model call each; at least 1. Default <c>3</c>.</summary>
    public int Steps { get; init; } = 3;

    /// <summary>At most this many of a followed entity's passages are added. Default <c>6</c>.</summary>
    public int PassagesPerStep { get; init; } = 6;
}

/// <summary>
/// What an <see cref="EntitySearch"/> found: the store's results, the question's entities, each step, and why it
/// ended.
/// </summary>
/// <param name="Searched">The store's results for the question, in its order.</param>
/// <param name="QuestionEntities">The names of the question's entities, as read.</param>
/// <param name="Steps">Each step, in order.</param>
/// <param name="Stop">Why the search ended.</param>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record EntitySearchResult(
    IReadOnlyList<KnowledgeChunk> Searched,
    IReadOnlyList<string> QuestionEntities,
    IReadOnlyList<EntitySearchStep> Steps,
    EntitySearchStop Stop)
{
    /// <summary>Every passage found: the store's results, then each step's, in the order followed.</summary>
    public IReadOnlyList<KnowledgeChunk> Chunks => [.. Searched, .. Steps.SelectMany(s => s.Added)];
}

/// <summary>
/// One step of an <see cref="EntitySearch"/>: the names of the entities offered, the one picked and the passages it
/// added; for a reply that named no entity offered, <see cref="Picked"/> is <see langword="null"/> and
/// <see cref="Refused"/> holds the reply.
/// </summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public sealed record EntitySearchStep(IReadOnlyList<string> Offered, string? Picked, IReadOnlyList<KnowledgeChunk> Added, string? Refused = null);

/// <summary>Why an <see cref="EntitySearch"/> ended.</summary>
[Experimental(ExperimentalApis.KnowledgeBase, Message = ExperimentalApis.KnowledgeBaseMessage, UrlFormat = ExperimentalApis.UrlFormat)]
public enum EntitySearchStop
{
    /// <summary>Every step was taken.</summary>
    StepsUsed,

    /// <summary>No entity was left that holds a passage not found yet in the store within the caller's filter, as far as the look-ups and steps showed.</summary>
    NothingToFollow,

    /// <summary>The spending limit was reached, so no further model call was made.</summary>
    LimitReached,

    /// <summary>The model's reply named no entity offered.</summary>
    Refused,
}
