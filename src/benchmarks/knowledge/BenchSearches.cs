using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>A. Hybrid search over the paragraphs: the top 20, one result a paragraph, no notes.</summary>
internal sealed class ParagraphHybrid(IKnowledgeStore paragraphs) : IParagraphSearch
{
    public string Name => "A";

    public async Task<Ranking> SearchAsync(Musique.Question question, IAgentModel model, CancellationToken ct)
    {
        var found = await paragraphs.SearchAsync(question.Text, NoteBench.ParagraphSearch, ct);
        return new([.. found.Select(c => new RankedParagraph(Retrieval.Source(c), []))], []);
    }
}

/// <summary>
/// B. Hybrid search over the rows, each indexed as its who, what, when and where (<see cref="BenchNotes.IndexText"/>);
/// the paragraphs of the best rows, in the order of their first row. With relevance, each row's score is multiplied by
/// its weight (<see cref="BenchNotes.Weight(NoteRow)"/>) before they are ordered.
/// </summary>
internal sealed class RowHybrid(BenchNotes notes, IKnowledgeStore rows, bool relevance) : IParagraphSearch
{
    /// <summary>Rows searched, enough to fill 20 paragraphs.</summary>
    public const int Searched = 300;

    public string Name => relevance ? "B+rel" : "B";

    public async Task<Ranking> SearchAsync(Musique.Question question, IAgentModel model, CancellationToken ct)
    {
        var found = await rows.SearchAsync(question.Text, new SearchOptions { Mode = SearchMode.Hybrid, TopK = Searched }, ct);
        var scored = found.Select(c => (Row: notes.Row(Retrieval.Source(c)), c.Score)).Where(s => s.Row is not null)
            .Select(s => (Row: s.Row!, Score: s.Score * (relevance ? notes.Weight(s.Row!) : 1)))
            .OrderByDescending(s => s.Score).ToList();
        return new(NoteBench.ByParagraph(scored.Select(s => s.Row)),
            [.. scored.Take(30).Select(s => $"row {s.Row.Id} {s.Score.ToString("F5", CultureInfo.InvariantCulture)} | {s.Row.Line(notes.Notepad.Who(s.Row.WhoId).Name)}")]);
    }
}

/// <summary>
/// C. A walk over the notes with no model in the loop. The question is read once (<see cref="NoteSearch.ReadAsync"/>,
/// the call the bench's searches share); the whos named by what it gives and its keys are found by their names'
/// words (<see cref="BenchNotes.WhosIn"/>); from a who's rows (about it or naming it) the walk goes to the whos those
/// rows touch and their rows, up to <see cref="Length"/> rows a path, keeping the <see cref="Beam"/> best paths at each
/// length. A path scores the share of the question's words its rows hold, less <see cref="Decay"/> a row past the first.
/// With relevance, times its rows' mean weight and, for each who stepped to, that who's spread. Paragraphs come in the
/// order of the best paths that hold them.
/// </summary>
internal sealed class NoteWalk(BenchNotes notes, bool relevance) : IParagraphSearch
{
    public const int StartWhos = 5;
    public const int Length = 4;
    public const int Beam = 50;
    public const int PerWho = 10;
    public const double Decay = 0.8;

    public string Name => relevance ? "C+rel" : "C";

    private sealed record Path(IReadOnlyList<NoteRow> Rows, IReadOnlyList<string> Whos, double Spread, double Score);

    public async Task<Ranking> SearchAsync(Musique.Question question, IAgentModel model, CancellationToken ct)
    {
        var reading = await NoteSearch.ReadAsync(model, question.Text, ct);
        var words = BenchNotes.Words(question.Text);
        var texts = reading.Gives.Select(g => g.Text).Concat(reading.Keys).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var starts = texts.SelectMany(t => notes.WhosIn(t, StartWhos)).GroupBy(s => s.Who, StringComparer.Ordinal).Select(g => g.Key).ToList();
        var trace = new List<string> { $"gives and keys: {string.Join("; ", texts)}", $"start whos: {string.Join("; ", starts.Select(w => $"{w} {notes.Notepad.Who(w).Name}"))}" };

        Path Make(IReadOnlyList<NoteRow> rows, IReadOnlyList<string> whos, double spread)
        {
            var score = notes.Match(rows, words) * Math.Pow(Decay, rows.Count - 1);
            if (relevance)
                score *= rows.Average(notes.Weight) * spread;
            return new Path(rows, whos, spread, score);
        }
        IEnumerable<NoteRow> Best(string who, IReadOnlyList<NoteRow> path) =>
            notes.Around(who).Where(r => !path.Contains(r)).Distinct()
                .OrderByDescending(r => notes.Match(r, words) * (relevance ? notes.Weight(r) : 1)).Take(PerWho);

        var frontier = starts.SelectMany(w => Best(w, []).Select(r => Make([r], [w], 1))).OrderByDescending(p => p.Score).Take(Beam).ToList();
        var all = new List<Path>(frontier);
        for (var length = 2; length <= Length && frontier.Count > 0; length++)
        {
            frontier = [.. frontier.SelectMany(p => notes.Touched(p.Rows[^1]).Where(w => !p.Whos.Contains(w))
                    .SelectMany(w => Best(w, p.Rows).Select(r => Make([.. p.Rows, r], [.. p.Whos, w], p.Spread * notes.Spread(w)))))
                .OrderByDescending(p => p.Score).Take(Beam)];
            all.AddRange(frontier);
        }
        var ordered = all.OrderByDescending(p => p.Score).ThenBy(p => p.Rows.Count).ToList();
        trace.AddRange(ordered.Take(10).Select(p => $"path {p.Score.ToString("F4", CultureInfo.InvariantCulture)}: {string.Join(" -> ", p.Rows.Select(r => $"{r.Id} {r.Who}: {r.What}"))}"));
        return new(NoteBench.ByPaths(ordered.Select(p => p.Rows)), trace);
    }
}

/// <summary>
/// D. A chain the model leads, with a lookup that finds rows: the question read as for every search, then at most
/// <see cref="MaxSteps"/> steps. A step looks the hop's keys up by words (the rows of a who whose name and the key hold
/// one the other's words, and the rows holding every word of the key) and by meaning (the row index searched with the
/// hop and its keys), ranks them by the share of the hop's and keys' words they hold (with relevance, times their
/// weight) and shows the model the first <see cref="Candidates"/>, after the other rows of the last row picked's
/// paragraph. The model picks the row that answers the hop, or none, and says whether the hops found answer the
/// question; two steps in a row with no pick stop the chain. Paragraphs: those of the rows picked, in order, then those
/// of the rows shown, as they were shown.
/// </summary>
internal sealed class NoteChain(BenchNotes notes, IKnowledgeStore rows, bool relevance) : IParagraphSearch
{
    public const int MaxSteps = 6;
    public const int Candidates = 40;
    public const int ByMeaning = 20;
    public const int PassageRows = 15;
    public const int EmptySteps = 2;

    public const string StepPrompt = """
        You find the facts a question needs, one hop at a time, from facts noted from encyclopedia passages. You are shown the question, the hops found so far with the row that answered each, the current hop (one fact to find), the other rows of the passage of the last row picked, and rows found by the keys looked up. Each row is: id | who (type) | what | when | where | title of its passage.

        - pick: the id of the one row that answers the current hop, or "" when none does.
        - hop_answer: what that row gives for the hop, or "".
        - stop: "done" when the hops found so far give everything the question needs; "continue" to look up the next hop; "cannot" only when no lookup could help any more.
        - next_hop: with stop "continue", the next single fact to find, as a short question using what is known now; when no row answered the current hop, the same hop.
        - next_keys: with stop "continue", the names, places or dates to look it up by: most often the answer just found; when no row answered, other names for what the hop is about, not those looked up at earlier steps.
        """;

    private static readonly string StepSchema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["pick"] = new JsonObject { ["type"] = "string" },
            ["hop_answer"] = new JsonObject { ["type"] = "string" },
            ["stop"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("continue", "done", "cannot") },
            ["next_hop"] = new JsonObject { ["type"] = "string" },
            ["next_keys"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        },
        ["required"] = new JsonArray("pick", "hop_answer", "stop", "next_hop", "next_keys"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    public string Name => relevance ? "D+rel" : "D";

    /// <summary>The rows the keys find for a hop, best first, those in <paramref name="leaveOut"/> left out.</summary>
    public async Task<List<NoteRow>> LookUpAsync(IReadOnlyList<string> keys, string hop, IReadOnlySet<string> leaveOut, CancellationToken ct)
    {
        var found = new List<NoteRow>();
        foreach (var key in keys)
        {
            found.AddRange(notes.WhosIn(key, NoteWalk.StartWhos).SelectMany(w => notes.Around(w.Who)));
            found.AddRange(notes.Holding(BenchNotes.Words(key)));
        }
        // The store refuses an empty query: with no hop and no keys there is nothing to search by meaning.
        var query = $"{hop} {string.Join("; ", keys)}";
        if (!string.IsNullOrWhiteSpace(query))
        {
            var meaning = await rows.SearchAsync(query, new SearchOptions { Mode = SearchMode.Hybrid, TopK = ByMeaning }, ct);
            found.AddRange(meaning.Select(c => notes.Row(Retrieval.Source(c))).OfType<NoteRow>());
        }
        var words = BenchNotes.Words($"{hop} {string.Join(' ', keys)}");
        return [.. found.Where(r => !leaveOut.Contains(r.Id)).DistinctBy(r => r.Id)
            .Select((r, i) => (Row: r, Order: i, Score: notes.Match(r, words) * (relevance ? notes.Weight(r) : 1)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Order).Take(Candidates).Select(x => x.Row)];
    }

    public async Task<Ranking> SearchAsync(Musique.Question question, IAgentModel model, CancellationToken ct)
    {
        var reading = await NoteSearch.ReadAsync(model, question.Text, ct);
        var (hop, keys) = (reading.Hop, reading.Keys.ToList());
        var path = new List<(NoteRow Row, string Hop, string Answer)>();
        var shownInOrder = new List<NoteRow>();
        var trace = new List<string>();
        var (empty, stop) = (0, "steps");
        string Line(NoteRow r) => r.Line(notes.Notepad.Who(r.WhoId).Name);
        for (var s = 0; s < MaxSteps; s++)
        {
            var onPath = path.Select(p => p.Row.Id).ToHashSet(StringComparer.Ordinal);
            List<NoteRow> passage = path.Count == 0 ? [] : notes.Rows(path[^1].Row.Paragraph).Where(r => !onPath.Contains(r.Id)).Take(PassageRows).ToList();
            var found = await LookUpAsync(keys, hop, onPath.Union(passage.Select(r => r.Id)).ToHashSet(StringComparer.Ordinal), ct);
            var message = new StringBuilder();
            message.Append(CultureInfo.InvariantCulture, $"Question: {question.Text}\nIt asks: {reading.Asks}\n\nHops found so far:\n");
            if (path.Count == 0)
                message.Append("none\n");
            foreach (var (row, h, a) in path)
                message.Append(CultureInfo.InvariantCulture, $"- {h} -> {a} (row {Line(row)})\n");
            message.Append(CultureInfo.InvariantCulture, $"\nCurrent hop: {hop}\nLooked up by: {string.Join("; ", keys)}\n");
            if (passage.Count > 0)
                message.Append(CultureInfo.InvariantCulture, $"\nOther rows of the passage of the last row picked:\n{string.Join('\n', passage.Select(Line))}\n");
            message.Append(CultureInfo.InvariantCulture, $"\nRows found:\n{(found.Count == 0 ? "none" : string.Join('\n', found.Select(Line)))}\n");
            var reply = NoteSearch.Json(await NoteSearch.AskAsync(model, StepPrompt, message.ToString(), StepSchema, ct));
            var pick = reply?["pick"]?.ToString() ?? "";
            NoteRow? picked = passage.Concat(found).FirstOrDefault(r => r.Id == pick);
            stop = reply?["stop"]?.ToString() ?? "cannot";
            shownInOrder.AddRange(passage.Concat(found));
            trace.Add($"step {s + 1}: hop {hop} | keys {string.Join("; ", keys)} | shown {passage.Count} of the passage and {found.Count} found | pick {(picked is null ? "none" : Line(picked))} | {stop}");
            if (picked is not null)
            {
                path.Add((picked, hop, reply?["hop_answer"]?.ToString() ?? ""));
                empty = 0;
            }
            else if (++empty >= EmptySteps)
            {
                stop = "two empty steps";
                break;
            }
            if (stop != "continue")
                break;
            hop = reply?["next_hop"]?.ToString() is { Length: > 0 } next ? next : hop;
            List<string> nextKeys = [.. (reply?["next_keys"]?.AsArray() ?? []).Select(k => k?.ToString() ?? "").Where(k => k.Length > 0)];
            keys = nextKeys.Count > 0 ? nextKeys : picked is null ? keys : [.. picked.Names.Prepend(picked.Who)];
        }
        trace.Add($"ended: {stop}");
        return new(NoteBench.ByParagraph([.. path.Select(p => p.Row), .. shownInOrder]), trace);
    }
}

/// <summary>
/// E. Hybrid first, notes to bridge: from the rows of hybrid's first <see cref="From"/> paragraphs to the whos they
/// touch, and those whos' rows (about them or naming them) in other paragraphs, each scored by the share of the
/// question's words its row holds (with relevance, times the row's weight and the who's spread). The bridged
/// paragraphs are put after hybrid's, never in place of them: hybrid's first 4, 2 bridged, hybrid's next 10, 4
/// bridged, then hybrid's rest.
/// </summary>
internal sealed class HybridBridge(BenchNotes notes, IKnowledgeStore paragraphs, bool relevance) : IParagraphSearch
{
    public const int From = 4;

    public string Name => relevance ? "E+rel" : "E";

    public async Task<Ranking> SearchAsync(Musique.Question question, IAgentModel model, CancellationToken ct)
    {
        var hybrid = (await paragraphs.SearchAsync(question.Text, NoteBench.ParagraphSearch, ct)).Select(Retrieval.Source).ToList();
        var first = hybrid.Take(From).ToHashSet(StringComparer.Ordinal);
        var words = BenchNotes.Words(question.Text);
        var best = new Dictionary<string, (NoteRow Row, string Who, NoteRow From, double Score)>(StringComparer.Ordinal);
        foreach (var source in first.SelectMany(notes.Rows))
            foreach (var who in notes.Touched(source))
                foreach (var row in notes.Around(who).Where(r => !first.Contains(r.Paragraph)))
                {
                    var score = notes.Match(row, words) * (relevance ? notes.Weight(row) * notes.Spread(who) : 1);
                    if (!best.TryGetValue(row.Paragraph, out var had) || score > had.Score)
                        best[row.Paragraph] = (row, who, source, score);
                }
        var bridged = best.Values.OrderByDescending(b => b.Score).ToList();
        var layout = Layout(hybrid, [.. bridged.Select(b => b.Row.Paragraph)]);
        var led = bridged.ToDictionary(b => b.Row.Paragraph, b => (IReadOnlyList<string>)[b.From.Id, b.Row.Id], StringComparer.Ordinal);
        return new([.. layout.Select(p => new RankedParagraph(p, first.Contains(p) || !led.TryGetValue(p, out var r) ? [] : r))],
            [.. bridged.Take(10).Select(b => $"bridge {b.Score.ToString("F4", CultureInfo.InvariantCulture)}: {b.From.Id} {b.From.Who} -> {b.Who} {notes.Notepad.Who(b.Who).Name} -> {b.Row.Id} {b.Row.Who}: {b.Row.What} | {b.Row.Title}")]);
    }

    /// <summary>
    /// Hybrid's first 4, 2 bridged, hybrid's next 10, 4 bridged, then hybrid's rest and the bridged rest; each paragraph
    /// once, 20 at most. A bridged paragraph already in the list takes no place: the next bridged one is added instead.
    /// </summary>
    internal static List<string> Layout(IReadOnlyList<string> hybrid, IReadOnlyList<string> bridged)
    {
        var (h, b) = (0, 0);
        var list = new List<string>();
        void Hybrid(int upTo)
        {
            for (; h < hybrid.Count && h < upTo && list.Count < NoteBench.Top; h++)
                if (!list.Contains(hybrid[h]))
                    list.Add(hybrid[h]);
        }
        void Bridged(int count)
        {
            for (var added = 0; b < bridged.Count && added < count && list.Count < NoteBench.Top; b++)
                if (!list.Contains(bridged[b]))
                {
                    list.Add(bridged[b]);
                    added++;
                }
        }
        Hybrid(4);
        Bridged(2);
        Hybrid(14);
        Bridged(4);
        Hybrid(int.MaxValue);
        Bridged(int.MaxValue);
        return list;
    }
}

/// <summary>
/// D2. D with its lookup of rows taken out: the model browses the tree of a linked reading (<see cref="NoteTree"/>) as
/// someone going back through notes. The question is read as for D (<see cref="NoteSearch.ReadAsync"/>); the search
/// enters at the whos the question names (<see cref="Entries"/>: an exact name or other name; for a question naming no
/// who, the whos of rows with that exact date or place, else whos of that exact type), then at most
/// <see cref="MaxSteps"/> steps. A step shows the model one who's tree two levels deep (<see cref="View"/>): its own
/// rows and the rows naming it, by paragraph, each row giving the whos it names by id, and one level on, rows of each
/// of those whos. The model picks the rows that answer the current hop and, when they are in view, the hops after it,
/// and says which who to open next (an id in view) or, when none leads on, names to enter at again (matched whole).
/// No row is found by words or by meaning. Two steps in a row with no pick stop it. Paragraphs: those of the rows
/// picked, in order, then those of the rows shown, as they were shown.
/// </summary>
internal sealed class TreeBrowse(BenchNotes notes, NoteTree tree) : IParagraphSearch
{
    public const int MaxSteps = 6;
    public const int EmptySteps = 2;

    /// <summary>Whos the search may enter at, at most.</summary>
    public const int Entries = 5;

    /// <summary>The open who's own rows shown, and the rows naming it, at most each (whole paragraphs, the first cut to fit).</summary>
    public const int LevelOneRows = 30;

    /// <summary>Whos one level on, at most, and rows shown of each: its own, then rows naming it.</summary>
    public const int LevelTwoWhos = 15;
    public const int LevelTwoOwn = 5;
    public const int LevelTwoNaming = 3;

    public const string StepPrompt = """
        You find the facts a question needs by going back through notes taken from encyclopedia passages, as a person would: you open the notes of one who (a person, place, work or any other thing), read its rows, and follow a row to a who it names. You are shown the question, the hops found so far, the current hop (one fact to find), and the open who's notes as a tree: its own rows by passage, the rows of other whos naming it, and one level on, rows of each who those rows name. Each row is: id | what | when | where, then -> the whos it names, by id.

        - picks: the rows that answer the current hop and, when the notes shown also hold them, the hops after it, in the order of the hops; each with the hop it answers and what it gives. [] when no row shown answers the current hop.
        - stop: "done" when the hops found give everything the question needs; "continue" to go on; "cannot" only when no who could help any more.
        - open: with stop "continue", the id (w12) of a who shown above, as a row names it after ->, whose notes hold the next fact to find; "" when none shown does.
        - look_up: only with open "", names to find a who by, written in full as the notes would name it (only a whole name is matched); else [].
        - next_hop: with stop "continue", the next single fact to find, as a short question using what is known now; when no row answered the current hop, the same hop.
        """;

    private static readonly string StepSchema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["picks"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["row"] = new JsonObject { ["type"] = "string" },
                        ["hop"] = new JsonObject { ["type"] = "string" },
                        ["answer"] = new JsonObject { ["type"] = "string" },
                    },
                    ["required"] = new JsonArray("row", "hop", "answer"),
                    ["additionalProperties"] = false,
                },
            },
            ["stop"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("continue", "done", "cannot") },
            ["open"] = new JsonObject { ["type"] = "string" },
            ["look_up"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            ["next_hop"] = new JsonObject { ["type"] = "string" },
        },
        ["required"] = new JsonArray("picks", "stop", "open", "look_up", "next_hop"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    public string Name => "D2";

    /// <summary>
    /// The whos to enter at: those one of whose names is, whole, a text the question gives or a key; when none, the
    /// whos of the rows whose when (as worded, or a year of its standard form) or where (as worded or its full name) is
    /// such a text; when none, the whos whose type is one. In the order of the texts, the most rows first, at most
    /// <see cref="Entries"/>.
    /// </summary>
    public List<TreeWho> Entry(IReadOnlyList<string> texts)
    {
        var named = texts.SelectMany(tree.Named).DistinctBy(w => w.Id).ToList();
        if (named.Count > 0)
            return [.. named.Take(Entries)];
        var normal = texts.Select(Notepad.Normal).Where(t => t.Length > 0).ToHashSet(StringComparer.Ordinal);
        var dated = notes.Kept.Where(r => normal.Contains(Notepad.Normal(r.When)) || Notepad.Years(r.WhenIso).Any(normal.Contains)
                || normal.Contains(Notepad.Normal(r.Where)) || normal.Contains(Notepad.Normal(r.WherePlace)))
            .Select(r => tree.Who(notes.WhoOf(r))).OfType<TreeWho>().DistinctBy(w => w.Id).OrderByDescending(w => w.RowCount).ToList();
        if (dated.Count > 0)
            return [.. dated.Take(Entries)];
        return [.. tree.Whos.Where(w => normal.Contains(Notepad.Normal(w.Type))).OrderByDescending(w => w.RowCount).Take(Entries)];
    }

    /// <summary>A row as the view shows it: id, what, when, where, the whos it names; a row naming the open who also its own who.</summary>
    private string Line(string id, bool withWho)
    {
        var (row, linked) = (notes.Row(id)!, tree.Rows[id]);
        var who = withWho ? $"{linked.Who} {tree.Who(linked.Who)!.Name}: " : "";
        var to = linked.Names.Count == 0 ? "" : $" -> {string.Join("; ", linked.Names.Select(n => $"{n} {tree.Who(n)!.Name}"))}";
        return $"{id} | {who}{NoteTree.Fact(row)}{to}";
    }

    /// <summary>Whole branches up to <paramref name="most"/> rows, the first cut to fit, those in <paramref name="leaveOut"/> left out.</summary>
    private static List<TreeBranch> Fit(IEnumerable<TreeBranch> branches, int most, IReadOnlySet<string> leaveOut)
    {
        var kept = new List<TreeBranch>();
        var used = 0;
        foreach (var branch in branches.Select(b => b with { Rows = [.. b.Rows.Where(r => !leaveOut.Contains(r))] }).Where(b => b.Rows.Count > 0))
        {
            if (used > 0 && used + branch.Rows.Count > most)
                break;
            kept.Add(branch with { Rows = [.. branch.Rows.Take(most)] });
            used += Math.Min(branch.Rows.Count, most);
        }
        return kept;
    }

    /// <summary>
    /// A who's tree as the model is shown it, two levels deep: its own rows and the rows naming it (at most
    /// <see cref="LevelOneRows"/> each), by paragraph; then the whos those rows name (and the whos of the rows naming
    /// it), in the order first named, at most <see cref="LevelTwoWhos"/>, each with its own rows and rows naming it
    /// (<see cref="LevelTwoOwn"/>, <see cref="LevelTwoNaming"/>), those already shown left out. The rows shown, in order.
    /// </summary>
    public (string Text, List<string> Shown) View(TreeWho who, IReadOnlySet<string> onPath)
    {
        var text = new StringBuilder();
        var shown = new List<string>();
        var seen = new HashSet<string>(onPath, StringComparer.Ordinal);
        void Branches(IReadOnlyList<TreeBranch> branches, bool withWho, string indent)
        {
            foreach (var branch in branches)
            {
                text.Append(CultureInfo.InvariantCulture, $"{indent}[passage {branch.Paragraph} | {branch.Title}]\n");
                foreach (var id in branch.Rows)
                {
                    text.Append(CultureInfo.InvariantCulture, $"{indent}  {Line(id, withWho)}\n");
                    shown.Add(id);
                    seen.Add(id);
                }
            }
        }
        string Head(TreeWho w) => $"{w.Id} {w.Name} ({w.Type}){(w.Names.Count > 0 ? $"; also called: {string.Join("; ", w.Names.Take(4))}" : "")}";
        text.Append(CultureInfo.InvariantCulture, $"Who {Head(who)}\nIts own rows:\n");
        var own = Fit(who.About, LevelOneRows, seen);
        Branches(own, withWho: false, "  ");
        if (own.Count == 0)
            text.Append("  none\n");
        text.Append("Rows naming it:\n");
        var naming = Fit(who.NamedIn, LevelOneRows, seen);
        Branches(naming, withWho: true, "  ");
        if (naming.Count == 0)
            text.Append("  none\n");
        var next = own.Concat(naming).SelectMany(b => b.Rows).SelectMany(id => tree.Rows[id].Names.Prepend(tree.Rows[id].Who))
            .Where(id => id != who.Id).Distinct(StringComparer.Ordinal).Take(LevelTwoWhos).ToList();
        if (next.Count > 0)
            text.Append("One level on, the whos named above:\n");
        foreach (var id in next.Select(tree.Who).OfType<TreeWho>())
        {
            text.Append(CultureInfo.InvariantCulture, $"  {Head(id)}: {id.About.Sum(b => b.Rows.Count)} rows of its own, named by {id.NamedIn.Sum(b => b.Rows.Count)}\n");
            Branches(Fit(id.About, LevelTwoOwn, seen), withWho: false, "    ");
            Branches(Fit(id.NamedIn, LevelTwoNaming, seen), withWho: true, "    ");
        }
        return (text.ToString(), shown);
    }

    public async Task<Ranking> SearchAsync(Musique.Question question, IAgentModel model, CancellationToken ct)
    {
        var reading = await NoteSearch.ReadAsync(model, question.Text, ct);
        var texts = reading.Gives.Select(g => g.Text).Concat(reading.Keys).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var entries = Entry(texts);
        var trace = new List<string> { $"gives and keys: {string.Join("; ", texts)}", $"entries: {string.Join("; ", entries.Select(w => $"{w.Id} {w.Name}"))}" };
        var hop = reading.Hop;
        var open = entries.FirstOrDefault();
        var opened = new List<string>();
        var others = new List<TreeWho>();
        var path = new List<(string Row, string Hop, string Answer)>();
        var shownInOrder = new List<string>();
        var (empty, stop) = (0, "steps");
        for (var s = 0; s < MaxSteps; s++)
        {
            var onPath = path.Select(p => p.Row).ToHashSet(StringComparer.Ordinal);
            var (view, shown) = open is null ? ("No who found to open.\n", []) : View(open, onPath);
            if (open is not null)
                opened.Add(open.Id);
            var message = new StringBuilder();
            message.Append(CultureInfo.InvariantCulture, $"Question: {question.Text}\nIt asks: {reading.Asks}\n\nHops found so far:\n");
            if (path.Count == 0)
                message.Append("none\n");
            foreach (var (row, h, a) in path)
                message.Append(CultureInfo.InvariantCulture, $"- {h} -> {a} (row {Line(row, withWho: true)})\n");
            message.Append(CultureInfo.InvariantCulture, $"\nCurrent hop: {hop}\n");
            message.Append(CultureInfo.InvariantCulture, $"Whos the question names: {(entries.Count == 0 ? "none found" : string.Join("; ", entries.Select(w => $"{w.Id} {w.Name} ({w.Type})")))}\n");
            if (others.Count > 0)
                message.Append(CultureInfo.InvariantCulture, $"Other whos of the name looked up: {string.Join("; ", others.Select(w => $"{w.Id} {w.Name} ({w.Type}), {w.RowCount} rows"))}\n");
            if (opened.Count > 1)
                message.Append(CultureInfo.InvariantCulture, $"Opened before: {string.Join("; ", opened.SkipLast(1).Distinct(StringComparer.Ordinal).Select(id => $"{id} {tree.Who(id)!.Name}"))}\n");
            message.Append(CultureInfo.InvariantCulture, $"\nNotes open:\n{view}");
            var reply = NoteSearch.Json(await NoteSearch.AskAsync(model, StepPrompt, message.ToString(), StepSchema, ct));
            var inView = shown.ToHashSet(StringComparer.Ordinal);
            var picks = (reply?["picks"]?.AsArray() ?? []).OfType<JsonObject>()
                // The model may write the row's text after its id, as the view shows it.
                .Select(p => (Row: System.Text.RegularExpressions.Regex.Match(p["row"]?.ToString() ?? "", @"^\s*(r\d+)\b") is { Success: true } r ? r.Groups[1].Value : "", Hop: p["hop"]?.ToString() ?? "", Answer: p["answer"]?.ToString() ?? ""))
                .Where(p => inView.Contains(p.Row) && !onPath.Contains(p.Row)).DistinctBy(p => p.Row).ToList();
            stop = reply?["stop"]?.ToString() ?? "cannot";
            shownInOrder.AddRange(shown);
            path.AddRange(picks);
            var lookUp = (reply?["look_up"]?.AsArray() ?? []).Select(k => k?.ToString() ?? "").Where(k => k.Length > 0).ToList();
            // The model may write the who's name after its id.
            var openId = System.Text.RegularExpressions.Regex.Match(reply?["open"]?.ToString() ?? "", @"^\s*(w\d+)\b") is { Success: true } m ? m.Groups[1].Value : "";
            trace.Add($"step {s + 1}: hop {hop} | open {(open is null ? "none" : $"{open.Id} {open.Name}")} | shown {shown.Count} | picks {(picks.Count == 0 ? "none" : string.Join("; ", picks.Select(p => Line(p.Row, withWho: true))))} | {stop} | next {(openId.Length > 0 ? openId : "")}{(lookUp.Count > 0 ? $" look up {string.Join("; ", lookUp)}" : "")}");
            if (picks.Count > 0)
                empty = 0;
            else if (++empty >= EmptySteps)
            {
                stop = "two empty steps";
                break;
            }
            if (stop != "continue")
                break;
            hop = reply?["next_hop"]?.ToString() is { Length: > 0 } nextHop ? nextHop : hop;
            others = [];
            if (tree.Who(openId) is { } chosen)
                open = chosen;
            else if (lookUp.SelectMany(tree.Named).DistinctBy(w => w.Id).ToList() is { Count: > 0 } found)
                (open, others) = (found[0], [.. found.Skip(1).Take(Entries)]);
        }
        trace.Add($"ended: {stop}");
        return new(NoteBench.ByParagraph([.. path.Select(p => notes.Row(p.Row)!), .. shownInOrder.Select(id => notes.Row(id)!)]), trace);
    }
}
