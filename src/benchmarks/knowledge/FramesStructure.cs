using System.Globalization;
using System.Text.Json.Nodes;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The notepad of FRAMES' twelve questions as a <see cref="NameStructure"/>: the reading's entries and rows as read,
/// replayed from the notes stage's cache with no call, built into the structure by code, then settled by
/// <see cref="NameSettling"/> one name at a time. The walks of <see cref="WalksFile"/>, written by hand from each
/// question's facts, are checked step by step on the structure as read, with the notes stage's own merges (replayed from
/// the same cache) and after settling. <c>probe</c> settles question 49's two articles alone, to price the rest. The
/// structure is written to a folder as text. Replies are cached in their own file (<c>frames-structure</c>), whose
/// total is the spend: no call is made past <see cref="Cap"/> of it.
/// </summary>
internal static class FramesStructure
{
    public const decimal Cap = 1.50m;

    /// <summary>Each question's walks, written by hand from its facts before the settling was run.</summary>
    public const string WalksFile = "frames-walks.txt";

    public const int VerdictSample = 50;

    private const int Seed = 331;

    /// <summary>The names the results follow: things of one name that are one, and those that are not.</summary>
    public static readonly string[] Cases =
    [
        "Anthem Lights", "Alfred A. Knopf", "Knopf", "New York", "Skeeter Newsome", "Alan Powell", "Bartlett Independent School District", "Bridgeton",
        "Calton", "Dalmarnock", "\"Weird Al\" Yankovic", "Weird Al", "Tiffany", "Sophora microphylla", "kowhai", "Glasgow Green", "New Zealand",
        "Dr. Phillips High School", "DJ Khaled", "Columbia University",
    ];

    internal sealed record WalkStep(string Kind, string Article, string Text)
    {
        public override string ToString() => Kind == "bit" ? $"bit: {Article} | {Text}" : $"{Kind}: {Text}";
    }

    internal sealed record Walk(int Question, string Start, IReadOnlyList<WalkStep> Steps);

    /// <summary>A walk checked: the step it stops at (0 its start, null when every step holds) and a line per step.</summary>
    internal sealed record Walked(Walk Walk, int? StoppedAt, IReadOnlyList<string> Trace);

    /// <summary>Blocks of a <c>question</c> line, then walks: a <c>walk</c> line naming where it starts, then its steps,
    /// <c>bit: &lt;article&gt; | &lt;words&gt;</c>, <c>to: &lt;name&gt;</c> or <c>name: &lt;name&gt;</c>.</summary>
    internal static List<Walk> ReadWalks(string text)
    {
        var walks = new List<Walk>();
        foreach (var block in text.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var lines = block.Split('\n').Select(l => l.Split(": ", 2)).ToList();
            var question = lines[0] is ["question", var n] ? int.Parse(n, CultureInfo.InvariantCulture) : throw new InvalidDataException($"{WalksFile}: a block without its question first");
            foreach (var line in lines.Skip(1))
                switch (line)
                {
                    case ["walk", var start]:
                        walks.Add(new Walk(question, start, []));
                        break;
                    case ["bit", var step] when walks.Count > 0 && step.Split(" | ", 2) is [var article, var words]:
                        walks[^1] = walks[^1] with { Steps = [.. walks[^1].Steps, new WalkStep("bit", article, words)] };
                        break;
                    case [var kind and ("to" or "name"), var name] when walks.Count > 0:
                        walks[^1] = walks[^1] with { Steps = [.. walks[^1].Steps, new WalkStep(kind, "", name)] };
                        break;
                    default:
                        throw new InvalidDataException($"{WalksFile}: question {question}: a line that is no step: {string.Join(": ", line)}");
                }
        }
        return walks;
    }

    /// <summary>
    /// A walk on the structure: it starts at the things under its name; <c>bit</c> keeps those holding a row of the
    /// article whose what or quote holds the words (case ignored) and keeps those rows; <c>to</c> goes to the things
    /// under the name that the rows kept hang from (all the things' rows when none is kept); <c>name</c> keeps the
    /// things under that name too. It stops at the first step that leaves no thing.
    /// </summary>
    internal static Walked Check(NameStructure structure, Walk walk)
    {
        var trace = new List<string>();
        var things = structure.Things(walk.Start);
        List<Bit>? bits = null;
        string Seen() => $"{things.Count} things ({string.Join(", ", things.Take(4).Select(t => $"{t} {structure.Thing(t).Entries[0].Title}"))}{(things.Count > 4 ? ", ..." : "")})";
        trace.Add($"walk: {walk.Start} -> {Seen()}");
        if (things.Count == 0)
            return new Walked(walk, 0, trace);
        for (var i = 0; i < walk.Steps.Count; i++)
        {
            var step = walk.Steps[i];
            switch (step.Kind)
            {
                case "bit":
                    var found = things.Select(t => (Thing: t, Bits: structure.BitsOf(t).Where(b => b.Kind == Bit.Row && b.Title == step.Article
                        && (b.What.Contains(step.Text, StringComparison.OrdinalIgnoreCase) || b.Quote.Contains(step.Text, StringComparison.OrdinalIgnoreCase))).ToList()))
                        .Where(x => x.Bits.Count > 0).ToList();
                    things = [.. found.Select(x => x.Thing)];
                    bits = [.. found.SelectMany(x => x.Bits).DistinctBy(b => b.Id)];
                    break;
                case "to":
                    var reached = (bits ?? things.SelectMany(structure.BitsOf)).SelectMany(structure.Nodes).ToHashSet(StringComparer.Ordinal);
                    things = [.. structure.Things(step.Text).Where(reached.Contains)];
                    bits = null;
                    break;
                default:
                    var named = structure.Things(step.Text).ToHashSet(StringComparer.Ordinal);
                    things = [.. things.Where(named.Contains)];
                    // The rows kept are those of the things kept, so a later "to" goes from these alone.
                    bits = bits is null ? null : [.. bits.Where(b => things.Any(t => structure.BitsOf(t).Any(o => o.Id == b.Id)))];
                    break;
            }
            trace.Add($"{step} -> {Seen()}{(step.Kind == "bit" && bits is { Count: > 0 } ? $" by {string.Join(", ", bits.Take(4).Select(b => b.Id))}" : "")}");
            if (things.Count == 0)
                return new Walked(walk, i + 1, trace);
        }
        return new Walked(walk, null, trace);
    }

    /// <summary>Per question, whether every walk holds, and each walk with the step it stops at and its trace.</summary>
    internal static JsonArray Walks(NameStructure structure, IReadOnlyList<Walk> walks) => new([.. walks.GroupBy(w => w.Question).Select(q =>
    {
        var checkedWalks = q.Select(w => Check(structure, w)).ToList();
        return (JsonNode)new JsonObject
        {
            ["question"] = q.Key,
            ["holds"] = checkedWalks.All(w => w.StoppedAt is null),
            ["walks"] = new JsonArray([.. checkedWalks.Select(w => (JsonNode)new JsonObject
            {
                ["start"] = w.Walk.Start,
                ["stops_at"] = w.StoppedAt is { } at ? at == 0 ? $"0 walk: {w.Walk.Start}" : $"{at} {w.Walk.Steps[at - 1]}" : null,
                ["trace"] = new JsonArray([.. w.Trace.Select(t => (JsonNode)t)]),
            })]),
        };
    })]);

    private static (int Held, int Of) Held(JsonArray walked) => (walked.Count(q => (bool)q!["holds"]!), walked.Count);

    /// <summary>The twelve questions' notepad as read, replayed from the notes stage's cache; and, when
    /// <paramref name="merged"/>, with its per-article step and its three passes over all replayed too.</summary>
    internal static async Task<(Notepad Notepad, List<Frames.Question> Questions, Dictionary<string, Frames.WikiArticle> Articles)> ReplayAsync(string directory, bool merged, CancellationToken ct)
    {
        var (all, articles) = Frames.Read(directory);
        var questions = Frames.NotesQuestions.Select(n => all.Single(q => q.Number == n)).ToList();
        var read = questions.SelectMany(q => q.Articles).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(f => articles[f]).ToList();
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheDirectory = Path.Combine(Path.GetDirectoryName(directory)!, "cache");
        var cached = new MusiqueNotes.NoteCache(new MusiqueNotes.CacheOnly(),
            Path.Combine(cacheDirectory, MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames-notes")),
            Path.Combine(cacheDirectory, MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames")));
        var notepad = new Notepad();
        var reading = await MusiqueNotes.ReadAsync(notepad, MusiqueNotes.Lanes(MusiqueNotes.Pieces(read.SelectMany(Frames.Paragraphs)), 8), sticky: true, cached, ct, entries: true);
        if (reading.Failed > 0 || reading.Stopped is not null)
            throw new InvalidDataException($"the notes stage's reading is not all in its cache ({reading.Failed} pieces not served): this run reads nothing anew");
        if (merged)
        {
            var perArticle = await MusiqueNotes.ClusterArticlesAsync(notepad, cached, ct, 8, MusiqueNotes.AllOutputTokens);
            var overAll = await MusiqueNotes.ClusterAllAsync(notepad, cached, ct, passes: Frames.NotesPasses);
            if ((int)perArticle["calls_failed"]! > 0 || overAll["errors"]!.AsArray().Count > 0)
                throw new InvalidDataException("the notes stage's end of reading is not all in its cache");
        }
        return (notepad, questions, articles);
    }

    /// <summary>
    /// The twelve's structure as <see cref="RunAsync"/> left it settled, rebuilt with no call: the reading replayed from
    /// the notes stage's cache, then each thing of the settled structure's <c>things.txt</c> (in
    /// <paramref name="settled"/>) made one of its entries as written there, and each reason it was kept apart added
    /// as a bit. The verdicts are taken as that run applied them, so the replies its cache does not keep (asked again
    /// on each run) are not asked.
    /// </summary>
    internal static async Task<(NameStructure Structure, List<Frames.Question> Questions, Dictionary<string, Frames.WikiArticle> Articles)> SettledAsync(
        string directory, string settled, CancellationToken ct)
    {
        var (notepad, questions, articles) = await ReplayAsync(directory, merged: false, ct);
        var titles = questions.SelectMany(q => q.Articles).Select(f => articles[f].Title).ToHashSet(StringComparer.Ordinal);
        var structure = NameStructure.Build(notepad.Whos.Where(w => titles.Contains(w.Title)), notepad.Rows.Where(r => titles.Contains(r.Title)));
        Settle(structure, File.ReadAllText(Path.Combine(settled, "things.txt")));
        return (structure, questions, articles);
    }

    /// <summary>Applies a <c>things.txt</c> to a structure as read: each block's entries made one thing, each
    /// <c>kept apart</c> line (<c>&lt;bit&gt; &lt;question&gt; &lt;name&gt;: &lt;why&gt;</c>) a reason bit of it.</summary>
    internal static void Settle(NameStructure structure, string things)
    {
        foreach (var block in things.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var lines = block.Split('\n').Select(l => l.Split(": ", 2)).Where(l => l.Length == 2).ToList();
            var entries = lines.Where(l => l[0] == "entry").Select(l => l[1].Split(' ', 2)[0]).ToList();
            foreach (var entry in entries.Skip(1))
                structure.Merge(entries[0], entry, "settled");
            foreach (var reason in lines.Where(l => l[0] == "kept apart").Select(l => l[1].Split(' ', 3)))
                if (reason is [_, var question, var rest] && rest.Split(": ", 2) is [var name, var why])
                    structure.AddReason(entries[0], name, why, question);
        }
    }

    /// <summary>The structure's shape: its nodes, and the names held by more than one entry and by more than one thing.</summary>
    internal static JsonObject Shape(NameStructure structure) => new()
    {
        ["entries"] = structure.Entries.Count(),
        ["things"] = structure.Things().Count(),
        ["bits"] = structure.Bits.Count(b => b.Kind == Bit.Row),
        ["reason_bits"] = structure.Bits.Count(b => b.Kind == Bit.Reason),
        ["name_nodes"] = structure.NameKeys.Count(),
        ["names_of_more_than_one_entry"] = structure.NameKeys.Count(k => structure.EntriesNamed(k).Count > 1),
        ["names_of_more_than_one_thing"] = structure.NameKeys.Count(k => structure.Things(k).Count > 1),
        ["names_of_more_than_one_thing_in_more_than_one_article"] = structure.NameKeys.Count(k => structure.Things(k) is { Count: > 1 } t
            && t.SelectMany(x => structure.Thing(x).Titles).Distinct(StringComparer.Ordinal).Count() > 1),
        ["date_nodes"] = structure.DateNodes.Count(),
        ["years"] = structure.DateNodes.Count(d => !d.TrimStart('-').Contains('-')),
        ["bits_with_a_date"] = structure.Bits.Count(b => b.Dates.Count > 0),
        ["bits_with_a_place"] = structure.Bits.Count(b => b.PlaceEntry.Length > 0),
        ["bits_with_an_anchor"] = structure.Bits.Count(b => b.WhereAnchorEntry.Length > 0 || b.WhenAnchorEntry.Length > 0),
    };

    private static JsonObject Spread(IEnumerable<int> values)
    {
        var sorted = values.Order().ToList();
        return sorted.Count == 0 ? [] : new JsonObject
        {
            ["min"] = sorted[0],
            ["median"] = sorted[sorted.Count / 2],
            ["p90"] = sorted[sorted.Count * 9 / 10],
            ["max"] = sorted[^1],
            ["total"] = sorted.Sum(),
        };
    }

    /// <summary>Each followed name's things after settling, with the entries each holds and the reasons it was kept apart.</summary>
    internal static JsonObject CasesOf(NameStructure structure) => new([.. Cases.Select(name => KeyValuePair.Create(name, (JsonNode?)new JsonArray([.. structure.Things(name).Select(t =>
    {
        var thing = structure.Thing(t);
        return (JsonNode)new JsonObject
        {
            ["thing"] = $"{thing.Id} {thing.Entries[0].Name} ({string.Join('/', thing.Types)}): {thing.Entries.Count} entries, {thing.Titles.Count} articles",
            ["articles"] = new JsonArray([.. thing.Titles.Select(x => (JsonNode)x)]),
            ["is"] = new JsonArray([.. thing.Notes.Take(4).Select(x => (JsonNode)x)]),
            ["kept_apart_because"] = new JsonArray([.. structure.BitsOf(t).Where(b => b.Kind == Bit.Reason).Select(b => (JsonNode)$"{b.Paragraph} {b.Who}: {b.What}")]),
        };
    })]))).Where(c => c.Value!.AsArray().Count > 0)]);

    /// <summary>A verdict in a few lines, as it is read by hand.</summary>
    internal static JsonObject Read(NameSettling.Verdict v) => new()
    {
        ["question"] = $"{v.Question.Id} {v.Question.Scope} round {v.Question.Round}: {v.Question.Name}{(v.Question.Title.Length > 0 ? $" in {v.Question.Title}" : "")}, {v.Question.Things.Count} candidates",
        ["shown"] = new JsonArray([.. v.Shown.Take(12).Select(s => (JsonNode)(s.Length > 300 ? s[..300] + "..." : s))]),
        ["verdict"] = new JsonArray([.. v.Things.Select(p => (JsonNode)$"{string.Join(" + ", p.Ids)}: {p.Why}")]),
        ["code_disagrees"] = new JsonArray([.. v.Pairs.Where(p => p.Model != p.Code).Take(6).Select(p => (JsonNode)$"{p.A} {p.B}: model {(p.Model ? "one" : "apart")}, code {(p.Code ? "one" : "apart")} ({p.CodeSays})")]),
    };

    /// <summary>
    /// Builds the structure from the reading as read (<c>twelve</c>: the 45 articles; <c>probe</c>: question 49's two),
    /// checks the walks on it and, for <c>twelve</c>, on the notes stage's merges, settles it and checks them again.
    /// The structure is written to <paramref name="folder"/> as text.
    /// </summary>
    public static async Task<JsonObject> RunAsync(string directory, string stage, string folder, decimal maxCost, CancellationToken ct)
    {
        if (stage is not ("probe" or "twelve"))
            throw new ArgumentException($"frames structure runs probe or twelve, not '{stage}'");
        var (notepad, questions, articles) = await ReplayAsync(directory, merged: false, ct);
        var walks = ReadWalks(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, WalksFile)));
        var titles = stage == "probe"
            ? questions.Single(q => q.Number == Frames.NotesProbeQuestion).Articles.Select(f => articles[f].Title).ToHashSet(StringComparer.Ordinal)
            : questions.SelectMany(q => q.Articles).Select(f => articles[f].Title).ToHashSet(StringComparer.Ordinal);
        if (stage == "probe")
            walks = [.. walks.Where(w => w.Question == Frames.NotesProbeQuestion)];
        NameStructure Built() => NameStructure.Build(notepad.Whos.Where(w => titles.Contains(w.Title)), notepad.Rows.Where(r => titles.Contains(r.Title)));
        var structure = Built();

        var role = ModelRole.Read(ModelRole.Answering);
        var result = role.Describe();
        result["stage"] = stage;
        result["articles"] = titles.Count;
        result["as_read"] = Shape(structure);
        var asRead = Walks(structure, walks);
        result["walks_as_read"] = asRead;
        if (stage == "twelve")
        {
            var (before, _, _) = await ReplayAsync(directory, merged: true, ct);
            var nnk330 = Built();
            foreach (var merge in before.Merges)
                nnk330.Merge(merge.Into, merge.From, merge.How);
            result["notes_stage_merges"] = Shape(nnk330);
            result["walks_notes_stage"] = Walks(nnk330, walks);
        }

        var cacheFile = Path.Combine(Path.GetDirectoryName(directory)!, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames-structure"));
        var spentBefore = MusiqueNotes.Ledger(cacheFile);
        var cap = Math.Max(0, Math.Min(maxCost, Cap - spentBefore));
        var limit = Qa.Limit(cap);
        var model = new MusiqueNotes.NoteCache(role.Create(limit, TimeSpan.FromMinutes(5)), cacheFile);
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        var verdicts = new List<NameSettling.Verdict>();
        var settled = await NameSettling.SettleAsync(structure, model, cap, verdicts, ct);
        result["settling"] = settled;
        result["settled"] = Shape(structure);
        var settledWalks = Walks(structure, walks);
        result["walks_settled"] = settledWalks;
        result["walks_held"] = new JsonObject
        {
            ["as_read"] = $"{Held(asRead).Held} of {Held(asRead).Of}",
            ["notes_stage"] = result["walks_notes_stage"] is JsonArray n ? $"{Held(n).Held} of {Held(n).Of}" : null,
            ["settled"] = $"{Held(settledWalks).Held} of {Held(settledWalks).Of}",
        };

        result["questions"] = new JsonObject([.. new[] { NameSettling.Article, NameSettling.Across }.Select(scope =>
        {
            var these = verdicts.Where(v => v.Question.Scope == scope).ToList();
            return KeyValuePair.Create(scope, (JsonNode?)new JsonObject
            {
                ["names_asked"] = these.Select(v => v.Question.Key).Distinct(StringComparer.Ordinal).Count(),
                ["questions"] = these.Count,
                ["candidates"] = Spread(these.Select(v => v.Question.Things.Count)),
                ["tokens_shown"] = Spread(these.Select(v => v.ShownTokens)),
                ["calls_made"] = these.Count(v => v.Made),
                ["served_from_the_cache"] = these.Count(v => !v.Made && v.Error is null),
                ["input_tokens"] = these.Sum(v => v.InputTokens ?? 0),
                ["output_tokens"] = these.Sum(v => v.OutputTokens ?? 0),
                ["calls_without_tokens"] = these.Count(v => v.InputTokens is null),
                ["cost"] = these.Sum(v => v.Cost),
                ["merges"] = structure.Merges.Count(m => m.How == scope),
                ["kept_apart"] = these.Count(v => v.Things.Count > 0 && v.Things.Count + v.Unplaced > 1),
                ["all_one"] = these.Count(v => v.Things.Count == 1 && v.Unplaced == 0),
                ["ids_not_placed"] = these.Where(v => v.Things.Count > 0).Sum(v => v.Unplaced),
                ["asked_again"] = these.Count(v => v.Again),
                ["replies_not_kept"] = new JsonObject([.. these.Where(v => v.NotKept is not null).GroupBy(v => v.NotKept!).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))]),
                ["replies_not_read"] = these.Count(v => v.Error?.StartsWith("reply not read", StringComparison.Ordinal) ?? false),
                ["errors"] = these.Count(v => v.Error is not null),
            });
        })]);
        var pairs = verdicts.SelectMany(v => v.Pairs).ToList();
        result["code_alone"] = new JsonObject
        {
            ["rule"] = "one thing when of a type, sharing a neighbour by name other than the name asked, and with no date conflict (both dated, spans apart)",
            ["pairs"] = pairs.Count,
            ["both_one"] = pairs.Count(p => p.Model && p.Code),
            ["both_apart"] = pairs.Count(p => !p.Model && !p.Code),
            ["model_one_code_apart"] = pairs.Count(p => p.Model && !p.Code),
            ["model_apart_code_one"] = pairs.Count(p => !p.Model && p.Code),
            ["questions_where_they_disagree"] = verdicts.Count(v => v.Pairs.Any(p => p.Model != p.Code)),
            ["code_reasons_when_model_one_code_apart"] = new JsonObject([.. pairs.Where(p => p.Model && !p.Code)
                .GroupBy(p => string.Join(", ", p.CodeSays.Split(", ").Select(r => r.StartsWith("types", StringComparison.Ordinal) ? "types differ" : r.StartsWith("share", StringComparison.Ordinal) ? "shares" : r.StartsWith("years", StringComparison.Ordinal) ? "years apart" : r)))
                .OrderByDescending(g => g.Count()).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))]),
        };
        var drawn = verdicts.Where(v => v.Error is null).ToArray();
        new Random(Seed).Shuffle(drawn);
        result["verdicts_to_read"] = new JsonArray([.. drawn.Take(VerdictSample).OrderBy(v => NameStructure.Order(v.Question.Id)).Select(v => (JsonNode)Read(v))]);
        result["largest_questions"] = new JsonArray([.. verdicts.OrderByDescending(v => v.Question.Things.Count).Take(10)
            .Select(v => (JsonNode)$"{v.Question.Id} {v.Question.Scope}: {v.Question.Name}{(v.Question.Title.Length > 0 ? $" in {v.Question.Title}" : "")}, {v.Question.Things.Count} candidates, {v.ShownTokens} tokens shown, {v.Things.Count + v.Unplaced} things")]);
        result["disagreements"] = new JsonArray([.. verdicts.Where(v => v.Pairs.Any(p => p.Model != p.Code)).Take(40).Select(v => (JsonNode)Read(v))]);
        result["cases"] = CasesOf(structure);
        if (stage == "probe")
            result["projection"] = new JsonObject
            {
                ["cost"] = Math.Round(verdicts.Sum(v => v.Cost), 4),
                ["entries"] = structure.Entries.Count(),
                ["entries_of_the_twelve"] = notepad.Whos.Count,
                ["projected_for_the_twelve"] = Math.Round(verdicts.Sum(v => v.Cost) / Math.Max(1, structure.Entries.Count()) * notepad.Whos.Count, 4),
                ["rule"] = "the probe's cost per entry x the twelve's entries as read",
            };
        await WriteAsync(folder, structure, verdicts, ct);
        result["folder"] = folder;
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["card_spend_after"] = Math.Round(MusiqueNotes.Ledger(cacheFile), 4);
        return result;
    }

    /// <summary>
    /// The structure as text, blocks of <c>field: value</c> lines (<see cref="NotesText.Block"/>): <c>names.txt</c> (each
    /// name node and the things under it), <c>things.txt</c> (each thing, its names, types, articles, what it is, its
    /// entries as read and its bits), <c>bits.txt</c> (each bit and the nodes it hangs from), <c>when.txt</c> (the date
    /// tree, each node with the nodes under it and its bits) and <c>verdicts.txt</c> (each question, as shown, the
    /// model's verdict and code's per pair).
    /// </summary>
    internal static async Task WriteAsync(string folder, NameStructure structure, IReadOnlyList<NameSettling.Verdict> verdicts, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        string Named(string thing) => $"{thing} {structure.Thing(thing).Entries[0].Name}";

        var names = new NotesText.Block();
        foreach (var key in structure.NameKeys)
        {
            names.Add("name", NameSettling.Written(structure, key)).Add("entries", structure.EntriesNamed(key).Count.ToString(CultureInfo.InvariantCulture));
            foreach (var thing in structure.Things(key))
                names.Add("thing", $"{Named(thing)} ({string.Join('/', structure.Thing(thing).Types)}) | {string.Join("; ", structure.Thing(thing).Titles)}");
            names.End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "names.txt"), names.ToString(), ct);

        var things = new NotesText.Block();
        foreach (var thing in structure.Things())
        {
            things.Add("thing", thing.Id);
            foreach (var name in thing.Names)
                things.Add("name", name);
            things.Add("type", string.Join('/', thing.Types));
            foreach (var title in thing.Titles)
                things.Add("article", title);
            foreach (var note in thing.Notes)
                things.Add("is", note.ReplaceLineEndings(" "));
            foreach (var entry in thing.Entries)
                things.Add("entry", MusiqueNotes.AsRead(entry).ReplaceLineEndings(" "));
            var bits = structure.BitsOf(thing.Id);
            things.Add("bits", string.Join(' ', bits.Where(b => b.Kind == Bit.Row).Select(b => b.Id)));
            foreach (var reason in bits.Where(b => b.Kind == Bit.Reason))
                things.Add("kept apart", $"{reason.Id} {reason.Paragraph} {reason.Who}: {reason.What}");
            things.End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "things.txt"), things.ToString(), ct);

        var bitsText = new NotesText.Block();
        foreach (var bit in structure.Bits)
        {
            bitsText.Add("bit", bit.Id).Add("kind", bit.Kind).Add("article", bit.Title).Add("paragraph", bit.Paragraph).Add("who", bit.Who)
                .Lines("what", bit.What).Add("when", bit.When.ReplaceLineEndings(" ")).Add("when standard", bit.WhenIso).Add("where", bit.Where.ReplaceLineEndings(" ")).Lines("quote", bit.Quote);
            foreach (var node in structure.Nodes(bit))
                bitsText.Add("hangs from", Named(node));
            foreach (var date in bit.Dates)
                bitsText.Add("date", date);
            bitsText.End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "bits.txt"), bitsText.ToString(), ct);

        var when = new NotesText.Block();
        foreach (var date in structure.DateNodes)
        {
            when.Add("date", date);
            foreach (var under in structure.DatesUnder(date))
                when.Add("under it", under);
            when.Add("bits", string.Join(' ', structure.BitsAt(date))).End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "when.txt"), when.ToString(), ct);

        var text = new NotesText.Block();
        foreach (var v in verdicts)
        {
            text.Add("question", v.Question.Id).Add("scope", v.Question.Scope).Add("round", v.Question.Round.ToString(CultureInfo.InvariantCulture))
                .Add("name", v.Question.Name).Add("article", v.Question.Title);
            foreach (var shown in v.Shown)
                text.Add("candidate", shown);
            foreach (var placed in v.Things)
                text.Add("thing", $"{string.Join(" + ", placed.Ids)}: {placed.Why}");
            text.Add("not placed", v.Unplaced > 0 ? v.Unplaced.ToString(CultureInfo.InvariantCulture) : "")
                .Add("code", $"{v.Pairs.Count(p => p.Model == p.Code)} of {v.Pairs.Count} pairs as the model");
            foreach (var pair in v.Pairs.Where(p => p.Model != p.Code))
                text.Add("code differs", $"{pair.A} {pair.B}: model {(pair.Model ? "one" : "apart")}, code {(pair.Code ? "one" : "apart")} ({pair.CodeSays})");
            text.Add("tokens", $"{v.ShownTokens} shown, {v.InputTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"} in, {v.OutputTokens?.ToString(CultureInfo.InvariantCulture) ?? "?"} out")
                .Add("cost", v.Cost.ToString("0.000000", CultureInfo.InvariantCulture)).Add("error", v.Error ?? "").End();
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "verdicts.txt"), text.ToString(), ct);
    }
}
