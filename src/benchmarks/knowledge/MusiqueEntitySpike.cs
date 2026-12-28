using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Entities;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// A search that follows entities, as the library's <see cref="EntitySearch"/> does, on the questions of
/// <see cref="SelectionFile"/> only, with three switches: <see cref="Switches.ByName"/> (entities by name, names whose
/// <see cref="NameKey"/> is one merged, no alias pass), <see cref="Switches.MayStop"/> (a step may answer that nothing
/// more is needed) and <see cref="Switches.FromPassage"/> (a picked entity's passages ranked by the question together
/// with the passage it was followed from). With every switch off a pick's message is <see cref="EntitySearch"/>'s, but its
/// schema lists the names offered, which <see cref="EntitySearch"/>'s does not. The cache holds a reply by its whole
/// request, schema included, so only picks recorded with the names listed are read from it; any other is asked of the
/// model. Each run of <see cref="Runs"/> is scored in two layouts, each beside
/// hybrid at the same length: <see cref="Replaced"/> and <see cref="Appended"/>. A probe of
/// <see cref="ProbeQuestions"/> questions prices every run first; a run whose projection is above what is left of the
/// cap is not run.
/// </summary>
internal static class MusiqueEntitySpike
{
    /// <summary>The selected questions, one JSON line each, beside the binary.</summary>
    public const string SelectionFile = "musique-entity-spike-selection.jsonl";

    /// <summary>Questions searched, and priced, in every run before the rest.</summary>
    public const int ProbeQuestions = 5;

    /// <summary>The answer a step with <see cref="Switches.MayStop"/> gives when nothing more is needed.</summary>
    public const string Enough = "(nothing more is needed)";

    /// <summary>The list's length in <see cref="Replaced"/>, and hybrid's in <see cref="Appended"/> before the passages followed.</summary>
    public const int Length = 20;

    private const int Parallel = 8;

    private const string PickPrompt =
        """
        A question is answered from passages of documents, found by a search. Some of what the question asks may be in
        passages not found yet. Below are the question, the passages found so far with the entities each names, and the
        entities whose passages can be added. Pick the one entity whose passages the question needs next: the thing the
        passages found lead to that the question still asks about, often one a passage found names as the answer to a
        part of the question. Give its name exactly as listed.
        """;

    private static readonly string StopPrompt = PickPrompt + $"""

        If the passages found already hold everything the question asks, answer "{Enough}" instead.
        """;

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static readonly string[] Months =
        ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"];

    /// <summary>A selected question: its group and the supporting ranks at 20 recorded for hybrid and entity search.</summary>
    internal sealed record Selected(string Id, string Group, int Hops, IReadOnlyList<int?> HybridRanks, IReadOnlyList<int?> EntityRanks);

    /// <summary>What a run changes from the library's search.</summary>
    internal sealed record Switches(bool ByName, bool MayStop, bool FromPassage)
    {
        /// <summary>The run's name in the results: <c>recorded</c> with every switch off.</summary>
        public string Name => !ByName && !MayStop && !FromPassage ? "recorded"
            : string.Join('+', new[] { (ByName, "by_name"), (MayStop, "may_stop"), (FromPassage, "from_passage") }.Where(s => s.Item1).Select(s => s.Item2));
    }

    /// <summary>The runs in the order run: the recorded search first, then the three switches together, then each alone.</summary>
    internal static readonly Switches[] Runs =
        [new(false, false, false), new(true, true, true), new(false, false, true), new(true, false, false), new(false, true, false)];

    /// <summary>The questions of <paramref name="file"/>, lines starting <c>#</c> left out.</summary>
    internal static List<Selected> Selection(string file)
    {
        var selected = new List<Selected>();
        foreach (var line in File.ReadLines(file))
        {
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var row = JsonNode.Parse(line)!;
            List<int?> Ranks(string arm) => [.. row["supporting_ranks"]![arm]!.AsArray().Select(n => (int?)n)];
            selected.Add(new Selected((string)row["id"]!, (string)row["group"]!, (int)row["hops"]!, Ranks("hybrid"), Ranks("entity_search")));
        }
        return selected;
    }

    /// <summary>
    /// A name's key: accents and case left out, punctuation a space (an apostrophe nothing), single letters in a row
    /// joined (<c>U.S.</c> as <c>US</c>), a leading <c>the</c> dropped, and a date written month first put day first
    /// (<c>June 25, 1950</c> as <c>25 June 1950</c>).
    /// </summary>
    internal static string NameKey(string name)
    {
        var text = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark || c is '\'' or '’')
                continue;
            text.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        // Each word with whether it is single letters joined.
        var words = new List<(string Text, bool Letters)>();
        foreach (var word in text.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var letter = word.Length == 1 && char.IsLetter(word[0]);
            if (letter && words.Count > 0 && words[^1].Letters)
                words[^1] = (words[^1].Text + word, true);
            else
                words.Add((word, letter));
        }
        var key = words.Select(w => w.Text).ToList();
        if (key.Count > 1 && key[0] == "the")
            key.RemoveAt(0);
        if (key.Count == 3 && Months.Contains(key[0]) && key[1].All(char.IsDigit) && key[2].All(char.IsDigit))
            key = [key[1], key[0], key[2]];
        return string.Join(' ', key);
    }

    /// <summary>The entities a search follows: the names of a passage's entities, the passages of a name, and the name a
    /// name read in the question is offered as.</summary>
    internal interface IEntities
    {
        Task<IReadOnlyList<string>> NamesOfAsync(string passageId, CancellationToken ct);

        Task<IReadOnlyList<string>> PassagesOfAsync(string name, CancellationToken ct);

        string NameOf(string read);
    }

    /// <summary>The library's <see cref="EntityIndex"/>, its alias pass run.</summary>
    internal sealed class Indexed(EntityIndex index) : IEntities
    {
        public async Task<IReadOnlyList<string>> NamesOfAsync(string passageId, CancellationToken ct) =>
            [.. (await index.EntitiesOfAsync(passageId, ct)).Select(e => e.Name)];

        public Task<IReadOnlyList<string>> PassagesOfAsync(string name, CancellationToken ct) => index.PassagesOfAsync(name, ct);

        public string NameOf(string read) => read;
    }

    /// <summary>
    /// Entities by name: names of one <see cref="NameKey"/> are one entity, offered under the name most passages write
    /// (the first by ordinal among equals). A passage's names are ordered by ordinal, its passages by id, as
    /// <see cref="EntityIndex"/> orders them.
    /// </summary>
    internal sealed class ByName : IEntities
    {
        private readonly Dictionary<string, string> _nameOfKey;
        private readonly Dictionary<string, List<string>> _passagesOfKey;
        private readonly Dictionary<string, IReadOnlyList<string>> _namesOf;

        public ByName(IEnumerable<(string PassageId, IEnumerable<string> Names)> passages)
        {
            var held = passages.Select(p => (p.PassageId, Names: p.Names.Distinct(StringComparer.Ordinal).ToList())).ToList();
            _nameOfKey = held.SelectMany(p => p.Names).GroupBy(NameKey, StringComparer.Ordinal).ToDictionary(g => g.Key,
                g => g.GroupBy(n => n, StringComparer.Ordinal).OrderByDescending(n => n.Count()).ThenBy(n => n.Key, StringComparer.Ordinal).First().Key,
                StringComparer.Ordinal);
            _passagesOfKey = held.SelectMany(p => p.Names.Select(n => (Key: NameKey(n), p.PassageId))).GroupBy(x => x.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Select(x => x.PassageId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(), StringComparer.Ordinal);
            _namesOf = held.ToDictionary(p => p.PassageId,
                p => (IReadOnlyList<string>)[.. p.Names.Select(n => _nameOfKey[NameKey(n)]).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
                StringComparer.Ordinal);
        }

        /// <summary>The entities: one per key.</summary>
        public int Count => _nameOfKey.Count;

        public Task<IReadOnlyList<string>> NamesOfAsync(string passageId, CancellationToken ct) =>
            Task.FromResult(_namesOf.GetValueOrDefault(passageId) ?? []);

        public Task<IReadOnlyList<string>> PassagesOfAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(_passagesOfKey.GetValueOrDefault(NameKey(name)) ?? []);

        public string NameOf(string read) => _nameOfKey.GetValueOrDefault(NameKey(read), read);
    }

    /// <summary>One step: how many entities were offered, the one picked (or <see cref="Enough"/>, or null for a reply
    /// that named none offered), the passages it added, and the passage it was followed from, with
    /// <see cref="Switches.FromPassage"/>.</summary>
    internal sealed record Step(int Offered, string? Picked, IReadOnlyList<KnowledgeChunk> Added, string? From);

    /// <summary>A search: the question's entities, its steps and why it ended.</summary>
    internal sealed record Searched(IReadOnlyList<string> QuestionEntities, IReadOnlyList<Step> Steps, string Stop)
    {
        /// <summary>The passages followed, in the order followed.</summary>
        public IReadOnlyList<KnowledgeChunk> Followed => [.. Steps.SelectMany(s => s.Added)];
    }

    /// <summary>
    /// <see cref="EntitySearch.SearchAsync"/>'s steps, from <paramref name="searched"/>, the store's results for the
    /// question, with <paramref name="switches"/>. With every switch off a pick's message is the same, but its schema
    /// lists the names offered.
    /// </summary>
    internal static async Task<Searched> SearchAsync(
        IKnowledgeStore store, IEntities entities, IAgentModel model, string question, IReadOnlyList<KnowledgeChunk> searched,
        SearchOptions search, EntitySearchOptions options, Switches switches, CancellationToken ct)
    {
        var found = new List<KnowledgeChunk>(searched);
        var foundIds = found.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var steps = new List<Step>();
        var read = await new ModelEntityReader(model).ReadTextAsync(question, ct);
        IReadOnlyList<string> asked = [.. read.Entities.Select(e => entities.NameOf(e.Name)).Distinct(StringComparer.Ordinal)];

        var entitiesOf = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var passagesOf = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var followed = new HashSet<string>(StringComparer.Ordinal);
        var outOfReach = new HashSet<string>(StringComparer.Ordinal);
        while (steps.Count < options.Steps)
        {
            foreach (var chunk in found)
                if (!entitiesOf.ContainsKey(chunk.Id))
                    entitiesOf[chunk.Id] = await entities.NamesOfAsync(chunk.Id, ct);
            var offered = new List<string>();
            foreach (var name in asked.Concat(found.SelectMany(c => entitiesOf[c.Id])))
            {
                if (followed.Contains(name) || offered.Contains(name, StringComparer.Ordinal))
                    continue;
                if (!passagesOf.TryGetValue(name, out var passages))
                    passagesOf[name] = passages = await entities.PassagesOfAsync(name, ct);
                if (passages.Any(p => !foundIds.Contains(p) && !outOfReach.Contains(p)))
                    offered.Add(name);
            }
            if (offered.Count == 0)
                return new Searched(asked, steps, "NothingToFollow");

            var response = await model.GenerateAsync(new AgentRequest
            {
                SystemPrompt = switches.MayStop ? StopPrompt : PickPrompt,
                Messages = [AgentMessage.User(Prompt(question, found, entitiesOf, offered))],
                ResponseFormat = new AgentResponseFormat("entity", Schema(switches.MayStop ? [.. offered, Enough] : offered)),
            }, ct);
            var picked = Picked(response.Text);
            if (switches.MayStop && picked == Enough)
            {
                steps.Add(new Step(offered.Count, Enough, [], null));
                return new Searched(asked, steps, "Enough");
            }
            if (picked is null || !offered.Contains(picked, StringComparer.Ordinal))
            {
                steps.Add(new Step(offered.Count, null, [], null));
                return new Searched(asked, steps, "Refused");
            }

            followed.Add(picked);
            IReadOnlyList<string> sought = [.. passagesOf[picked].Where(p => !foundIds.Contains(p) && !outOfReach.Contains(p))];
            var from = switches.FromPassage ? found.FirstOrDefault(c => entitiesOf[c.Id].Contains(picked, StringComparer.Ordinal)) : null;
            var added = await FollowAsync(store, from is null ? question : $"{question}\n\n{from.Text}", sought, search, options, ct);
            foreach (var chunk in added)
            {
                found.Add(chunk);
                foundIds.Add(chunk.Id);
            }
            if (added.Count < options.PassagesPerStep)
                outOfReach.UnionWith(sought.Where(p => !foundIds.Contains(p)));
            steps.Add(new Step(offered.Count, picked, added, from?.Id));
        }
        return new Searched(asked, steps, "StepsUsed");
    }

    /// <summary>The first passages of <paramref name="passages"/> by the store's search of <paramref name="query"/>
    /// among them, with no score threshold, as <see cref="EntitySearch"/> takes them for a hybrid search.</summary>
    private static async Task<IReadOnlyList<KnowledgeChunk>> FollowAsync(
        IKnowledgeStore store, string query, IReadOnlyList<string> passages, SearchOptions search, EntitySearchOptions options, CancellationToken ct)
    {
        if (passages.Count == 0)
            return [];
        var filter = new KnowledgeFilter();
        filter.AnyOf["id"] = passages;
        return await store.SearchAsync(query, search with
        {
            Filter = filter,
            TopK = options.PassagesPerStep,
            ScoreThreshold = float.MinValue,
            MaxPerSource = null,
            JoinPerSource = false,
        }, ct);
    }

    /// <summary>The pick's message, as <see cref="EntitySearch"/> writes it.</summary>
    internal static string Prompt(
        string question, IReadOnlyList<KnowledgeChunk> found, IReadOnlyDictionary<string, IReadOnlyList<string>> entitiesOf,
        IReadOnlyList<string> offered)
    {
        var text = new StringBuilder($"Question: {question}\n\nPassages found:\n");
        for (var i = 0; i < found.Count; i++)
        {
            var names = entitiesOf.GetValueOrDefault(found[i].Id) ?? [];
            text.Append(CultureInfo.InvariantCulture, $"\n[{i + 1}] {found[i].Text}\nEntities: {string.Join(", ", names)}\n");
        }
        text.Append("\nEntities whose passages can be added:\n");
        foreach (var name in offered)
            text.Append(CultureInfo.InvariantCulture, $"- {name}\n");
        return text.ToString();
    }

    /// <summary>The name a reply gives, or null when it can't be read.</summary>
    internal static string? Picked(string? reply)
    {
        if (reply is null)
            return null;
        var (start, end) = (reply.IndexOf('{', StringComparison.Ordinal), reply.LastIndexOf('}'));
        if (start < 0 || end <= start)
            return null;
        try
        {
            return JsonNode.Parse(reply[start..(end + 1)])?["entity"]?.GetValue<string>().Trim();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static string Schema(IReadOnlyList<string> offered) => new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["entity"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray([.. offered.Select(n => (JsonNode?)n)]),
                ["description"] = "The name of the entity whose passages the question needs next",
            },
        },
        ["required"] = new JsonArray("entity"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    /// <summary>Hybrid's first <paramref name="length"/> less one place for each passage followed, then those followed.</summary>
    internal static List<string> Replaced(IReadOnlyList<string> hybrid, IReadOnlyList<string> followed, int length = Length)
    {
        var m = Math.Min(followed.Count, length);
        return [.. hybrid.Take(length - m), .. followed.Take(m)];
    }

    /// <summary>Hybrid's first <paramref name="length"/>, then every passage followed.</summary>
    internal static List<string> Appended(IReadOnlyList<string> hybrid, IReadOnlyList<string> followed, int length = Length) =>
        [.. hybrid.Take(length), .. followed];

    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var selection = Selection(Path.Combine(AppContext.BaseDirectory, SelectionFile));
        var loaded = await MusiqueSpike.LoadAsync(directory, [.. selection.Select(s => s.Id)], ct);
        await using var bench = loaded.Index;
        var role = ModelRole.Read(ModelRole.Answering);
        var cap = Qa.Limit(maxCost);
        var (indexed, described) = await MusiqueEntitySearch.EntitiesAsync(directory, loaded, cap, ct);
        var byName = await ByNameAsync(directory, loaded, ct);
        var model = new MusiqueEntities.CachedReplies(role.Create(cap),
            Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "entity-search")), (_, _) => true);
        var search = MusiqueEntitySearch.Search;
        var options = MusiqueEntitySearch.Options;

        // Hybrid past 20, for the appended layout's comparison at its own length: the top 20 searched, then the others of
        // a longer search in its order. A longer search may order its first 20 otherwise: counted.
        var longest = Length + options.Steps * options.PassagesPerStep;
        var hybrid = new List<List<string>>();
        var hybridAsLoaded = 0;
        for (var i = 0; i < loaded.Questions.Count; i++)
        {
            List<string> twenty = [.. loaded.Hybrid[i].Select(Retrieval.Source)];
            List<string> more = [.. (await bench.Store.SearchAsync(loaded.Questions[i].Text, search with { TopK = longest }, ct)).Select(Retrieval.Source)];
            if (more.Take(Length).SequenceEqual(twenty))
                hybridAsLoaded++;
            hybrid.Add([.. twenty, .. more.Except(twenty, StringComparer.Ordinal)]);
        }

        var runs = new JsonObject();
        var rowsOf = Runs.ToDictionary(r => r, _ => new JsonObject?[loaded.Questions.Count]);
        async Task<JsonObject> SearchOneAsync(Switches switches, int i)
        {
            var question = loaded.Questions[i];
            var limit = new SpendingLimit(maxCost: maxCost, fallbackRates: Qa.FallbackRates);
            var made = 0;
            var counted = new CallsMade(model, () => Interlocked.Increment(ref made)).WithSpendingLimit(limit);
            var found = await SearchAsync(bench.Store, switches.ByName ? byName : new Indexed(indexed), counted, question.Text, loaded.Hybrid[i],
                search, options, switches, ct);
            var supporting = question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).ToHashSet(StringComparer.Ordinal);
            return new JsonObject
            {
                ["id"] = question.Id,
                ["question_entities"] = new JsonArray([.. found.QuestionEntities.Select(n => (JsonNode)n)]),
                ["steps"] = new JsonArray([.. found.Steps.Select(s => (JsonNode)new JsonObject
                {
                    ["offered"] = s.Offered,
                    ["picked"] = s.Picked,
                    ["from"] = s.From is null ? null : Retrieval.Source(loaded.Hybrid[i].Concat(found.Followed).First(c => c.Id == s.From)),
                    ["added"] = new JsonArray([.. s.Added.Select(c => (JsonNode)new JsonObject
                    {
                        ["source"] = Retrieval.Source(c),
                        ["supporting"] = supporting.Contains(Retrieval.Source(c)),
                    })]),
                })]),
                ["stop"] = found.Stop,
                ["calls"] = made,
                ["spent"] = limit.Spent,
            };
        }

        // The probe: questions spread over the selection, which is ordered by group, so it prices every group; each
        // run's spend apart. Rows are kept by question.
        var order = Enumerable.Range(0, loaded.Questions.Count).ToList();
        List<int> probe = [.. Enumerable.Range(0, ProbeQuestions).Select(k => k * order.Count / ProbeQuestions).Distinct()];
        List<int> rest = [.. order.Except(probe)];
        async Task AskAsync(Switches run, List<int> which)
        {
            var asked = await Qa.AskAllAsync(which, model, Parallel, i => new JsonObject { ["id"] = loaded.Questions[i].Id },
                (_, i) => SearchOneAsync(run, i), ct);
            for (var k = 0; k < which.Count; k++)
                rowsOf[run][which[k]] = asked[k];
        }
        var projected = new Dictionary<Switches, decimal>();
        foreach (var run in Runs)
        {
            var before = cap.Spent;
            await AskAsync(run, probe);
            projected[run] = Math.Round((cap.Spent - before) / probe.Count * rest.Count, 4);
            runs[run.Name] = new JsonObject { ["probe_spent"] = Math.Round(cap.Spent - before, 4), ["projected_for_the_rest"] = projected[run] };
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"probe {run.Name}: {probe.Count} questions, ${cap.Spent - before:0.####}; projected for the other {rest.Count}: ${projected[run]:0.####}"));
        }
        foreach (var run in Runs)
        {
            var entry = runs[run.Name]!.AsObject();
            string? stopped = probe.Select(i => rowsOf[run][i]).Any(r => r is null || r.ContainsKey("error") || r.ContainsKey("stopped"))
                ? "a probe question failed: not run"
                : cap.Spent + projected[run] > maxCost
                    ? string.Create(CultureInfo.InvariantCulture, $"projected ${projected[run]} is above the ${maxCost - cap.Spent:0.####} left of the cap: not run")
                    : null;
            if (stopped is null)
            {
                var before = cap.Spent;
                await AskAsync(run, rest);
                entry["spent_on_the_rest"] = Math.Round(cap.Spent - before, 4);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{run.Name}: ${cap.Spent - before:0.####} for the other {rest.Count}"));
            }
            else
            {
                entry["stopped"] = stopped;
                Console.WriteLine($"{run.Name}: {stopped}");
            }
        }

        var result = role.Describe();
        result["max_cost"] = maxCost;
        result["questions"] = loaded.Questions.Count;
        result["settings"] = new JsonObject
        {
            ["entities"] = described,
            ["by_name_entities"] = byName.Count,
            ["search"] = "hybrid, top 20, one result per paragraph",
            ["steps"] = options.Steps,
            ["passages_per_step"] = options.PassagesPerStep,
            ["longer_hybrid_same_top_20"] = hybridAsLoaded,
            ["layouts"] = new JsonObject
            {
                ["replaced"] = "hybrid's first 20 - m, then the m passages followed; beside hybrid's 20",
                ["appended"] = "hybrid's 20, then the m passages followed; beside hybrid's 20 and the next m of a search of 26",
            },
        };
        result["calls"] = cap.Calls;
        result["spent"] = Math.Round(cap.Spent, 4);
        result["capped_replies"] = cap.CappedReplies;
        result["unpriced_calls"] = cap.UnpricedCalls;

        var groups = selection.Select(s => s.Group).Distinct(StringComparer.Ordinal).ToList();
        foreach (var run in Runs)
        {
            var rows = rowsOf[run];
            var entry = runs[run.Name]!.AsObject();
            var done = order.Where(i => rows[i] is { } r && !r.ContainsKey("error") && !r.ContainsKey("stopped")).ToList();
            entry["searched"] = done.Count;
            entry["failed"] = rows.Count(r => r is not null && r.ContainsKey("error"));
            // A run cut by the cap is scored on the questions it searched.
            if (done.Count == 0)
            {
                entry["rows"] = new JsonArray([.. rows.OfType<JsonObject>().Select(r => r.DeepClone())]);
                continue;
            }
            var scored = done.ToDictionary(i => i, i => Scored(loaded.Questions[i], selection[i], hybrid[i], rows[i]!));
            entry["same_ranks_as_recorded"] = scored.Values.Count(s => s.SameAsRecorded);
            var byGroup = new JsonObject();
            foreach (var group in groups.Append("all"))
                byGroup[group] = Figures([.. done.Where(i => group == "all" || selection[i].Group == group)], scored, rows);
            entry["groups"] = byGroup;
            var lost = done.Where(i => selection[i].Group == "lost").ToList();
            entry["lost_still_lost"] = new JsonObject
            {
                ["questions"] = lost.Count,
                ["replaced"] = lost.Count(i => !scored[i].Replaced),
                ["appended"] = lost.Count(i => !scored[i].Appended),
            };
            foreach (var i in done)
            {
                rows[i]!["group"] = selection[i].Group;
                rows[i]!["supporting_ranks_replaced"] = new JsonArray([.. scored[i].Ranks.Select(r => r is { } at ? (JsonNode)at : null)]);
                rows[i]!["complete_replaced"] = scored[i].Replaced;
                rows[i]!["complete_appended"] = scored[i].Appended;
            }
            entry["rows"] = new JsonArray([.. rows.OfType<JsonObject>()]);
        }
        result["runs"] = runs;
        return result;
    }

    /// <summary>A question's figures in a run: complete in each layout and in hybrid at its length, its supporting ranks
    /// in the replaced layout and whether they are the recorded ones.</summary>
    private sealed record Score(bool Hybrid20, bool Replaced, bool HybridAppended, bool Appended, IReadOnlyList<int?> Ranks, bool SameAsRecorded);

    private static Score Scored(Musique.Question question, Selected selected, IReadOnlyList<string> hybrid, JsonObject row)
    {
        var supporting = question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).Distinct(StringComparer.Ordinal).ToList();
        List<string> followed = [.. row["steps"]!.AsArray().SelectMany(s => s!["added"]!.AsArray().Select(a => (string)a!["source"]!))];
        var replaced = Replaced(hybrid, followed);
        var appended = Appended(hybrid, followed);
        bool All(IReadOnlyList<string> list) => supporting.All(list.Contains);
        List<int?> ranks = [.. supporting.Select(s => replaced.IndexOf(s) is var at and >= 0 ? (int?)(at + 1) : null)];
        return new Score(All([.. hybrid.Take(Length)]), All(replaced), All([.. hybrid.Take(appended.Count)]), All(appended), ranks,
            ranks.SequenceEqual(selected.EntityRanks));
    }

    private static JsonObject Figures(IReadOnlyList<int> which, IReadOnlyDictionary<int, Score> scored, JsonObject?[] rows)
    {
        var steps = which.Select(i => rows[i]!["steps"]!.AsArray()).ToList();
        var added = steps.SelectMany(s => s.SelectMany(step => step!["added"]!.AsArray())).ToList();
        double Mean(Func<int, double> of) => which.Count == 0 ? 0 : Math.Round(which.Average(of), 3);
        return new JsonObject
        {
            ["questions"] = which.Count,
            ["replaced"] = which.Count(i => scored[i].Replaced),
            ["hybrid_20"] = which.Count(i => scored[i].Hybrid20),
            ["appended"] = which.Count(i => scored[i].Appended),
            ["hybrid_same_length"] = which.Count(i => scored[i].HybridAppended),
            ["steps"] = Mean(i => rows[i]!["steps"]!.AsArray().Count),
            ["followed_entities"] = Mean(i => rows[i]!["steps"]!.AsArray().Count(s => (string?)s!["picked"] is { } p && p != Enough)),
            ["stopped_by_enough"] = which.Count(i => (string)rows[i]!["stop"]! == "Enough"),
            ["passages_followed"] = added.Count,
            ["supporting_followed"] = added.Count(a => (bool)a!["supporting"]!),
            ["calls_made"] = Mean(i => (int)rows[i]!["calls"]!),
            ["spent"] = which.Count == 0 ? 0 : Math.Round(which.Average(i => (decimal)rows[i]!["spent"]!), 5),
        };
    }

    /// <summary>The pool's entities by name, from <see cref="MusiqueEntities"/>' 2,000-token cache, keyed by chunk id.</summary>
    private static async Task<ByName> ByNameAsync(string directory, MusiqueSpike.Loaded loaded, CancellationToken ct)
    {
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(Path.GetDirectoryName(directory)!, "cache",
            MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, $"entities-max{MusiqueEntitySearch.WindowTokens}"));
        var cached = MusiqueTags.ReadCache(cacheFile);
        var chunks = await ((IListableKnowledgeStore)loaded.Index.Store).ListAsync(new KnowledgeFilter(), limit: loaded.Pool.Count + 1, ct: ct);
        var chunkOf = chunks.ToDictionary(Retrieval.Source, c => c.Id, StringComparer.Ordinal);
        return new ByName(loaded.Pool.Select(p => (chunkOf[p.Source],
            cached[p.Source]["reply"]!["entities"].Deserialize<List<Entity>>(Json)!.Select(e => e.Name))));
    }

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
