using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The search bench on the notes: the notepad and the 40 questions loaded from the text folder alone
/// (<see cref="NotesText.Read"/>), and each search (<see cref="IParagraphSearch"/>, A to E, each ranking one with
/// relevance off and on) run on the questions and scored one way: the questions with every supporting paragraph in the
/// first 6 and the first 20, the share of supporting paragraphs found there, answer F1 and exact from the answers
/// prompt over the first 6 (<see cref="Musique.AnswerAsync"/>, each paragraph given as hybrid's index holds it), the
/// search's model calls and cost, and for a question not complete the first hop whose paragraph is missing. Each
/// question's trace goes to a text file per search. Replies are cached by request (<see cref="MusiqueNotes.NoteCache"/>,
/// the notes runs' cache read too and never written), so the bench's spend is its own cache's, and no call is made past
/// <see cref="CardCap"/> of it.
/// </summary>
internal static class NoteBench
{
    /// <summary>Paragraphs a search ranks, at most.</summary>
    public const int Top = 20;

    /// <summary>The bench's spend, all runs together, at which no further call is made.</summary>
    public const decimal CardCap = 1.35m;

    private const int Parallel = 8;

    /// <summary>Hybrid over the paragraphs, as the notes runs search them: the top 20, one result a paragraph.</summary>
    public static readonly SearchOptions ParagraphSearch = new() { Mode = SearchMode.Hybrid, TopK = Top, MaxPerSource = 1 };

    /// <summary>The paragraphs of rows in the order of their first row, each with its rows among them (at most 3), up to <see cref="Top"/>.</summary>
    internal static List<RankedParagraph> ByParagraph(IEnumerable<NoteRow> rows)
    {
        var order = new List<string>();
        var led = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (!led.TryGetValue(row.Paragraph, out var its))
            {
                if (order.Count == Top)
                    continue;
                order.Add(row.Paragraph);
                led[row.Paragraph] = its = [];
            }
            if (its.Count < 3 && !its.Contains(row.Id))
                its.Add(row.Id);
        }
        return [.. order.Select(p => new RankedParagraph(p, led[p]))];
    }

    /// <summary>The paragraphs of paths best first, in each path's order, each with the rows of the first path that holds it.</summary>
    internal static List<RankedParagraph> ByPaths(IEnumerable<IReadOnlyList<NoteRow>> paths)
    {
        var list = new List<RankedParagraph>();
        foreach (var path in paths)
            foreach (var paragraph in path.Select(r => r.Paragraph).Distinct(StringComparer.Ordinal))
            {
                if (list.Count == Top)
                    return list;
                if (list.All(p => p.Paragraph != paragraph))
                    list.Add(new RankedParagraph(paragraph, [.. path.Where(r => r.Paragraph == paragraph).Select(r => r.Id)]));
            }
        return list;
    }

    /// <summary>
    /// The links between a question's hops, one a hop after the first: to the latest earlier hop whose answer it names
    /// (<c>#2</c>), else to the hop before it; each link with the two hops' supporting paragraphs, when both have one.
    /// </summary>
    internal static List<(Musique.Question Question, int From, int To, string? FromParagraph, string? ToParagraph)> Links(IEnumerable<Musique.Question> questions)
    {
        var links = new List<(Musique.Question, int, int, string?, string?)>();
        foreach (var question in questions)
        {
            var byIdx = question.Paragraphs.ToDictionary(p => p.Idx);
            string? Paragraph(int h) => question.Decomposition[h].SupportIdx is { } idx && byIdx.TryGetValue(idx, out var p) ? Musique.Key(p) : null;
            for (var h = 1; h < question.Decomposition.Count; h++)
            {
                var named = System.Text.RegularExpressions.Regex.Matches(question.Decomposition[h].Text, @"#(\d+)")
                    .Select(m => int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1).Where(j => j >= 0 && j < h).ToList();
                var from = named.Count > 0 ? named.Max() : h - 1;
                links.Add((question, from + 1, h + 1, Paragraph(from), Paragraph(h)));
            }
        }
        return links;
    }

    /// <summary>
    /// How many links between hops (<see cref="Links"/>) the notes join: a kept row of one hop's paragraph and one of
    /// the other's touch a who in common, its own or one it names. By id, through the tree's links; by name, as the
    /// bench's other searches touch whos (<see cref="BenchNotes.Touched"/>).
    /// </summary>
    internal static JsonObject HopLinks(IReadOnlyList<Musique.Question> questions, BenchNotes notes, NoteTree? tree)
    {
        HashSet<string> ById(string paragraph) =>
            [.. notes.Rows(paragraph).Where(r => tree!.Rows.ContainsKey(r.Id)).SelectMany(r => tree!.Rows[r.Id].Names.Prepend(tree.Rows[r.Id].Who))];
        HashSet<string> ByName(string paragraph) => [.. notes.Rows(paragraph).SelectMany(notes.Touched)];
        var links = Links(questions);
        var both = links.Where(l => l.FromParagraph is not null && l.ToParagraph is not null).ToList();
        int Joined(Func<string, HashSet<string>> whos) => both.Count(l => whos(l.FromParagraph!).Overlaps(whos(l.ToParagraph!)));
        var result = new JsonObject
        {
            ["links"] = links.Count,
            ["links_with_both_paragraphs"] = both.Count,
            ["joined_by_name"] = Joined(ByName),
        };
        if (tree is not null)
        {
            result["joined_by_id"] = Joined(ById);
            result["joined_by_id_not_by_name"] = both.Count(l => ById(l.FromParagraph!).Overlaps(ById(l.ToParagraph!)) && !ByName(l.FromParagraph!).Overlaps(ByName(l.ToParagraph!)));
            result["joined_by_name_not_by_id"] = both.Count(l => !ById(l.FromParagraph!).Overlaps(ById(l.ToParagraph!)) && ByName(l.FromParagraph!).Overlaps(ByName(l.ToParagraph!)));
            result["not_joined_by_id"] = new JsonArray([.. both.Where(l => !ById(l.FromParagraph!).Overlaps(ById(l.ToParagraph!)))
                .Select(l => (JsonNode)$"{l.Question.Id} hop {l.From} -> {l.To}")]);
        }
        return result;
    }

    /// <summary>
    /// What a notes folder links: of the names its kept rows give, those naming a who that holds rows of its own by name
    /// (a who's name or other name written the same, normalized), and, when the rows carry ids, those naming one by id;
    /// and the links between hops joined (<see cref="HopLinks"/>).
    /// </summary>
    public static JsonObject LinksOf(string folder)
    {
        var (notepad, questions) = NotesText.Read(folder);
        var notes = new BenchNotes(notepad);
        var holding = notes.Kept.Select(notes.WhoOf).ToHashSet(StringComparer.Ordinal);
        var byName = notepad.Whos.Where(w => w.MergedInto is null && holding.Contains(w.Id)).SelectMany(w => w.Names.Select(Notepad.Normal)).ToHashSet(StringComparer.Ordinal);
        var names = notes.Kept.Sum(r => r.Names.Count);
        var linked = notes.Kept.Where(r => r.NameIds.Count == r.Names.Count && r.NameIds.Count > 0).ToList();
        var tree = File.Exists(Path.Combine(folder, NoteTree.FileName)) ? NoteTree.Read(folder) : null;
        return new JsonObject
        {
            ["folder"] = folder,
            ["rows_kept"] = notes.Kept.Count,
            ["names"] = names,
            ["names_naming_a_who_with_rows_by_name"] = notes.Kept.Sum(r => r.Names.Count(n => byName.Contains(Notepad.Normal(n)))),
            ["names_with_an_id"] = linked.Sum(r => r.NameIds.Count),
            ["names_whose_who_by_id_holds_rows"] = linked.Sum(r => r.NameIds.Count(id => holding.Contains(notepad.Resolve(id)))),
            ["whos_holding_rows"] = holding.Count,
            ["whos_named_by_id_only"] = linked.SelectMany(r => r.NameIds.Select(notepad.Resolve)).Where(id => !holding.Contains(id)).Distinct(StringComparer.Ordinal).Count(),
            ["hop_links"] = HopLinks(questions, notes, tree),
        };
    }

    /// <summary>The question's supporting paragraphs, each once.</summary>
    internal static List<string> Supporting(Musique.Question question) =>
        [.. question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The first hop, from 1 in the question's order, whose supporting paragraph is not in the first <paramref name="k"/>
    /// ranked; 0 when every hop's is there and a supporting paragraph no hop names is not; null when all are there.
    /// </summary>
    internal static int? FirstMissingHop(Musique.Question question, IReadOnlyList<string> ranked, int k)
    {
        var top = ranked.Take(k).ToHashSet(StringComparer.Ordinal);
        if (Supporting(question).All(top.Contains))
            return null;
        var byIdx = question.Paragraphs.ToDictionary(p => p.Idx);
        for (var h = 0; h < question.Decomposition.Count; h++)
            if (question.Decomposition[h].SupportIdx is { } idx && byIdx.TryGetValue(idx, out var p) && !top.Contains(Musique.Key(p)))
                return h + 1;
        return 0;
    }

    /// <summary>
    /// What a bench run tries and where its spend is kept: the searches by name (none: A to E), the cache it writes, the
    /// caches it reads and never writes, those whose spend counts towards <see cref="CardCap"/> beside its own, and the
    /// name of its results and traces.
    /// </summary>
    internal sealed record BenchRun(string Name, IReadOnlyList<string> Searches, string Cache, IReadOnlyList<string> Reads, IReadOnlyList<string> Spend);

    /// <summary>The search bench: A to E on the notes, its own cache, the notes runs' read.</summary>
    public static readonly BenchRun Bench = new("notes-bench", [], "notes-bench", ["notes"], []);

    /// <summary>D2 on the tree of a linked reading and D on its rows; the notes runs' and the search bench's caches read,
    /// and the linked reading's spend counted with this one's.</summary>
    public static readonly BenchRun Tree = new("notes-tree", ["D2", "D"], "notes-tree", ["notes", "notes-bench"], ["notes-linked"]);

    /// <summary>The searches, A to E, each ranking one with relevance off, then on.</summary>
    internal static List<IParagraphSearch> Searches(BenchNotes notes, IKnowledgeStore paragraphs, IKnowledgeStore rows) =>
    [
        new ParagraphHybrid(paragraphs),
        new RowHybrid(notes, rows, relevance: false), new RowHybrid(notes, rows, relevance: true),
        new NoteWalk(notes, relevance: false), new NoteWalk(notes, relevance: true),
        new NoteChain(notes, rows, relevance: false), new NoteChain(notes, rows, relevance: true),
        new HybridBridge(notes, paragraphs, relevance: false), new HybridBridge(notes, paragraphs, relevance: true),
    ];

    public static Task<JsonObject> RunAsync(string directory, string folder, decimal maxCost, bool probe, CancellationToken ct) =>
        RunAsync(directory, folder, maxCost, probe, Bench, ct);

    public static async Task<JsonObject> RunAsync(string directory, string folder, decimal maxCost, bool probe, BenchRun run, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var (notepad, questions) = NotesText.Read(folder);
        var notes = new BenchNotes(notepad);
        var failing = questions.Take(MusiqueSpike.Failing).Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
        var asked = probe ? [.. MusiqueNotes.ProbeQuestions.Select(i => questions[i])] : questions;

        // The row index is built after the paragraphs' and only its embedder saves from then on: each loads the vector
        // file when made and writes all it holds, so a save from the paragraphs' would drop the rows' vectors.
        await using var paragraphIndex = await BenchIndex.BuildAsync(directory, Musique.Pool(questions), ["title"], dateField: null, "musique_notes_chunks", BenchStore.Memory, ct);
        await using var rowIndex = await BenchIndex.BuildAsync(directory,
            [.. notes.Kept.Select(r => new BenchDocument(r.Id, BenchNotes.IndexText(r), new Dictionary<string, string>()))], [], dateField: null, "musique_note_rows", BenchStore.Memory, ct);

        var role = ModelRole.Read(ModelRole.Answering);
        string Cache(string name) => Path.Combine(root, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, name));
        var cacheFile = Cache(run.Cache);
        decimal Spent() => MusiqueNotes.Ledger(cacheFile) + run.Spend.Sum(c => MusiqueNotes.Ledger(Cache(c)));
        var before = Spent();
        var cap = Math.Min(maxCost, CardCap - before);
        var limit = Qa.Limit(Math.Max(cap, 0));
        var model = new MusiqueNotes.NoteCache(role.Create(limit), cacheFile, [.. run.Reads.Select(Cache)]);

        var traces = Path.Combine(root, probe ? $"{run.Name}-probe" : run.Name);
        var result = role.Describe();
        result["folder"] = folder;
        result["probe"] = probe;
        result["questions"] = asked.Count;
        result["rows_kept"] = notes.Kept.Count;
        result["paragraphs"] = notepad.Paragraphs.Count;
        result["paragraph_chunks"] = paragraphIndex.Chunks;
        result["max_cost"] = maxCost;
        result["card_spend_before"] = Math.Round(before, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        var searches = new JsonObject();
        string? stopped = null;
        var all = Searches(notes, paragraphIndex.Store, rowIndex.Store);
        if (run.Searches.Contains("D2"))
            all.Add(new TreeBrowse(notes, NoteTree.Read(folder)));
        var chosen = run.Searches.Count == 0 ? all : [.. run.Searches.Select(n => all.Single(s => s.Name == n))];
        if (run.Searches.Contains("D2"))
            result["hop_links"] = HopLinks(questions, notes, NoteTree.Read(folder));
        foreach (var search in chosen)
        {
            var rows = await Qa.AskAllAsync(Enumerable.Range(0, asked.Count).ToList(), model, Parallel, i => new JsonObject { ["id"] = asked[i].Id },
                (m, i) => AskAsync(search, notes, paragraphIndex.Store, asked[i], failing.Contains(asked[i].Id), m, ct), ct);
            searches[search.Name] = Score(rows, asked.Count);
            await WriteTracesAsync(Path.Combine(traces, search.Name), search.Name, asked, rows, notes, ct);
            stopped = rows.Select(r => (string?)r?["stopped"]).FirstOrDefault(s => s is not null);
            if (stopped is not null)
                break;
        }
        rowIndex.Embedder.Save();
        result["stopped"] = stopped;
        result["searches"] = searches;
        result["relevance"] = Relevance(searches);
        result["traces"] = traces;
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(Spent(), 4);
        if (probe)
            result["projection"] = new JsonObject
            {
                ["spent_per_question"] = Math.Round(limit.Spent / asked.Count, 5),
                ["projected_for_the_40"] = Math.Round(limit.Spent / asked.Count * questions.Count, 4),
                ["projected_for_the_rest"] = Math.Round(limit.Spent / asked.Count * (questions.Count - asked.Count), 4),
                ["rule"] = "the probe's spend per question x the questions: the probe's own replies are then read from the cache",
            };
        return result;
    }

    /// <summary>One question: the search, its first six answered, scored; the search's calls and cost apart from the answer's.</summary>
    private static async Task<JsonObject> AskAsync(IParagraphSearch search, BenchNotes notes, IKnowledgeStore paragraphs, Musique.Question question, bool isFailing,
        IAgentModel model, CancellationToken ct)
    {
        var searchModel = new MusiqueNotes.Priced(model);
        var ranking = await search.SearchAsync(question, searchModel, ct);
        var ranked = ranking.Paragraphs.Select(p => p.Paragraph).ToList();
        var chunks = new List<KnowledgeChunk>();
        foreach (var source in ranked.Take(MusiqueSpike.AnswerTop))
            chunks.Add((await paragraphs.SearchAsync(question.Text, new SearchOptions { Mode = SearchMode.Hybrid, TopK = 1, MaxPerSource = 1, Filter = new KnowledgeFilter { ["source"] = source } }, ct)).Single());
        var answerModel = new MusiqueNotes.Priced(model);
        var answer = await Musique.AnswerAsync(answerModel, question, chunks, ct);
        var supporting = Supporting(question);
        var golds = question.AnswerAliases.Prepend(question.Answer).ToList();
        var text = (string)answer["answer"]!;
        var at = supporting.Select(s => ranked.IndexOf(s) is var i and >= 0 ? (JsonNode)(i + 1) : null);
        return new JsonObject
        {
            ["id"] = question.Id,
            ["failing"] = isFailing,
            ["complete@6"] = FirstMissingHop(question, ranked, 6) is null,
            ["complete@20"] = FirstMissingHop(question, ranked, Top) is null,
            ["supporting"] = supporting.Count,
            ["found@6"] = supporting.Count(ranked.Take(6).Contains),
            ["found@20"] = supporting.Count(ranked.Take(Top).Contains),
            ["supporting_ranks"] = new JsonArray([.. at]),
            ["first_missing_hop@6"] = FirstMissingHop(question, ranked, 6),
            ["first_missing_hop@20"] = FirstMissingHop(question, ranked, Top),
            ["answer"] = text,
            ["f1"] = Math.Round(MusiqueNotes.F1(text, golds), 4),
            ["exact"] = MusiqueNotes.Exact(text, golds),
            ["insufficient"] = answer["insufficient"]?.DeepClone(),
            ["search_calls"] = searchModel.Calls,
            ["search_calls_made"] = searchModel.Made,
            ["search_cost"] = searchModel.Cost,
            ["answer_calls_made"] = answerModel.Made,
            ["answer_cost"] = answerModel.Cost,
            ["ranked"] = new JsonArray([.. ranking.Paragraphs.Select(p => (JsonNode)new JsonObject
            {
                ["paragraph"] = p.Paragraph,
                ["supporting"] = supporting.Contains(p.Paragraph),
                ["rows"] = new JsonArray([.. p.Rows.Select(r => (JsonNode)r)]),
            })]),
            ["trace"] = new JsonArray([.. ranking.Trace.Select(t => (JsonNode)t)]),
        };
    }

    /// <summary>A search's figures over the questions it ran on, the 30 hybrid fails and the 10 it passes apart, and its rows.</summary>
    internal static JsonObject Score(JsonObject?[] rows, int questions)
    {
        var done = rows.OfType<JsonObject>().Where(r => r.ContainsKey("ranked")).ToList();
        JsonObject Part(List<JsonObject> part)
        {
            var all = part.Sum(r => (int)r["supporting"]!);
            double Found(string k) => all == 0 ? 0 : Math.Round((double)part.Sum(r => (int)r[k]!) / all, 4);
            return new()
            {
                ["questions"] = part.Count,
                ["complete@6"] = part.Count(r => (bool)r["complete@6"]!),
                ["complete@20"] = part.Count(r => (bool)r["complete@20"]!),
                ["supporting_found@6"] = Found("found@6"),
                ["supporting_found@20"] = Found("found@20"),
                ["answer_f1"] = part.Count == 0 ? 0 : Math.Round(part.Average(r => (double)r["f1"]!), 4),
                ["answer_exact"] = part.Count(r => (bool)r["exact"]!),
            };
        }
        var figures = Part(done);
        figures["failing"] = Part([.. done.Where(r => (bool)r["failing"]!)]);
        figures["passing"] = Part([.. done.Where(r => !(bool)r["failing"]!)]);
        figures["not_run"] = questions - done.Count;
        figures["errors"] = rows.Count(r => r?["error"] is not null);
        figures["insufficient"] = done.Count(r => r["insufficient"]?.GetValue<bool>() == true);
        figures["search_calls_per_question"] = done.Count == 0 ? 0 : Math.Round(done.Average(r => (int)r["search_calls"]!), 2);
        figures["search_calls_made"] = done.Sum(r => (int)r["search_calls_made"]!);
        figures["search_cost_per_question"] = done.Count == 0 ? 0 : Math.Round(done.Average(r => (decimal)r["search_cost"]!), 6);
        figures["answer_calls_made"] = done.Sum(r => (int)r["answer_calls_made"]!);
        figures["answer_cost_per_question"] = done.Count == 0 ? 0 : Math.Round(done.Average(r => (decimal)r["answer_cost"]!), 6);
        foreach (var k in new[] { 6, 20 })
            figures[$"first_missing_hop@{k}"] = new JsonObject(done.Where(r => r[$"first_missing_hop@{k}"] is not null)
                .GroupBy(r => (int)r[$"first_missing_hop@{k}"]!).OrderBy(g => g.Key).Select(g => KeyValuePair.Create($"hop {g.Key}", (JsonNode?)g.Count())));
        figures["rows"] = new JsonArray([.. rows.Select(r => r?.DeepClone())]);
        return figures;
    }

    /// <summary>For each search run with relevance off and on: the questions complete at 6 and 20 that it gains and
    /// loses, the change in answer F1, and the questions whose first six change.</summary>
    internal static JsonObject Relevance(JsonObject searches)
    {
        var result = new JsonObject();
        foreach (var (name, off) in searches.ToList())
        {
            if (searches[$"{name}+rel"] is not JsonObject on || off is not JsonObject)
                continue;
            var (offRows, onRows) = (Rows(off), Rows(on));
            var change = new JsonObject();
            foreach (var k in new[] { "complete@6", "complete@20" })
            {
                change[k] = $"{off[k]} -> {on[k]}";
                change[$"{k}_gained"] = new JsonArray([.. onRows.Where(r => (bool)r.Value[k]! && offRows.TryGetValue(r.Key, out var o) && !(bool)o[k]!).Select(r => (JsonNode)r.Key)]);
                change[$"{k}_lost"] = new JsonArray([.. offRows.Where(r => (bool)r.Value[k]! && onRows.TryGetValue(r.Key, out var o) && !(bool)o[k]!).Select(r => (JsonNode)r.Key)]);
            }
            change["answer_f1"] = $"{off["answer_f1"]} -> {on["answer_f1"]}";
            change["first_six_changed"] = onRows.Count(r => offRows.TryGetValue(r.Key, out var o) && !Six(o).SequenceEqual(Six(r.Value)));
            result[name] = change;
        }
        return result;

        static Dictionary<string, JsonObject> Rows(JsonNode search) =>
            search["rows"]!.AsArray().OfType<JsonObject>().Where(r => r.ContainsKey("ranked")).ToDictionary(r => (string)r["id"]!, StringComparer.Ordinal);
        static IEnumerable<string> Six(JsonObject row) => row["ranked"]!.AsArray().Take(6).Select(p => (string)p!["paragraph"]!);
    }

    /// <summary>Each question's trace as text: the question and its hops, how the search went, its ranking with the rows
    /// that led to each paragraph, the answer and the scores.</summary>
    private static async Task WriteTracesAsync(string folder, string name, IReadOnlyList<Musique.Question> questions, JsonObject?[] rows, BenchNotes notes, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        foreach (var stale in Directory.GetFiles(folder, "*.txt"))
            File.Delete(stale);
        var paragraphs = notes.Notepad.Paragraphs;
        for (var i = 0; i < questions.Count; i++)
        {
            var (question, row) = (questions[i], rows[i]);
            var ranked = row?["ranked"]?.AsArray().Select(p => (string)p!["paragraph"]!).ToList() ?? [];
            var text = new StringBuilder();
            text.Append(CultureInfo.InvariantCulture, $"search: {name}\nquestion: {question.Text}\nid: {question.Id}\ngold: {string.Join(" | ", question.AnswerAliases.Prepend(question.Answer))}\n");
            var byIdx = question.Paragraphs.ToDictionary(p => p.Idx);
            for (var h = 0; h < question.Decomposition.Count; h++)
            {
                var hop = question.Decomposition[h];
                var where = hop.SupportIdx is { } idx && byIdx.TryGetValue(idx, out var p)
                    ? $"{Musique.Key(p)} | {p.Title} | {(ranked.IndexOf(Musique.Key(p)) is var at and >= 0 ? $"ranked {at + 1}" : "not ranked")}" : "no paragraph";
                text.Append(CultureInfo.InvariantCulture, $"hop {h + 1}: {hop.Text} -> {hop.Answer} | {where}\n");
            }
            if (row is null || !row.ContainsKey("ranked"))
            {
                text.Append(CultureInfo.InvariantCulture, $"\nnot run: {row?["stopped"] ?? row?["error"]}\n");
                await File.WriteAllTextAsync(Path.Combine(folder, $"{i + 1:00}-{question.Id}.txt"), text.ToString(), ct);
                continue;
            }
            text.Append("\nhow:\n");
            foreach (var line in row["trace"]!.AsArray())
                text.Append(CultureInfo.InvariantCulture, $"  {line}\n");
            text.Append("\nranking:\n");
            var n = 0;
            foreach (var ranking in row["ranked"]!.AsArray())
            {
                var id = (string)ranking!["paragraph"]!;
                text.Append(CultureInfo.InvariantCulture, $"{++n}. {id} | {((bool)ranking["supporting"]! ? "supporting" : "other")} | {paragraphs.GetValueOrDefault(id).Title}\n");
                foreach (var rowId in ranking["rows"]!.AsArray().Select(r => (string)r!))
                    if (notes.Row(rowId) is { } led)
                        text.Append(CultureInfo.InvariantCulture, $"   {led.Line(notes.Notepad.Who(led.WhoId).Name)}\n");
            }
            text.Append(CultureInfo.InvariantCulture, $"\nanswer over the first 6: {row["answer"]} | f1 {row["f1"]} | exact {row["exact"]}\n");
            text.Append(CultureInfo.InvariantCulture, $"complete at 6: {row["complete@6"]}, first missing hop {row["first_missing_hop@6"]?.ToString() ?? "none"}; at 20: {row["complete@20"]}, first missing hop {row["first_missing_hop@20"]?.ToString() ?? "none"}\n");
            text.Append(CultureInfo.InvariantCulture, $"search calls: {row["search_calls"]} ({row["search_calls_made"]} made), cost {row["search_cost"]}; answer cost {row["answer_cost"]}\n");
            await File.WriteAllTextAsync(Path.Combine(folder, $"{i + 1:00}-{question.Id}.txt"), text.ToString(), ct);
        }
    }
}
