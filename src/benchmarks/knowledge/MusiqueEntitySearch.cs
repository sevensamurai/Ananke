using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Entities;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The library's <see cref="EntitySearch"/> over the pool's entity graph, against hybrid and the recorded followed-links
/// arm, on the spike's 40 and the sample's other 260. The graph is the pool's entities as <see cref="MusiqueEntities"/>
/// read them at a 2,000-token maximum, with its alias pass, both from its cache, each chunk holding its paragraph's
/// entities. Entity search starts from hybrid's top 20 (<see cref="Search"/>) and follows <see cref="Options"/>. Its
/// ranking at a cut-off <c>k</c> is two lanes: hybrid's first <c>k - m</c> results in hybrid's order, then the first
/// <c>m</c> passages followed, in the order followed, <c>m</c> a third of <c>k</c> (<see cref="Followed"/>) or fewer
/// when fewer were followed. The model's replies are cached under <c>cache/</c>, so a second run reads the same ranks
/// with no call. A probe of <see cref="ProbeQuestions"/> questions prices the run first.
/// </summary>
internal static class MusiqueEntitySearch
{
    /// <summary>Questions searched, and priced, before the rest.</summary>
    public const int ProbeQuestions = 5;

    /// <summary>This run's results file, beside the data's folder; the answers read the six from it.</summary>
    public const string ResultsFile = "results-musique-entity-search.json";

    /// <summary>The 2,000-token run of <see cref="MusiqueEntities"/>, whose cache holds the pool's entities.</summary>
    public const int WindowTokens = 2000;

    /// <summary>The arms, as the results name them.</summary>
    public static readonly string[] Arms = ["hybrid", "followed_links", "entity_search"];

    /// <summary>Cut-offs scored: the answers' six beside the retrieval cut-offs.</summary>
    public static readonly int[] Cuts = [5, 6, 10, 20];

    /// <summary>Hybrid as the spike searched it: top 20, one result per paragraph.</summary>
    public static readonly SearchOptions Search = new() { Mode = SearchMode.Hybrid, TopK = Musique.Cutoffs[^1], MaxPerSource = 1 };

    /// <summary>Three steps of two passages: the six followed that a top 20 takes.</summary>
    public static readonly EntitySearchOptions Options = new() { Steps = 3, PassagesPerStep = 2 };

    private const int Parallel = 8;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>How many of a cut-off's places go to passages followed: a third, as in the four and two of the six.</summary>
    internal static int Followed(int k) => k / 3;

    /// <summary>The first <paramref name="k"/> of the two lanes, by source id. Each paragraph is one chunk, so a passage
    /// followed is never one searched.</summary>
    internal static List<string> Laid(IReadOnlyList<string> searched, IReadOnlyList<string> followed, int k)
    {
        var m = Math.Min(Followed(k), followed.Count);
        return [.. searched.Take(k - m), .. followed.Take(m)];
    }

    /// <summary>A question's figures at each of <see cref="Cuts"/>: the share of its supporting paragraphs there, and whether every one is.</summary>
    internal sealed record Scored(string Id, string Group, bool Answerable, double[] Recall, bool[] All, int?[] Ranks);

    internal static Scored Score(Musique.Question question, string group, bool answerable, Func<int, IReadOnlyList<string>> top)
    {
        var supporting = question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).Distinct(StringComparer.Ordinal).ToList();
        var set = supporting.ToHashSet(StringComparer.Ordinal);
        var recall = Cuts.Select(k => Musique.Recall(top(k), set, k)).ToArray();
        var twenty = top(Musique.Cutoffs[^1]).ToList();
        return new Scored(question.Id, group, answerable, recall, [.. recall.Select(r => r == 1)],
            [.. supporting.Select(s => twenty.IndexOf(s) is var at and >= 0 ? (int?)(at + 1) : null)]);
    }

    /// <summary>The questions with every supporting paragraph at each cut-off, the mean recall there, and the answerable ones apart.</summary>
    internal static JsonObject Figures(IReadOnlyList<Scored> rows)
    {
        var figures = new JsonObject { ["questions"] = rows.Count, ["answerable"] = rows.Count(r => r.Answerable) };
        for (var i = 0; i < Cuts.Length; i++)
            figures[$"supporting_recall@{Cuts[i]}"] = rows.Count == 0 ? 0 : Math.Round(rows.Average(r => r.Recall[i]), 4);
        for (var i = 0; i < Cuts.Length; i++)
        {
            figures[$"all_supporting@{Cuts[i]}"] = rows.Count(r => r.All[i]);
            figures[$"all_supporting@{Cuts[i]}_answerable"] = rows.Count(r => r.All[i] && r.Answerable);
        }
        return figures;
    }

    /// <summary>The pool's entities from <see cref="MusiqueEntities"/>' cache, each chunk holding its paragraph's, the alias
    /// pass run from its cache; a pair its cache lacks is judged by a call that spends from <paramref name="limit"/>.</summary>
    internal static async Task<(EntityIndex Index, JsonObject Described)> EntitiesAsync(
        string directory, MusiqueSpike.Loaded loaded, SpendingLimit limit, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, $"entities-max{WindowTokens}"));
        if (!File.Exists(cacheFile))
            throw new FileNotFoundException($"{cacheFile} is missing: run musique <dir> entities first, or copy its cache");
        // Read from the cache only: a paragraph missing from it stops the run rather than being read here.
        var cached = MusiqueTags.ReadCache(cacheFile);
        var missing = loaded.Pool.Count(p => !cached.ContainsKey(p.Source));
        if (missing > 0)
            throw new InvalidDataException($"{cacheFile} lacks {missing} of the pool's paragraphs: run musique <dir> entities first");
        var chunks = await ((IListableKnowledgeStore)loaded.Index.Store).ListAsync(new KnowledgeFilter(), limit: loaded.Pool.Count + 1, ct: ct);
        if (chunks.Count != loaded.Pool.Count)
            throw new InvalidDataException($"{chunks.Count} chunks for {loaded.Pool.Count} paragraphs: the ranking takes each paragraph as one chunk");
        var chunkOf = chunks.ToDictionary(Retrieval.Source, c => c.Id, StringComparer.Ordinal);

        var graph = new InMemoryKnowledgeGraph();
        var index = new EntityIndex(graph);
        foreach (var paragraph in loaded.Pool)
        {
            var reply = cached[paragraph.Source]["reply"]!;
            var entities = reply["entities"].Deserialize<List<Entity>>(Json)!;
            var dropped = reply["dropped"].Deserialize<List<Entity>>(Json)!;
            await index.AddAsync(new TextEntities(chunkOf[paragraph.Source], entities, dropped), ct);
        }
        var (callsBefore, spentBefore) = (limit.Calls, limit.Spent);
        var judge = new MusiqueEntities.CachedReplies(role.Create(limit), Path.ChangeExtension(cacheFile, null) + "-aliases.jsonl", MusiqueEntities.JudgedEvery);
        var pass = await index.MergeAliasesAsync(judge, ct: ct);
        return (index, new JsonObject
        {
            ["cache"] = Path.GetFileName(cacheFile),
            ["chunks"] = chunks.Count,
            ["paragraphs"] = loaded.Pool.Count,
            ["alias_pass"] = new JsonObject
            {
                ["pairs_proposed"] = pass.Pairs,
                ["merged"] = pass.Same,
                ["judged_two"] = pass.Different,
                ["unjudged"] = pass.Unjudged,
                ["calls_made"] = limit.Calls - callsBefore,
                ["spent"] = Math.Round(limit.Spent - spentBefore, 4),
            },
        });
    }

    /// <summary>The ids of the sample's questions not answerable from their own paragraphs, from <c>supporting</c>'s results.</summary>
    internal static async Task<HashSet<string>> NotAnswerableAsync(string directory, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetDirectoryName(directory)!, "results-musique-supporting.json");
        if (!File.Exists(file))
            throw new FileNotFoundException($"{file} is missing: run musique <dir> supporting first");
        var ids = JsonNode.Parse(await File.ReadAllTextAsync(file, ct))!["all"]!["not_answerable_ids"]!.AsArray();
        return [.. ids.Select(n => (string)n!)];
    }

    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var spikeIds = Musique.SampleIds(Musique.SpikeSampleFile);
        var (followedSettings, _, settings) = await MusiqueSpike.ChosenAsync(directory, ct);
        var notAnswerable = await NotAnswerableAsync(directory, ct);
        var loaded = await MusiqueSpike.LoadAsync(directory, [.. spikeIds, .. MusiqueSpike.RestIds()], ct);
        await using var bench = loaded.Index;
        var role = ModelRole.Read(ModelRole.Answering);
        var cap = Qa.Limit(maxCost);
        // The alias pass spends from the run's cap too; the probe is priced without it.
        var (entityIndex, entities) = await EntitiesAsync(directory, loaded, cap, ct);
        var (aliasCalls, aliasSpent) = (cap.Calls, cap.Spent);
        var links = await MusiqueSpike.LinksAsync(loaded.Tags, followedSettings.CutOff, ct);

        var picks = new MusiqueEntities.CachedReplies(role.Create(cap),
            Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "entity-search")), (_, _) => true);
        var titles = loaded.Pool.ToDictionary(p => p.Source, p => p.Tags["title"], StringComparer.Ordinal);

        async Task<JsonObject> SearchOneAsync(IAgentModel _, int i)
        {
            var question = loaded.Questions[i];
            // The question's own spend, priced as the run's cap prices it, and its calls made, replies from the cache
            // aside; the run's cap is the model's.
            var limit = new SpendingLimit(maxCost: maxCost, fallbackRates: Qa.FallbackRates);
            var made = 0;
            var search = new EntitySearch(bench.Store, entityIndex, new CallsMade(picks, () => made++), Options);
            var clock = Stopwatch.StartNew();
            var found = await search.SearchAsync(question.Text, limit, Search, ct);
            clock.Stop();
            if (found.Stop == EntitySearchStop.LimitReached)
                throw new SpendingLimitExceededException($"the run's cap of ${maxCost} was reached");
            var supporting = question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).ToHashSet(StringComparer.Ordinal);
            JsonArray Passages(IEnumerable<KnowledgeChunk> chunks) => new([.. chunks.Select(c => (JsonNode)new JsonObject
            {
                ["source"] = Retrieval.Source(c),
                ["title"] = titles.GetValueOrDefault(Retrieval.Source(c)),
                ["supporting"] = supporting.Contains(Retrieval.Source(c)),
            })]);
            return new JsonObject
            {
                ["id"] = question.Id,
                ["searched"] = new JsonArray([.. found.Searched.Select(c => (JsonNode)Retrieval.Source(c))]),
                ["question_entities"] = new JsonArray([.. found.QuestionEntities.Select(n => (JsonNode)n)]),
                ["steps"] = new JsonArray([.. found.Steps.Select(s => (JsonNode)new JsonObject
                {
                    ["offered"] = new JsonArray([.. s.Offered.Select(n => (JsonNode)n)]),
                    ["picked"] = s.Picked,
                    ["added"] = Passages(s.Added),
                    ["refused"] = s.Refused,
                })]),
                ["stop"] = found.Stop.ToString(),
                ["calls"] = made,
                ["spent"] = limit.Spent,
                ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2),
            };
        }

        var order = Enumerable.Range(0, loaded.Questions.Count).ToList();
        var rows = new JsonObject?[order.Count];
        var probe = await Qa.AskAllAsync(order.Take(ProbeQuestions).ToList(), picks, Parallel, i => new JsonObject { ["id"] = loaded.Questions[i].Id }, SearchOneAsync, ct);
        probe.CopyTo(rows, 0);
        var probeSpent = cap.Spent - aliasSpent;
        var projected = Math.Round(aliasSpent + probeSpent / ProbeQuestions * order.Count, 4);
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"probe: {ProbeQuestions} questions, {cap.Calls - aliasCalls} calls, ${probeSpent:0.####}; projected for the {order.Count}: ${projected:0.####}, cap ${maxCost}"));
        string? stopped = probe.Any(r => r is null || r.ContainsKey("error") || r.ContainsKey("stopped"))
            ? "a probe question failed: no further call is made"
            : projected > maxCost ? string.Create(CultureInfo.InvariantCulture, $"projected ${projected} is above the cap of ${maxCost}: no full run") : null;
        if (stopped is null)
            (await Qa.AskAllAsync(order.Skip(ProbeQuestions).ToList(), picks, Parallel, i => new JsonObject { ["id"] = loaded.Questions[i].Id }, SearchOneAsync, ct))
                .CopyTo(rows, ProbeQuestions);

        var result = role.Describe();
        result["max_cost"] = maxCost;
        result["probe"] = new JsonObject { ["questions"] = ProbeQuestions, ["spent"] = Math.Round(probeSpent, 4), ["projected"] = projected };
        if (stopped is not null)
            result["stopped"] = stopped;
        result["settings"] = new JsonObject
        {
            ["entities"] = entities,
            ["search"] = "hybrid, top 20, one result per paragraph",
            ["steps"] = Options.Steps,
            ["passages_per_step"] = Options.PassagesPerStep,
            ["ranking"] = "at a cut-off k: hybrid's first k - m results, then the first m passages followed, in the order followed; m = k / 3 (rounded down), or the number followed when fewer",
            ["followed_links"] = settings["followed_links"]!.DeepClone(),
        };
        result["calls"] = cap.Calls;
        result["spent"] = Math.Round(cap.Spent, 4);
        result["capped_replies"] = cap.CappedReplies;
        result["unpriced_calls"] = cap.UnpricedCalls;
        var done = order.Where(i => rows[i] is { } r && !r.ContainsKey("error") && !r.ContainsKey("stopped")).ToList();
        result["searched"] = done.Count;
        result["failed"] = rows.Count(r => r is not null && r.ContainsKey("error"));
        result["not_searched"] = order.Count - done.Count;
        if (done.Count < order.Count)
        {
            result["rows"] = new JsonArray([.. rows.OfType<JsonObject>()]);
            return result;
        }

        // Each arm's ranking at a cut-off, by source id; hybrid and followed links are timed here, with no model call.
        var ranked = Arms.ToDictionary(a => a, _ => new List<Func<int, IReadOnlyList<string>>>(), StringComparer.Ordinal);
        var seconds = Arms.ToDictionary(a => a, _ => new List<double>(), StringComparer.Ordinal);
        var same = 0;
        for (var i = 0; i < loaded.Questions.Count; i++)
        {
            var clock = Stopwatch.StartNew();
            var hybrid = await bench.Store.SearchAsync(loaded.Questions[i].Text, Search, ct);
            var hybridSeconds = clock.Elapsed.TotalSeconds;
            var followed = await MusiqueSpike.FollowAsync(hybrid, links, followedSettings, ct);
            seconds["hybrid"].Add(hybridSeconds);
            seconds["followed_links"].Add(clock.Elapsed.TotalSeconds);
            seconds["entity_search"].Add((double)rows[i]!["seconds"]!);
            List<string> hybridSources = [.. loaded.Hybrid[i].Select(Retrieval.Source)];
            List<string> followedSources = [.. followed.Select(c => c.Source)];
            List<string> searched = [.. rows[i]!["searched"]!.AsArray().Select(n => (string)n!)];
            List<string> entityFollowed = [.. rows[i]!["steps"]!.AsArray().SelectMany(s => s!["added"]!.AsArray().Select(a => (string)a!["source"]!))];
            if (searched.SequenceEqual(hybridSources))
                same++;
            ranked["hybrid"].Add(k => hybridSources.Take(k).ToList());
            ranked["followed_links"].Add(k => followedSources.Take(k).ToList());
            ranked["entity_search"].Add(k => Laid(searched, entityFollowed, k));
            rows[i]!["six"] = new JsonArray([.. Laid(searched, entityFollowed, MusiqueSpike.AnswerTop).Select(s => (JsonNode)s)]);
            rows[i]!["twenty"] = new JsonArray([.. Laid(searched, entityFollowed, Musique.Cutoffs[^1]).Select(s => (JsonNode)s)]);
        }

        // The 40 in the spike's order, its first 30 failing; the 260 grouped by hybrid's top 20.
        string Group(int i) => i < MusiqueSpike.Failing ? "failing" : i < spikeIds.Count ? "passing"
            : Score(loaded.Questions[i], "", true, ranked["hybrid"][i]).All[^1] ? "passing" : "failing";
        var scored = Arms.ToDictionary(a => a, a => loaded.Questions.Select((q, i) => Score(q, Group(i), !notAnswerable.Contains(q.Id), ranked[a][i])).ToList(), StringComparer.Ordinal);
        JsonObject Part(Func<int, bool> which)
        {
            var arms = new JsonObject();
            foreach (var arm in Arms)
            {
                var part = scored[arm].Where((_, i) => which(i)).ToList();
                var figures = new JsonObject
                {
                    ["all"] = Figures(part),
                    ["failing"] = Figures([.. part.Where(r => r.Group == "failing")]),
                    ["passing"] = Figures([.. part.Where(r => r.Group == "passing")]),
                };
                var indices = Enumerable.Range(0, loaded.Questions.Count).Where(which).ToList();
                figures["per_question"] = new JsonObject
                {
                    ["model_calls"] = arm == "entity_search" ? Math.Round(indices.Average(i => (int)rows[i]!["calls"]!), 3) : 0,
                    ["cost"] = arm == "entity_search" ? Math.Round(indices.Average(i => (decimal)rows[i]!["spent"]!), 5) : 0,
                    ["seconds"] = Math.Round(indices.Average(i => seconds[arm][i]), 3),
                };
                arms[arm] = figures;
            }
            return arms;
        }
        result["searched_as_hybrid"] = same;
        result["spike_40"] = Part(i => i < spikeIds.Count);
        result["rest_260"] = Part(i => i >= spikeIds.Count);
        result["not_answerable"] = new JsonArray([.. notAnswerable.Order(StringComparer.Ordinal).Select(id => (JsonNode)id)]);
        result["questions"] = new JsonArray([.. loaded.Questions.Select((q, i) =>
        {
            var row = rows[i]!;
            row["number"] = i < spikeIds.Count ? i + 1 : null;
            row["set"] = i < spikeIds.Count ? "spike_40" : "rest_260";
            row["group"] = Group(i);
            row["question"] = q.Text;
            row["answer"] = q.Answer;
            row["answerable"] = !notAnswerable.Contains(q.Id);
            row["supporting_ranks"] = new JsonObject(Arms.Select(a => KeyValuePair.Create(a, (JsonNode?)new JsonArray([.. scored[a][i].Ranks.Select(r => r is { } at ? (JsonNode)at : null)]))));
            row["supporting"] = new JsonArray([.. q.Decomposition.Select(h => (JsonNode)new JsonObject
            {
                ["hop"] = h.Text,
                ["answer"] = h.Answer,
                ["title"] = q.Paragraphs.First(p => p.Idx == h.SupportIdx).Title,
            })]);
            return (JsonNode)row;
        })]);
        return result;
    }

    /// <summary>
    /// Answers on the 40, asked once per arm in one run, over hybrid's first six and over entity search's six as
    /// <see cref="ResultsFile"/> lays them out, as <see cref="MusiqueSpike.AskAsync"/> asks them. Besides the
    /// predictions and the gold for all 40, the same lines for the answerable questions only, so the script scores
    /// them apart.
    /// </summary>
    public static async Task<JsonObject> AnswersAsync(string directory, decimal maxCost, Func<string, string> predictions, string gold, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetDirectoryName(directory)!, ResultsFile);
        if (!File.Exists(file))
            throw new FileNotFoundException($"{file} is missing: run musique <dir> entity-search first");
        var searched = JsonNode.Parse(await File.ReadAllTextAsync(file, ct))!;
        if (searched["questions"] is not JsonArray)
            throw new InvalidDataException(
                $"{file} holds no full run ({searched["stopped"]?.ToString() ?? $"{searched["not_searched"]} questions not searched"}): run musique <dir> entity-search again");
        var six = searched["questions"]!.AsArray().ToDictionary(q => (string)q!["id"]!, q => q!["six"]!.AsArray().Select(s => (string)s!).ToList(), StringComparer.Ordinal);
        var notAnswerable = await NotAnswerableAsync(directory, ct);
        var loaded = await MusiqueSpike.LoadAsync(directory, Musique.SampleIds(Musique.SpikeSampleFile), ct);
        await using var index = loaded.Index;
        var result = await MusiqueSpike.AskAsync(loaded,
            [("hybrid", [.. loaded.Hybrid.Select(h => h.Select(Retrieval.Source).ToList())]), ("entity_search", [.. loaded.Questions.Select(q => six[q.Id])])],
            maxCost, predictions, gold, ct);
        bool IsAnswerable(string line) => !notAnswerable.Contains((string)JsonNode.Parse(line)!["id"]!);
        foreach (var arm in new[] { "hybrid", "entity_search" })
            await File.WriteAllLinesAsync(Answerable(predictions(arm)), (await File.ReadAllLinesAsync(predictions(arm), ct)).Where(IsAnswerable), ct);
        await File.WriteAllLinesAsync(Answerable(gold), (await File.ReadAllLinesAsync(gold, ct)).Where(IsAnswerable), ct);
        result["answerable"] = loaded.Questions.Count(q => !notAnswerable.Contains(q.Id));
        result["settings"] = searched["settings"]!.DeepClone();
        return result;
    }

    /// <summary>The path of a predictions or gold file's answerable lines.</summary>
    internal static string Answerable(string path) => Path.ChangeExtension(path, null) + "-answerable.jsonl";

    /// <summary>The cache, calling <paramref name="made"/> for each request it does not hold, so for each call made.</summary>
    private sealed class CallsMade(MusiqueEntities.CachedReplies cache, Action made) : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            if (!cache.Holds(request))
                made();
            return cache.GenerateAsync(request, ct);
        }
    }
}
