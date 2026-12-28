using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Settles the things of a <see cref="NameStructure"/> one name at a time: code finds the candidates (the things under
/// one name node) and their evidence from their own bits; the model says which are one thing and, for those kept
/// apart, why in one line. Inside an article first (the things of one name and one article), then across articles.
/// A merged thing gains names, so a name is asked again only when the things under it changed, until none change.
/// No question is joined to another through a name the candidates share, and code merges nothing by spelling. Beside
/// each verdict, what code alone would have said of each pair (<see cref="CodeSays"/>) is recorded and never applied.
/// </summary>
internal static class NameSettling
{
    public const string Prompt = """
        You are shown the things noted under one name in encyclopedia articles, each with its id, its names, type, articles, what it is there, the words naming it, the years its facts give, a few of its facts, and the neighbours (the things its facts name) it shares with another candidate: a neighbour that is the same thing for both, or only a name both name.

        Say which are one and the same thing. Return every id once, in groups: the ids of one thing together, a thing on its own alone. For each group say in one line what it is and, when there is more than one group, why it is not the others. Things that only share a name are not one: a band and its album of the same name, a man and the firm named for him, a city and the state of the same name, two people of the same name. Judge from what each is, its facts and its neighbours, not from the name alone. What it is was noted from one article and can be vague or wrong where that article says little; a neighbour that is the same thing for two candidates weighs more than a name both name.
        """;

    private static readonly string Schema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["things"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["ids"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                        ["why"] = new JsonObject { ["type"] = "string" },
                    },
                    ["required"] = new JsonArray("ids", "why"),
                    ["additionalProperties"] = false,
                },
            },
        },
        ["required"] = new JsonArray("things"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    public const string Article = "article";

    public const string Across = "across";

    /// <summary>Rounds of one scope, at most: a round asks every name whose things changed since it was last asked.</summary>
    public const int MaxRounds = 6;

    /// <summary>What a candidate is shown with, at most: names, what it is, facts, shared neighbours, articles.</summary>
    public const int ShownNames = 8, ShownNotes = 3, ShownFacts = 3, ShownNeighbours = 8, ShownTitles = 6;

    private const int Parallel = 8;

    /// <summary>One name's question: its things in one article (<see cref="Article"/>) or across articles.</summary>
    internal sealed record Question(string Id, string Scope, int Round, string Key, string Name, string Title, IReadOnlyList<string> Things);

    /// <summary>A candidate's evidence as code finds it from its own bits: its types, the years its facts give, its
    /// neighbours (the things its bits hang from, itself aside) and their names, each by its name node.</summary>
    internal sealed record Evidence(string Id, IReadOnlyList<string> Types, (int From, int To)? Years, IReadOnlySet<string> NeighbourThings, IReadOnlyDictionary<string, string> Neighbours);

    /// <summary>A group of the model's reply: ids that are one thing, and its line.</summary>
    internal sealed record Placed(IReadOnlyList<string> Ids, string Why);

    /// <summary>Two candidates of a question: one thing by the model's verdict, and by code alone, with code's reason.</summary>
    internal sealed record Pair(string A, string B, bool Model, bool Code, string CodeSays);

    internal sealed record Verdict(Question Question, IReadOnlyList<string> Shown, IReadOnlyList<Placed> Things, IReadOnlyList<Pair> Pairs,
        int Unplaced, int ShownTokens, int? InputTokens, int? OutputTokens, decimal Cost, bool Made, string? Error)
    {
        /// <summary>Whether its first reply held no groups, so it was asked once more (<see cref="AskedAgain"/>).</summary>
        public bool Again { get; init; }

        /// <summary>The stop reason of a reply made and not kept in the cache, so asked again on the next run; null otherwise.</summary>
        public string? NotKept { get; init; }
    }

    /// <summary>
    /// The questions of a scope not asked yet with the things now under their name and the neighbours they share:
    /// inside an article, each name and article holding more than one thing; across, each name whose things are of
    /// more than one article. A name whose things and shared neighbours are those of a question already asked, under
    /// another name, is not asked again (counted in <paramref name="same"/>).
    /// </summary>
    internal static List<Question> Pending(NameStructure structure, string scope, int round, ISet<string> asked, ref int counter, ref int same)
    {
        var questions = new List<Question>();
        foreach (var key in structure.NameKeys)
        {
            var things = structure.Things(key);
            if (things.Count < 2)
                continue;
            var sets = scope == Article
                ? things.GroupBy(t => string.Join(" | ", structure.Thing(t).Titles)).Where(g => g.Count() > 1).Select(g => (Title: g.Key, Things: g.ToList())).ToList()
                : things.SelectMany(t => structure.Thing(t).Titles).Distinct(StringComparer.Ordinal).Count() > 1 ? [(Title: "", Things: things)] : [];
            foreach (var (title, set) in sets)
            {
                var shared = SharedThings([.. set.Select(t => Of(structure, t))]);
                if (asked.Add($"{scope}|{title}|{string.Join(' ', set)}|{string.Join(' ', shared)}"))
                    questions.Add(new Question($"q{++counter}", scope, round, key, Written(structure, key), title, set));
                else if (!asked.Contains($"{scope}|{key}|{title}|{string.Join(' ', set)}|{string.Join(' ', shared)}"))
                    same++;
                asked.Add($"{scope}|{key}|{title}|{string.Join(' ', set)}|{string.Join(' ', shared)}");
            }
        }
        return questions;
    }

    /// <summary>A name node's name as its first entry writes it.</summary>
    internal static string Written(NameStructure structure, string key) =>
        structure.EntriesNamed(key).Select(structure.Entry).SelectMany(e => e.Names.Append(e.Name)).First(n => NameStructure.NameKey(n) == key);

    /// <summary>A candidate's evidence: its own bits (those it is the who of, else those naming it) give its years; every
    /// bit hanging from it gives its neighbours, by name node, each with a name as written; the names of the other
    /// <paramref name="candidates"/> it reaches are not its neighbours' names.</summary>
    internal static Evidence Of(NameStructure structure, string thing, IReadOnlyCollection<string>? candidates = null)
    {
        var at = structure.Resolve(thing);
        var rows = structure.BitsOf(at).Where(b => b.Kind == Bit.Row).ToList();
        var own = rows.Where(b => structure.Resolve(b.WhoEntry) == at).ToList();
        var dated = own.Count > 0 ? own : rows;
        var things = structure.Neighbours(at);
        var neighbours = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in things.Where(n => candidates?.Contains(n) != true))
            foreach (var name in structure.Thing(n).Names)
                neighbours.TryAdd(NameStructure.NameKey(name), name);
        return new Evidence(at, structure.Thing(at).Types, NameStructure.Years(dated.SelectMany(b => b.Dates)), things.ToHashSet(StringComparer.Ordinal), neighbours);
    }

    /// <summary>The neighbours that are one thing for two or more candidates, the candidates themselves aside, in id order.</summary>
    internal static List<string> SharedThings(IReadOnlyList<Evidence> candidates)
    {
        var ids = candidates.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return [.. candidates.SelectMany(c => c.NeighbourThings).Where(n => !ids.Contains(n)).GroupBy(n => n, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).OrderBy(NameStructure.Order)];
    }

    /// <summary>What code alone says of two candidates of one name: one thing when they are of a type, share a neighbour
    /// (other than the name asked) and their years do not conflict (both dated, and the spans apart).</summary>
    internal static (bool Same, string Why) CodeSays(Evidence a, Evidence b, string key)
    {
        var type = a.Types.Intersect(b.Types, StringComparer.Ordinal).Any();
        var shared = a.Neighbours.Keys.Where(k => k != key && b.Neighbours.ContainsKey(k)).Order(StringComparer.Ordinal).ToList();
        var conflict = a.Years is { } x && b.Years is { } y && (x.To < y.From || y.To < x.From);
        var why = string.Join(", ", new[]
        {
            type ? "same type" : $"types {string.Join('/', a.Types)} and {string.Join('/', b.Types)}",
            shared.Count > 0 ? $"share {string.Join("; ", shared.Take(3))}" : "no shared neighbour",
            conflict ? $"years {Span(a.Years)} and {Span(b.Years)} apart" : "no date conflict",
        });
        return (type && shared.Count > 0 && !conflict, why);
    }

    private static string Span((int From, int To)? years) =>
        years is { } y ? y.From == y.To ? y.From.ToString(CultureInfo.InvariantCulture) : $"{y.From}-{y.To}" : "";

    /// <summary>A candidate as the question shows it, in one line.</summary>
    internal static string Line(NameStructure structure, Evidence evidence, IReadOnlyCollection<string> sharedThings, IReadOnlyCollection<string> sharedNames)
    {
        var thing = structure.Thing(evidence.Id);
        var own = structure.BitsOf(thing.Id).Where(b => b.Kind == Bit.Row && structure.Resolve(b.WhoEntry) == thing.Id).ToList();
        var facts = (own.Count > 0 ? own : structure.BitsOf(thing.Id).Where(b => b.Kind == Bit.Row).ToList()).Take(ShownFacts)
            .Select(b => b.Who + " " + Cut(b.What, 160) + (b.When.Length > 0 ? $" ({b.When})" : ""));
        var parts = new List<string>
        {
            thing.Id,
            $"{string.Join("; ", thing.Names.Take(ShownNames))} ({string.Join('/', thing.Types)})",
            string.Join("; ", thing.Titles.Take(ShownTitles)) + (thing.Titles.Count > ShownTitles ? $"; and {thing.Titles.Count - ShownTitles} more" : ""),
            string.Join("; ", thing.Notes.Take(ShownNotes).Select(n => Cut(n, 160))),
            thing.Entries[0].Quote.Length > 0 ? $"\"{Cut(thing.Entries[0].Quote, 120)}\"" : "",
            evidence.Years is null ? "" : $"years {Span(evidence.Years)}",
            $"facts: {string.Join(" / ", facts)}",
            sharedThings.Count > 0 ? $"shares the thing: {string.Join("; ", sharedThings.Take(ShownNeighbours))}" : "",
            sharedNames.Count > 0 ? $"shares a name: {string.Join("; ", sharedNames.Take(ShownNeighbours))}" : "",
        };
        return string.Join(" | ", parts.Where(p => p.Length > 0)).ReplaceLineEndings(" ");
    }

    private static string Cut(string text, int most) => text.Length <= most ? text : text[..most] + "...";

    /// <summary>A question's request and the evidence of its candidates.</summary>
    internal static (AgentRequest Request, List<string> Shown, Dictionary<string, Evidence> Evidence) Ask(NameStructure structure, Question question)
    {
        var evidence = question.Things.ToDictionary(t => t, t => Of(structure, t, question.Things), StringComparer.Ordinal);
        var sharedThings = SharedThings([.. evidence.Values]).ToHashSet(StringComparer.Ordinal);
        var namesOfShared = sharedThings.SelectMany(t => structure.Thing(t).Names).Select(NameStructure.NameKey).ToHashSet(StringComparer.Ordinal);
        var counts = evidence.Values.SelectMany(e => e.Neighbours.Keys.Where(k => k != question.Key)).GroupBy(k => k, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var shown = question.Things.Select(t => Line(structure, evidence[t],
            [.. evidence[t].NeighbourThings.Where(sharedThings.Contains).OrderBy(NameStructure.Order).Select(n => $"{structure.Thing(n).Entries[0].Name} ({n})")],
            [.. evidence[t].Neighbours.Where(n => n.Key != question.Key && counts[n.Key] > 1 && !namesOfShared.Contains(n.Key)).OrderBy(n => n.Key, StringComparer.Ordinal).Select(n => n.Value)])).ToList();
        var where = question.Scope == Article ? $"in the article {question.Title}" : "across articles";
        var request = new AgentRequest
        {
            SystemPrompt = Prompt,
            Messages = [AgentMessage.User($"Name: {question.Name} ({where})\nCandidates (id | names (type) | articles | what it is | words naming it | years | facts | neighbours shared):\n{string.Join('\n', shown)}")],
            ResponseFormat = new AgentResponseFormat("things", Schema),
        };
        return (request, shown, evidence);
    }

    /// <summary>What a question asked again adds to its message.</summary>
    public const string AskedAgain = """Reply with the JSON object itself, {"things": [{"ids": ["..."], "why": "..."}]}, not its schema.""";

    /// <summary>A reply with its cost and tokens, those of the call made or, from the cache, those it was paid with.</summary>
    private static async Task<JsonObject> AnswerAsync(IAgentModel m, MusiqueNotes.NoteCache model, AgentRequest request, CancellationToken ct)
    {
        var response = await m.GenerateAsync(request, ct);
        var made = response.Usage?.InputTokens > 0;
        var stored = made ? null : model.Stored(request);
        return new JsonObject
        {
            ["reply"] = response.Text,
            ["cost"] = response.Usage?.Cost ?? 0,
            ["made"] = made,
            ["input_tokens"] = made ? response.Usage!.InputTokens : (int?)stored?["input_tokens"],
            ["output_tokens"] = made ? response.Usage!.OutputTokens : (int?)stored?["output_tokens"],
            ["not_kept"] = made && model.Stored(request) is null ? response.StopReason.ToString() : null,
        };
    }

    /// <summary>A reply's groups among the shown ids, each id once (its first group); null when it holds none to read,
    /// a reply whose groups hold no shown id among them.</summary>
    internal static List<Placed>? Parse(string? reply, IReadOnlySet<string> shown)
    {
        var text = reply ?? "";
        var (start, end) = (text.IndexOf('{', StringComparison.Ordinal), text.LastIndexOf('}'));
        try
        {
            // A reply may write its answer inside the schema's own shape (properties, then things).
            var root = start >= 0 && end > start ? JsonNode.Parse(text[start..(end + 1)]) as JsonObject : null;
            if ((root?["things"] ?? root?["properties"]?["things"]) is not JsonArray things)
                return null;
            var placed = new HashSet<string>(StringComparer.Ordinal);
            List<Placed> groups =
            [
                .. things.OfType<JsonObject>().Select(t => t["properties"] as JsonObject ?? t).Select(t => new Placed(
                        [.. (t["ids"] as JsonArray ?? []).Select(x => x?.ToString().Trim() ?? "").Where(id => shown.Contains(id) && placed.Add(id))],
                        (t["why"] is JsonValue why && why.TryGetValue<string>(out var line) ? line : t["why"]?.ToJsonString() ?? "").ReplaceLineEndings(" ").Trim()))
                    .Where(p => p.Ids.Count > 0),
            ];
            return groups.Count > 0 ? groups : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Settles the structure: inside articles, round by round until no name changes or <see cref="MaxRounds"/>, then
    /// across. Each round's questions are asked together and their verdicts applied in question order: a group of two or
    /// more ids made one thing; when a reply keeps things apart, each group's line a reason bit of its thing. Before a
    /// round, the questions the cache does not hold are estimated; above <paramref name="left"/>, none is asked and the
    /// settling stops.
    /// </summary>
    public static async Task<JsonObject> SettleAsync(NameStructure structure, MusiqueNotes.NoteCache model, decimal left, List<Verdict> verdicts, CancellationToken ct)
    {
        var asked = new HashSet<string>(StringComparer.Ordinal);
        var (counter, same) = (0, 0);
        var rounds = new JsonArray();
        string? stopped = null;
        foreach (var scope in new[] { Article, Across })
        {
            for (var round = 1; stopped is null && round <= MaxRounds; round++)
            {
                var sameBefore = same;
                var questions = Pending(structure, scope, round, asked, ref counter, ref same);
                if (questions.Count == 0)
                    break;
                var asks = questions.Select(q => (Question: q, Ask: Ask(structure, q))).ToList();
                var estimate = asks.Where(a => !model.Holds(a.Ask.Request)).Sum(a => Frames.Estimate(a.Ask.Request, 60 + 20 * a.Question.Things.Count));
                if (estimate > left)
                {
                    stopped = $"{scope} round {round}: its {questions.Count} questions not yet cached are estimated at ${estimate:0.0000}, over the ${left:0.0000} left: none is asked";
                    break;
                }
                var replies = await Qa.AskAllAsync(asks, model, Parallel, a => new JsonObject { ["question"] = a.Question.Id }, async (m, a) =>
                {
                    var reply = await AnswerAsync(m, model, a.Ask.Request, ct);
                    // A reply that holds no groups (often the schema written back) is asked once more, as the object itself.
                    if (Parse((string?)reply["reply"], a.Question.Things.ToHashSet(StringComparer.Ordinal)) is not null)
                        return reply;
                    var again = await AnswerAsync(m, model, a.Ask.Request with
                    {
                        Messages = [AgentMessage.User(a.Ask.Request.Messages[0].Content + "\n\n" + AskedAgain)],
                    }, ct);
                    again["asked_again"] = true;
                    again["not_kept"] ??= reply["not_kept"]?.DeepClone();
                    again["cost"] = (decimal)again["cost"]! + (decimal)reply["cost"]!;
                    foreach (var field in new[] { "input_tokens", "output_tokens" })
                        again[field] = (int?)again[field] + (int?)reply[field];
                    again["made"] = (bool)again["made"]! || (bool)reply["made"]!;
                    return again;
                }, ct);
                var (merged, apart, notRead) = (0, 0, 0);
                for (var i = 0; i < asks.Count; i++)
                {
                    var (question, (request, shown, evidence)) = asks[i];
                    var reply = replies[i];
                    stopped ??= (string?)reply?["stopped"];
                    var placed = Parse((string?)reply?["reply"], question.Things.ToHashSet(StringComparer.Ordinal));
                    var unread = placed is null;
                    if (unread)
                        notRead++;
                    placed ??= [];
                    var unplaced = question.Things.Where(t => !placed.Any(p => p.Ids.Contains(t))).ToList();
                    var groupOf = placed.SelectMany((p, g) => p.Ids.Select(id => (id, g))).Concat(unplaced.Select((id, u) => (id, g: placed.Count + u)))
                        .ToDictionary(x => x.id, x => x.g, StringComparer.Ordinal);
                    // A reply not read gives no verdict, so no pair to set beside code's.
                    var pairs = new List<Pair>();
                    for (var a = 0; !unread && a < question.Things.Count; a++)
                        for (var b = a + 1; b < question.Things.Count; b++)
                        {
                            var (x, y) = (question.Things[a], question.Things[b]);
                            var code = CodeSays(evidence[x], evidence[y], question.Key);
                            pairs.Add(new Pair(x, y, groupOf[x] == groupOf[y], code.Same, code.Why));
                        }
                    if (placed.Count > 0)
                    {
                        foreach (var group in placed.Where(p => p.Ids.Count > 1))
                            for (var g = 1; g < group.Ids.Count; g++)
                                if (structure.Merge(group.Ids[0], group.Ids[g], scope))
                                    merged++;
                        if (placed.Count + unplaced.Count > 1)
                        {
                            apart++;
                            foreach (var group in placed.Where(p => p.Why.Length > 0))
                                structure.AddReason(group.Ids[0], question.Name, group.Why, question.Id);
                        }
                    }
                    verdicts.Add(new Verdict(question, shown, placed, pairs, unplaced.Count, ((request.Messages[0].Content?.Length ?? 0) + Prompt.Length) / 4,
                        (int?)reply?["input_tokens"], (int?)reply?["output_tokens"], (decimal?)reply?["cost"] ?? 0, (bool?)reply?["made"] ?? false,
                        (string?)reply?["error"] ?? (string?)reply?["stopped"]
                            ?? (unread ? $"reply not read: {Cut(((string?)reply?["reply"] ?? "").ReplaceLineEndings(" "), 200)}" : null))
                    { Again = (bool?)reply?["asked_again"] ?? false, NotKept = (string?)reply?["not_kept"] });
                }
                var these = verdicts.Where(v => v.Question.Scope == scope && v.Question.Round == round).ToList();
                left -= these.Where(v => v.Made).Sum(v => v.Cost);
                rounds.Add(new JsonObject
                {
                    ["scope"] = scope,
                    ["round"] = round,
                    ["questions"] = questions.Count,
                    ["candidates"] = questions.Sum(q => q.Things.Count),
                    ["names_not_asked_as_another_name_asked_the_same"] = same - sameBefore,
                    ["merged"] = merged,
                    ["kept_apart"] = apart,
                    ["replies_not_read"] = notRead,
                    ["errors"] = these.Count(v => v.Error is not null),
                    ["calls_made"] = these.Count(v => v.Made),
                    ["cost"] = these.Sum(v => v.Cost),
                });
            }
        }
        return new JsonObject { ["rounds"] = rounds, ["stopped"] = stopped };
    }
}
