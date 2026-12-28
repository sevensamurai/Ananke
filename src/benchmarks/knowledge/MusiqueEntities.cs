using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge.Entities;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Entities of MuSiQue's pooled paragraphs, read by the library's <see cref="ModelEntityReader"/> in windows of whole
/// paragraphs, each paragraph's title as its source, and kept on an <see cref="InMemoryKnowledgeGraph"/> through an
/// <see cref="EntityIndex"/>, whose alias pass then merges names of one thing. Each paragraph's entities are cached per
/// model and window size under <c>cache/</c>, and the alias pass's replies beside them, so a second run makes no call.
/// A probe of <see cref="ProbeWindows"/> windows prices the run first: when the projected spend for the paragraphs
/// still unread is above the cap, or no probe window could be read, no further call is made. The entities are checked
/// against the tags recorded in <see cref="MusiqueTags.TagsFile"/>: a recorded tag is found again when an entity of its
/// paragraph has its text as its quote or its name, case aside.
/// </summary>
internal static class MusiqueEntities
{
    /// <summary>Windows read, and priced, before the rest of the pool.</summary>
    public const int ProbeWindows = 5;

    /// <summary>Merged pairs drawn for reading by hand.</summary>
    public const int MergedSample = 30;

    private const int Parallel = 8;

    private const int Seed = 313;

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true };

    /// <summary>A pooled paragraph as the reader takes it: its title is its source.</summary>
    internal static EntityPassage Passage(BenchDocument paragraph) =>
        new(paragraph.Source, paragraph.Tags["title"], paragraph.Tags["title"], paragraph.Body);

    /// <summary>Windows of <paramref name="maxTokens"/> at most, filled from other sources up to half of it.</summary>
    internal static ModelEntityReaderOptions Options(int maxTokens) => new() { MaxTokens = maxTokens, MinTokens = maxTokens / 2 };

    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, int maxTokens, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var pool = Musique.Pool(Musique.Read(Path.Combine(directory, Musique.AnswerableFile), Musique.SampleIds(), answerable: true));
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, $"entities-max{maxTokens}"));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var limit = Qa.Limit(maxCost);
        var model = role.Create(limit);
        var options = Options(maxTokens);

        var result = role.Describe();
        result["max_cost"] = maxCost;
        result["max_tokens"] = options.MaxTokens;
        result["min_tokens"] = options.MinTokens;
        result["paragraphs"] = pool.Count;
        var cached = MusiqueTags.ReadCache(cacheFile);
        var read = await ReadAsync([.. pool.Select(Passage)], model, limit, maxCost, options, cacheFile, cached, result, ct);
        var passages = pool.Where(p => read.ContainsKey(p.Source)).Select(p => read[p.Source]).ToList();
        result["read"] = passages.Count;
        result["unread"] = pool.Count - passages.Count;
        Count(passages, result);
        result["spent_on_the_pool"] = Math.Round(cached.Values.Sum(o => (decimal?)o["cost"] ?? 0), 4);

        var recordedFile = Path.Combine(root, MusiqueTags.TagsFile);
        if (File.Exists(recordedFile))
            result["recorded_tags"] = FoundAgain(passages,
                JsonSerializer.Deserialize<Dictionary<string, List<MusiqueTags.Tag>>>(await File.ReadAllTextAsync(recordedFile, ct), Json)!);

        if (passages.Count == pool.Count)
        {
            var judge = new CachedReplies(model, Path.ChangeExtension(cacheFile, null) + "-aliases.jsonl", JudgedEvery);
            result["aliases"] = await AliasesOrWhyNotAsync(passages, judge, ct);
        }
        else
        {
            result["aliases"] = "not run: some paragraphs are unread";
        }
        result["calls"] = limit.Calls;
        result["spent"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        return result;
    }

    /// <summary>
    /// Every passage's entities, from the cache or read: the probe's windows, then the rest unless the probe prices
    /// them above <paramref name="maxCost"/> or read none. Each passage read is appended to the cache with its share of
    /// its window's cost; a passage that could not be read is not cached. Adds the windows, the probe's price, the
    /// failures and why the run stopped, if it did, to <paramref name="result"/>.
    /// </summary>
    internal static async Task<Dictionary<string, TextEntities>> ReadAsync(
        IReadOnlyList<EntityPassage> passages, IAgentModel model, SpendingLimit limit, decimal maxCost, ModelEntityReaderOptions options,
        string cacheFile, Dictionary<string, JsonObject> cached, JsonObject result, CancellationToken ct)
    {
        var todo = passages.Where(p => !cached.ContainsKey(p.Id)).ToList();
        var windows = ModelEntityReader.Windows(todo, options);
        result["cached"] = passages.Count - todo.Count;
        result["windows"] = windows.Count;
        string? stopped = null;
        var (failedWindows, unreadWindows, unreadPassages) = (0, 0, 0);
        if (windows.Count > 0)
        {
            var gate = new Lock();
            async Task ReadAllAsync(IReadOnlyList<IReadOnlyList<EntityPassage>> part)
            {
                var rows = await Qa.AskAllAsync(part, model, Parallel, w => new JsonObject { ["first"] = w[0].Id }, async (m, window) =>
                {
                    var counted = new CountedModel(m);
                    var entities = await new ModelEntityReader(counted, options).ReadPassagesAsync(window, ct);
                    var share = counted.Cost / window.Count;
                    lock (gate)
                        foreach (var read in entities.Where(e => e.Error is null))
                        {
                            var line = new JsonObject
                            {
                                ["source"] = read.PassageId,
                                ["cost"] = share,
                                ["reply"] = JsonSerializer.SerializeToNode(new { read.Entities, read.Dropped }, Json),
                            };
                            MusiqueTags.Append(cacheFile, line.ToJsonString());
                            cached[read.PassageId!] = line;
                        }
                    var unread = entities.Count(e => e.Error is not null);
                    return new JsonObject { ["unread"] = unread, ["none_read"] = unread == window.Count };
                }, ct);
                failedWindows += rows.Count(r => r is not null && r.ContainsKey("error"));
                unreadWindows += rows.Count(r => r is not null && (r.ContainsKey("error") || (bool?)r["none_read"] == true));
                unreadPassages += rows.Sum(r => (int?)r?["unread"] ?? 0);
                stopped ??= rows.Select(r => (string?)r?["stopped"]).FirstOrDefault(m => m is not null);
            }

            var probe = windows.Take(ProbeWindows).ToList();
            await ReadAllAsync(probe);
            var projected = limit.Calls == 0 ? 0 : Math.Round(limit.Spent / probe.Count * windows.Count, 4);
            result["probe_windows"] = probe.Count;
            result["probe_calls"] = limit.Calls;
            result["probe_spent"] = Math.Round(limit.Spent, 4);
            result["projected"] = projected;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"probe: {probe.Count} windows, {limit.Calls} calls, ${limit.Spent:0.####}; projected for the {windows.Count} windows: ${projected:0.####}, cap ${maxCost}"));
            if (stopped is null && unreadWindows == probe.Count)
                stopped = $"none of the probe's {probe.Count} windows could be read: no further call is made";
            else if (stopped is null && projected > maxCost)
                stopped = string.Create(CultureInfo.InvariantCulture, $"projected ${projected} is above the cap of ${maxCost}: no full run");
            else if (stopped is null && windows.Count > probe.Count)
                await ReadAllAsync([.. windows.Skip(probe.Count)]);
        }
        result["failed_windows"] = failedWindows;
        result["unreadable_paragraphs"] = unreadPassages;
        if (stopped is not null)
            result["stopped"] = stopped;

        var byId = new Dictionary<string, TextEntities>(StringComparer.Ordinal);
        foreach (var passage in passages)
            if (cached.TryGetValue(passage.Id, out var line))
            {
                var reply = line["reply"]!;
                byId[passage.Id] = new TextEntities(passage.Id,
                    reply["entities"].Deserialize<List<Entity>>(Json)!, reply["dropped"].Deserialize<List<Entity>>(Json)!);
            }
        return byId;
    }

    /// <summary>Entities kept and dropped by the quote check, by kind, and the paragraphs with none kept.</summary>
    internal static void Count(IReadOnlyList<TextEntities> passages, JsonObject result)
    {
        static JsonObject ByKind(IEnumerable<Entity> entities) =>
            new(entities.GroupBy(e => e.Kind).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count())));
        result["kept"] = passages.Sum(p => p.Entities.Count);
        result["dropped"] = passages.Sum(p => p.Dropped.Count);
        result["kept_by_kind"] = ByKind(passages.SelectMany(p => p.Entities));
        result["dropped_by_kind"] = ByKind(passages.SelectMany(p => p.Dropped));
        result["names_kept"] = passages.SelectMany(p => p.Entities).Select(e => e.Name).Distinct(StringComparer.Ordinal).Count();
        result["paragraphs_with_no_entity"] = passages.Count(p => p.Entities.Count == 0);
        result["dropped_entities"] = new JsonArray([.. passages.SelectMany(p => p.Dropped.Select(e => (JsonNode)new JsonObject
        {
            ["source"] = p.PassageId,
            ["name"] = e.Name,
            ["kind"] = e.Kind,
            ["quote"] = e.Quote,
        }))]);
    }

    /// <summary>
    /// The recorded tags of the paragraphs read found again among their entities, names and places (every kind but
    /// date) apart from dates, by kind, with those not found.
    /// </summary>
    internal static JsonObject FoundAgain(IReadOnlyList<TextEntities> passages, IReadOnlyDictionary<string, List<MusiqueTags.Tag>> recorded)
    {
        var (found, missed) = (new List<MusiqueTags.Tag>(), new List<(string Source, MusiqueTags.Tag Tag)>());
        foreach (var passage in passages)
        {
            if (!recorded.TryGetValue(passage.PassageId!, out var tags))
                continue;
            var texts = passage.Entities.SelectMany(e => new[] { e.Quote, e.Name }).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in tags.Distinct())
                if (texts.Contains(tag.Text))
                    found.Add(tag);
                else
                    missed.Add((passage.PassageId!, tag));
        }
        JsonObject Share(Func<MusiqueTags.Tag, bool> which)
        {
            var (f, all) = (found.Count(which), found.Count(which) + missed.Count(m => which(m.Tag)));
            return new JsonObject { ["recorded"] = all, ["found"] = f, ["share"] = all == 0 ? 0 : Math.Round((double)f / all, 4) };
        }
        var byKind = new JsonObject();
        foreach (var kind in MusiqueTags.Kinds)
            byKind[kind] = Share(t => t.Kind == kind);
        return new JsonObject
        {
            ["names_and_places"] = Share(t => t.Kind != "date"),
            ["dates"] = Share(t => t.Kind == "date"),
            ["by_kind"] = byKind,
            ["missing_tags"] = new JsonArray([.. missed.Where(m => m.Tag.Kind != "date").Select(m => (JsonNode)new JsonObject
            {
                ["source"] = m.Source,
                ["text"] = m.Tag.Text,
                ["kind"] = m.Tag.Kind,
            })]),
        };
    }

    /// <summary>
    /// Keeps every passage's entities on a new in-memory graph and runs the alias pass asking <paramref name="judge"/>:
    /// its counts, the merged pairs, a sample of them drawn with a fixed seed, and the merged pairs of Nanjing and
    /// Kosovo's names.
    /// </summary>
    internal static async Task<JsonObject> AliasesAsync(IReadOnlyList<TextEntities> passages, IAgentModel judge, CancellationToken ct)
    {
        var graph = new InMemoryKnowledgeGraph();
        var index = new EntityIndex(graph);
        foreach (var passage in passages)
            await index.AddAsync(passage, ct);
        var pass = await index.MergeAliasesAsync(judge, ct: ct);
        var merged = (await graph.ListNodesAsync(ct))
            .Where(n => n.Kind == "entity_pair" && n.Properties.GetValueOrDefault("same") == "true")
            .Select(n => JsonSerializer.Deserialize<string[]>(n.Id["entity-pair:".Length..])!)
            .OrderBy(p => p[0], StringComparer.Ordinal).ThenBy(p => p[1], StringComparer.Ordinal)
            .ToList();
        static JsonArray Pairs(IEnumerable<string[]> pairs) => new([.. pairs.Select(p => (JsonNode)new JsonArray(p[0], p[1]))]);
        bool Names(string[] pair, string part) => pair.Any(n => n.Contains(part, StringComparison.OrdinalIgnoreCase));
        var sample = merged.ToArray();
        new Random(Seed).Shuffle(sample);
        return new JsonObject
        {
            ["names"] = pass.Names,
            ["pairs_proposed"] = pass.Pairs,
            ["calls"] = pass.Calls,
            ["pairs_judged"] = pass.Same + pass.Different,
            ["merged"] = pass.Same,
            ["judged_two"] = pass.Different,
            ["unjudged"] = pass.Unjudged,
            ["nanjing"] = Pairs(merged.Where(p => Names(p, "Nanjing"))),
            ["kosovo"] = Pairs(merged.Where(p => Names(p, "Kosov"))),
            ["sample"] = Pairs(sample.Take(MergedSample)),
            ["merged_pairs"] = Pairs(merged),
        };
    }

    /// <summary>
    /// <see cref="AliasesAsync"/>, or why it stopped when the judge threw (a spent limit, a provider's error), so the
    /// run's other results are still written; a run again reads the replies already cached and asks only the rest.
    /// </summary>
    internal static async Task<JsonNode?> AliasesOrWhyNotAsync(IReadOnlyList<TextEntities> passages, IAgentModel judge, CancellationToken ct)
    {
        try
        {
            return await AliasesAsync(passages, judge, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return JsonValue.Create($"stopped: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Whether a judge's reply answers every pair its request numbers (the pair ids of its schema), each with a
    /// boolean: a reply the alias pass cannot read, or one that leaves a pair out, is not cached, so the pair is asked
    /// again on the next run.
    /// </summary>
    internal static bool JudgedEvery(AgentRequest request, string reply)
    {
        try
        {
            var ids = JsonNode.Parse(request.ResponseFormat?.JsonSchema ?? "")?["properties"]?["pairs"]?["items"]?["properties"]?["pair"]?["enum"]
                ?.AsArray().Select(n => n?.ToString()).ToHashSet(StringComparer.Ordinal);
            var (start, end) = (reply.IndexOf('{', StringComparison.Ordinal), reply.LastIndexOf('}'));
            if (ids is null || start < 0 || end <= start)
                return false;
            var answers = JsonNode.Parse(reply[start..(end + 1)])?["pairs"]?.AsArray();
            if (answers is null || answers.Any(a => a?["same"]?.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)))
                return false;
            return ids.SetEquals(answers.Select(a => a?["pair"]?.ToString()));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>The model, adding up the cost each reply reports.</summary>
    private sealed class CountedModel(IAgentModel inner) : IAgentModel
    {
        private decimal _cost;

        public decimal Cost => _cost;

        public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var response = await inner.GenerateAsync(request, ct);
            _cost += response.Usage?.Cost ?? 0;
            return response;
        }
    }

    /// <summary>
    /// The model, its replies that ended normally kept in a file by a hash of the request's prompt, messages and
    /// response format, and served from there again with no call; only the replies <paramref name="keep"/> accepts are
    /// kept. Calls may come several at once: the replies and the file are read and written under one lock.
    /// </summary>
    internal sealed class CachedReplies(IAgentModel inner, string file, Func<AgentRequest, string, bool> keep) : IAgentModel
    {
        private readonly Dictionary<string, JsonObject> _replies = MusiqueTags.ReadCache(file);
        private readonly Lock _gate = new();

        /// <summary>Whether a reply to <paramref name="request"/> is kept, so asking it makes no call.</summary>
        public bool Holds(AgentRequest request)
        {
            var key = Key(request);
            lock (_gate)
                return _replies.ContainsKey(key);
        }

        private static string Key(AgentRequest request) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
            {
                request.SystemPrompt,
                Messages = request.Messages.Select(m => new { Role = m.Role.ToString(), m.Content }),
                request.ResponseFormat,
            }))));

        public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var key = Key(request);
            JsonObject? hit;
            lock (_gate)
                _replies.TryGetValue(key, out hit);
            if (hit is not null)
                return new AgentResponse { Text = (string)hit["reply"]!, StopReason = AgentStopReason.EndTurn };
            var response = await inner.GenerateAsync(request, ct);
            if (response.StopReason == AgentStopReason.EndTurn && response.Text is { } text && keep(request, text))
            {
                var line = new JsonObject { ["source"] = key, ["cost"] = response.Usage?.Cost, ["reply"] = text };
                lock (_gate)
                {
                    MusiqueTags.Append(file, line.ToJsonString());
                    _replies[key] = line;
                }
            }
            return response;
        }
    }
}
