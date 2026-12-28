using System.Globalization;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// FRAMES' 50 questions of <c>frames-sample.tsv</c> over their Wikipedia articles, as <c>fetch.py frames</c> writes them:
/// <see cref="QuestionsFile"/> and one plain text file per article under <see cref="ArticlesFolder"/>. Nothing is read
/// from the web; an article a question names that is not on disk fails the run. The baseline indexes every article in
/// one index, its title on its chunks, and scores the gold articles in hybrid's top 10 and 20 (one result per article),
/// then answers each question three ways: with no text, over hybrid's results and over its gold articles whole. An
/// answer matches when the expected answer, normalized, is in it as whole words; no model judges. The probe reads
/// <see cref="ProbeArticles"/> articles into the notepad and prices the reading of all of them. Every reply is cached
/// with its cost, and the cache's total is the card's spend: no call is made past <see cref="CardCap"/> of it.
/// </summary>
internal static class Frames
{
    public const string QuestionsFile = "questions.txt";

    public const string ArticlesFolder = "articles";

    /// <summary>The card's spend, baseline and probe together, at which no further call is made.</summary>
    public const decimal CardCap = 2.00m;

    public static readonly int[] Cutoffs = [10, 20];

    /// <summary>The answers over hybrid: its first 10 articles, up to three passages of each joined.</summary>
    public static readonly (int Top, int MaxPerSource) Answering = (10, 3);

    public static readonly string[] Arms = ["no_text", "hybrid", "gold"];

    /// <summary>The articles the probe reads: those whose text is nearest the set's median length.</summary>
    public const int ProbeArticles = 5;

    /// <summary>An answer asked for with no text: the model's own knowledge of Wikipedia.</summary>
    internal const string NoTextPrefix =
        "Below is a question. Please answer it from what you know. The answer to the question is a word or entity. " +
        "Answer directly without explanation.";

    internal sealed record Question(int Number, string Group, int Row, string Prompt, string Answer, string ReasoningTypes, IReadOnlyList<string> Articles);

    internal sealed record WikiArticle(string File, string Title, string Link, string Revision, string Date, string Body);

    /// <summary>The questions of <see cref="QuestionsFile"/> and every article they name; a missing article fails.</summary>
    internal static (List<Question> Questions, Dictionary<string, WikiArticle> Articles) Read(string directory)
    {
        var questions = ReadQuestions(File.ReadAllText(Checked(Path.Combine(directory, QuestionsFile))));
        var articles = new Dictionary<string, WikiArticle>(StringComparer.Ordinal);
        foreach (var file in questions.SelectMany(q => q.Articles).Distinct(StringComparer.Ordinal))
            articles[file] = ReadArticle(file, File.ReadAllText(Checked(Path.Combine(directory, ArticlesFolder, file))));
        return (questions, articles);
    }

    /// <summary>Blocks of <c>field: value</c> lines, a blank line between two questions; <c>article</c> repeats.</summary>
    internal static List<Question> ReadQuestions(string text)
    {
        var questions = new List<Question>();
        foreach (var block in text.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = block.Split('\n').Select(line => line.Split(": ", 2)).ToList();
            string One(string name) => fields.SingleOrDefault(f => f[0] == name) is [_, var value]
                ? value : throw new InvalidDataException($"{QuestionsFile}: a question without one '{name}': {block[..Math.Min(80, block.Length)]}");
            questions.Add(new Question(
                int.Parse(One("question"), CultureInfo.InvariantCulture), One("group"), int.Parse(One("row"), CultureInfo.InvariantCulture),
                One("prompt"), One("answer"), One("reasoning types"), [.. fields.Where(f => f[0] == "article").Select(f => f[1])]));
        }
        return questions;
    }

    /// <summary>An article's file: its <c>title</c>, <c>link</c>, <c>revision</c> and <c>date</c> lines, a blank line, its text.</summary>
    internal static WikiArticle ReadArticle(string file, string text)
    {
        var (head, body) = text.ReplaceLineEndings("\n").Split("\n\n", 2) is [var h, var b] ? (h, b) : throw new InvalidDataException($"{file}: no blank line after its header");
        var fields = head.Split('\n').Select(line => line.Split(": ", 2)).Where(f => f.Length == 2).ToDictionary(f => f[0], f => f[1], StringComparer.Ordinal);
        string One(string name) => fields.TryGetValue(name, out var value) ? value : throw new InvalidDataException($"{file}: no '{name}' line");
        return new WikiArticle(file, One("title"), One("link"), One("revision"), One("date"), body.Trim());
    }

    /// <summary>The normalized expected answer is in the normalized answer as whole words (<c>1066</c> in <c>in 1066</c>).</summary>
    internal static bool Matches(string answer, string expected)
    {
        var gold = Qa.Normal(expected);
        return gold.Length > 0 && $" {Qa.Normal(answer)} ".Contains($" {gold} ", StringComparison.Ordinal);
    }

    /// <summary>The questions with every gold article in <paramref name="ranked"/>'s first <paramref name="k"/>, and the share found.</summary>
    internal static (int Found, bool All) Gold(IReadOnlyList<string> ranked, IReadOnlyCollection<string> gold, int k)
    {
        var found = ranked.Take(k).Count(gold.Contains);
        return (found, found == gold.Count);
    }

    /// <summary>The articles nearest the median length, <paramref name="count"/> of them, in file name order.</summary>
    internal static List<WikiArticle> ProbeSet(IReadOnlyCollection<WikiArticle> articles, int count = ProbeArticles)
    {
        var median = articles.Select(a => a.Body.Length).Order().ElementAt(articles.Count / 2);
        return [.. articles.OrderBy(a => Math.Abs(a.Body.Length - median)).ThenBy(a => a.File, StringComparer.Ordinal).Take(count)
            .OrderBy(a => a.File, StringComparer.Ordinal)];
    }

    /// <summary>An article cut into its paragraphs at blank lines, a heading kept with the paragraph after it, each a
    /// document under the article's title.</summary>
    internal static List<BenchDocument> Paragraphs(WikiArticle article)
    {
        var blocks = new List<string>();
        var heading = "";
        foreach (var block in article.Body.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (block.StartsWith("==", StringComparison.Ordinal) && !block.Contains('\n'))
                heading += block + "\n\n";
            else
            {
                blocks.Add(heading + block);
                heading = "";
            }
        }
        return [.. blocks.Select((text, i) => new BenchDocument($"{article.File}#{i + 1}", text, new Dictionary<string, string> { ["title"] = article.Title }))];
    }

    private static (MusiqueNotes.NoteCache Model, SpendingLimit Limit, ModelRole Role, string CacheFile, decimal SpentBefore, decimal Cap) Model(string directory, decimal maxCost)
    {
        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(Path.GetDirectoryName(directory)!, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames"));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var spentBefore = MusiqueNotes.Ledger(cacheFile);
        var cap = Math.Max(0, Math.Min(maxCost, CardCap - spentBefore));
        var limit = Qa.Limit(cap);
        return (new MusiqueNotes.NoteCache(role.Create(limit, TimeSpan.FromMinutes(5)), cacheFile), limit, role, cacheFile, spentBefore, cap);
    }

    /// <summary>A request's cost at the list rates, its input counted at four characters a token and its output at
    /// <paramref name="output"/> tokens.</summary>
    internal static decimal Estimate(AgentRequest request, int output) =>
        Qa.ListCost(new TokenUsage { InputTokens = request.Messages.Sum(m => m.Content?.Length ?? 0) / 4, OutputTokens = output });

    /// <summary>The baseline: gold articles in hybrid's top 10 and 20 per group, then the three arms' answers.</summary>
    public static async Task<JsonObject> BaselineAsync(string directory, decimal maxCost, CancellationToken ct)
    {
        var (questions, articles) = Read(directory);
        await using var index = await BenchIndex.BuildAsync(directory,
            [.. articles.Values.OrderBy(a => a.File, StringComparer.Ordinal).Select(a => new BenchDocument(a.File, a.Body, new Dictionary<string, string> { ["title"] = a.Title }))],
            ["title"], dateField: null, "frames_chunks", BenchStore.Memory, ct);
        var result = new JsonObject
        {
            ["questions"] = questions.Count,
            ["by_group"] = new JsonObject([.. questions.GroupBy(q => q.Group).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))]),
            ["articles"] = articles.Count,
            ["article_characters"] = articles.Values.Sum(a => a.Body.Length),
            ["chunks"] = index.Chunks,
            ["fields_on_chunks"] = new JsonArray("title"),
            ["index_seconds"] = Math.Round(index.Took.TotalSeconds, 1),
        };

        var ranks = new Dictionary<int, List<string>>();
        foreach (var question in questions)
        {
            var found = await index.Store.SearchAsync(question.Prompt, new SearchOptions { Mode = SearchMode.Hybrid, TopK = Cutoffs[^1], MaxPerSource = 1 }, ct);
            ranks[question.Number] = [.. found.Select(Retrieval.Source)];
        }
        index.Embedder.Save();
        result["retrieval"] = GoldFound(questions, ranks);

        var hybrid = new Dictionary<int, IReadOnlyList<KnowledgeChunk>>();
        foreach (var question in questions)
            hybrid[question.Number] = await index.Store.SearchAsync(question.Prompt, new SearchOptions
            {
                Mode = SearchMode.Hybrid,
                TopK = Answering.Top,
                MaxPerSource = Answering.MaxPerSource,
                JoinPerSource = true,
            }, ct);
        var asks = Arms.SelectMany(arm => questions.Select(q => (Arm: arm, Question: q, Request: Request(arm, q, articles, hybrid[q.Number])))).ToList();

        var (model, limit, role, cacheFile, spentBefore, cap) = Model(directory, maxCost);
        foreach (var (key, value) in role.Describe())
            result[key] = value?.DeepClone();
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        var estimate = asks.Where(a => !model.Holds(a.Request)).Sum(a => Estimate(a.Request, 100));
        result["estimated_before_the_run"] = Math.Round(estimate, 4);
        if (estimate > cap)
        {
            result["stopped"] = $"the answers not yet cached are estimated at ${estimate:0.00}, over the ${cap:0.00} left of the card's ${CardCap:0.00}: no call is made";
            return result;
        }
        var asked = await Qa.AskAllAsync(asks, model, 4, a => new JsonObject { ["arm"] = a.Arm, ["question"] = a.Question.Number }, async (m, a) =>
        {
            var response = await m.GenerateAsync(a.Request, ct);
            var answer = response.Text?.Trim() ?? "";
            return new JsonObject
            {
                ["arm"] = a.Arm,
                ["question"] = a.Question.Number,
                ["group"] = a.Question.Group,
                ["prompt"] = a.Question.Prompt,
                ["expected"] = a.Question.Answer,
                ["given"] = answer,
                ["matched"] = Matches(answer, a.Question.Answer),
                ["strict"] = Qa.Strict(answer, a.Question.Answer),
                ["context_characters"] = a.Request.Messages.Sum(x => x.Content?.Length ?? 0),
                ["gold_articles_in_context"] = a.Arm switch
                {
                    "hybrid" => hybrid[a.Question.Number].Select(Retrieval.Source).Distinct(StringComparer.Ordinal).Count(a.Question.Articles.Contains),
                    "gold" => a.Question.Articles.Count,
                    _ => 0,
                },
                ["stop"] = response.StopReason.ToString(),
            };
        }, ct);
        // A call never made, once the limit stopped the run, has no row: it gets one, so it is counted as not answered.
        var rows = asked.Select((r, i) => r ?? new JsonObject { ["arm"] = asks[i].Arm, ["question"] = asks[i].Question.Number, ["not_asked"] = true }).ToList();
        var answers = new JsonObject();
        foreach (var arm in Arms)
        {
            var armRows = rows.Where((r, i) => asks[i].Arm == arm).ToList();
            answers[arm] = Scores(armRows, questions);
        }
        result["answers"] = answers;
        result["hybrid_answering"] = $"hybrid, its first {Answering.Top} articles, up to {Answering.MaxPerSource} passages of each joined";
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(MusiqueNotes.Ledger(cacheFile), 4);
        result["stopped"] = rows.Select(r => (string?)r["stopped"]).FirstOrDefault(s => s is not null);
        result["rows"] = new JsonArray([.. rows]);
        return result;
    }

    /// <summary>A question's request in an arm: no text, hybrid's results, or its gold articles whole, each under its title.</summary>
    internal static AgentRequest Request(string arm, Question question, IReadOnlyDictionary<string, WikiArticle> articles, IReadOnlyList<KnowledgeChunk> hybrid)
    {
        var text = arm switch
        {
            "no_text" => $"{NoTextPrefix}\n\nQuestion: {question.Prompt}",
            "hybrid" => $"{Qa.Prefix}\n\nQuestion: {question.Prompt}\n\nContext:\n\n{string.Join("\n\n--------------\n\n", hybrid.Select(c => c.Text))}",
            "gold" => $"{Qa.Prefix}\n\nQuestion: {question.Prompt}\n\nContext:\n\n{string.Join("\n\n--------------\n\n", question.Articles.Select(f => $"title: {articles[f].Title}\n\n{articles[f].Body}"))}",
            _ => throw new ArgumentException($"no arm '{arm}'"),
        };
        return new AgentRequest { Messages = [AgentMessage.User(text)] };
    }

    /// <summary>Per group and over all: the gold articles found in the first 10 and 20, and the questions with all of them there.</summary>
    internal static JsonObject GoldFound(IReadOnlyList<Question> questions, IReadOnlyDictionary<int, List<string>> ranks)
    {
        JsonObject Summary(IReadOnlyList<Question> group)
        {
            var summary = new JsonObject { ["questions"] = group.Count, ["gold_articles"] = group.Sum(q => q.Articles.Count) };
            foreach (var k in Cutoffs)
            {
                var scored = group.Select(q => Gold(ranks[q.Number], q.Articles, k)).ToList();
                summary[$"gold_found@{k}"] = scored.Sum(s => s.Found);
                summary[$"gold_recall@{k}"] = Math.Round(scored.Sum(s => s.Found) / (double)Math.Max(1, group.Sum(q => q.Articles.Count)), 4);
                summary[$"all_gold@{k}"] = scored.Count(s => s.All);
            }
            return summary;
        }
        var result = new JsonObject { ["all"] = Summary(questions) };
        foreach (var group in questions.GroupBy(q => q.Group))
            result[group.Key] = Summary([.. group]);
        result["per_question"] = new JsonArray([.. questions.Select(q => (JsonNode)new JsonObject
        {
            ["question"] = q.Number,
            ["group"] = q.Group,
            ["gold_ranks"] = new JsonObject([.. q.Articles.Select(a => KeyValuePair.Create(a, ranks[q.Number].IndexOf(a) is var at and >= 0 ? (JsonNode?)(at + 1) : null))]),
        })]);
        return result;
    }

    /// <summary>An arm's answers matched and strict per group and over all, and every miss with its question, expected and given answer.</summary>
    internal static JsonObject Scores(IReadOnlyList<JsonObject> rows, IReadOnlyList<Question> questions)
    {
        var answered = rows.Where(r => r.ContainsKey("given")).ToList();
        JsonObject Summary(IReadOnlyList<JsonObject> group) => new()
        {
            ["answered"] = group.Count,
            ["matched"] = group.Count(r => (bool)r["matched"]!),
            ["strict"] = group.Count(r => (bool)r["strict"]!),
        };
        var result = new JsonObject { ["all"] = Summary(answered) };
        foreach (var group in questions.Select(q => q.Group).Distinct(StringComparer.Ordinal))
            result[group] = Summary([.. answered.Where(r => (string)r["group"]! == group)]);
        result["not_answered"] = rows.Count - answered.Count;
        result["misses"] = new JsonArray([.. answered.Where(r => !(bool)r["matched"]!).Select(r => (JsonNode)new JsonObject
        {
            ["question"] = r["question"]!.DeepClone(),
            ["group"] = r["group"]!.DeepClone(),
            ["prompt"] = r["prompt"]!.DeepClone(),
            ["expected"] = r["expected"]!.DeepClone(),
            ["given"] = r["given"]!.DeepClone(),
        })]);
        return result;
    }

    /// <summary>
    /// The probe: <see cref="ProbeSet"/>'s articles read into the notepad as NNK-328's reading of entries reads MuSiQue's
    /// paragraphs (sticky, in two sessions, then the per-article step), priced, and that price per character projected
    /// over every article of the set. The step over all, a list of every entry, is not in proportion to the text and is
    /// not run here.
    /// </summary>
    public static async Task<JsonObject> ProbeAsync(string directory, decimal maxCost, CancellationToken ct)
    {
        var (_, articles) = Read(directory);
        var probe = ProbeSet(articles.Values);
        var (model, limit, role, cacheFile, spentBefore, cap) = Model(directory, maxCost);
        var result = role.Describe();
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        result["articles"] = new JsonArray([.. probe.Select(a => (JsonNode)$"{a.Title} ({a.Body.Length:N0} characters)")]);
        var paragraphs = probe.SelectMany(Paragraphs).ToList();
        var notepad = new Notepad();
        var lanes = MusiqueNotes.Lanes(MusiqueNotes.Pieces(paragraphs), 2);
        var reading = await MusiqueNotes.ReadAsync(notepad, lanes, sticky: true, model, ct, entries: true);
        result["pieces"] = lanes.Sum(l => l.Count);
        result["read"] = MusiqueNotes.Figures(notepad, reading, paragraphs.Count);
        result["entries"] = MusiqueNotes.Entries(notepad);
        decimal perArticle = 0;
        if (reading.Stopped is not null || reading.Failed > 0)
            result["stopped"] = reading.Stopped ?? $"{reading.Failed} pieces failed: no per-article step";
        else
        {
            var step = await MusiqueNotes.ClusterArticlesAsync(notepad, model, ct, 2);
            result["per_article"] = step;
            perArticle = (decimal?)step["cost"] ?? 0;
            // A failed call of the step has no cost, so the step is priced only when every call was made.
            result["stopped"] = step["stopped"]?.DeepClone()
                ?? ((int?)step["calls_failed"] is > 0 and var failed ? $"{failed} calls of the per-article step failed: nothing is projected" : null);
        }
        var (read, all) = (probe.Sum(a => a.Body.Length), articles.Values.Sum(a => a.Body.Length));
        var perCharacter = (reading.Cost + perArticle) / Math.Max(1, read);
        // A reading that stopped priced only part of the text: nothing is projected from it.
        result["projection"] = result["stopped"] is not null ? null : new JsonObject
        {
            ["characters_read"] = read,
            ["reading_and_per_article"] = Math.Round(reading.Cost + perArticle, 4),
            ["per_million_characters"] = Math.Round(perCharacter * 1_000_000, 4),
            ["articles_of_the_set"] = articles.Count,
            ["characters_of_the_set"] = all,
            ["projected_reading_and_per_article"] = Math.Round(perCharacter * all, 4),
            ["rule"] = "reading and the per-article step per character x every article of the set; the step over all, a list of every entry, is not in proportion to the text and is priced from its own calls",
        };
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(MusiqueNotes.Ledger(cacheFile), 4);
        return result;
    }

    /// <summary>The questions the notes stage reads: those hybrid answered wrong in the baseline, then three simple ones it answered right.</summary>
    public static readonly int[] NotesQuestions = [1, 3, 15, 25, 31, 32, 37, 39, 49, 41, 42, 43];

    /// <summary>The question whose articles the notes probe reads.</summary>
    public const int NotesProbeQuestion = 49;

    /// <summary>The spend of the notes stage, all its runs together, at which no further call is made.</summary>
    public const decimal NotesCap = 4.50m;

    /// <summary>Passes of the step over all, at most.</summary>
    public const int NotesPasses = 3;

    /// <summary>Merges of each step drawn for reading by hand.</summary>
    public const int NotesMergeSample = 50;

    /// <summary>The facts each question's answer needs, written by hand from its prompt, answer and articles.</summary>
    public const string FactsFile = "frames-facts.txt";

    /// <summary>Per question, the facts of <see cref="FactsFile"/>'s blocks (<c>question</c>, then a <c>fact</c> line each).</summary>
    internal static Dictionary<int, List<string>> ReadFacts(string text) =>
        text.ReplaceLineEndings("\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(block => block.Split('\n').Select(line => line.Split(": ", 2)).ToList())
            .ToDictionary(f => int.Parse(f.Single(x => x[0] == "question")[1], CultureInfo.InvariantCulture), f => f.Where(x => x[0] == "fact").Select(x => x[1]).ToList());

    /// <summary>
    /// Per question, its articles joined through a shared entry: an entry after merges that rows of two of its articles
    /// give (as their who, a name, a place or an anchor, by id), each pair of articles with the entries joining it, and
    /// whether every article is reached from every other through such pairs. Only ids are followed; no name is compared.
    /// </summary>
    internal static JsonArray Joined(Notepad notepad, IReadOnlyList<Question> questions, IReadOnlyDictionary<string, WikiArticle> articles)
    {
        var titlesOf = notepad.Rows.Where(r => r.Pruned is null).SelectMany(r => r.EntryIds.Select(notepad.Resolve).Distinct(StringComparer.Ordinal).Select(id => (Id: id, r.Title)))
            .ToLookup(x => x.Id, x => x.Title, StringComparer.Ordinal);
        return new JsonArray([.. questions.Select(q =>
        {
            var titles = q.Articles.Select(f => articles[f].Title).ToList();
            var pairs = new List<(string A, string B, List<string> By)>();
            for (var i = 0; i < titles.Count; i++)
                for (var j = i + 1; j < titles.Count; j++)
                {
                    var (a, b) = (titles[i], titles[j]);
                    var by = titlesOf.Where(g => g.Contains(a) && g.Contains(b)).Select(g => notepad.Who(g.Key)).OrderBy(w => int.Parse(w.Id.AsSpan(1), CultureInfo.InvariantCulture))
                        .Select(w => $"{w.Id} {w.Name}").ToList();
                    if (by.Count > 0)
                        pairs.Add((a, b, by));
                }
            var reached = new HashSet<string>(StringComparer.Ordinal) { titles[0] };
            while (pairs.FirstOrDefault(p => reached.Contains(p.A) != reached.Contains(p.B)) is { A: not null } edge)
                reached.Add(reached.Contains(edge.A) ? edge.B : edge.A);
            return (JsonNode)new JsonObject
            {
                ["question"] = q.Number,
                ["articles"] = titles.Count,
                ["all_joined"] = reached.Count == titles.Count,
                ["not_reached_from_the_first"] = new JsonArray([.. titles.Where(t => !reached.Contains(t)).Select(t => (JsonNode)t)]),
                ["pairs_joined"] = new JsonArray([.. pairs.Select(p => (JsonNode)$"{p.A} + {p.B}: {p.By.Count} entries ({string.Join("; ", p.By.Take(8))}{(p.By.Count > 8 ? "; ..." : "")})")]),
            };
        })]);
    }

    /// <summary>The questions as text: each with its group, prompt, answer, reasoning types, articles (title and the notes'
    /// file) and the facts written by hand, as blocks of <c>field: value</c> lines.</summary>
    internal static string QuestionsText(IReadOnlyList<Question> questions, IReadOnlyDictionary<string, WikiArticle> articles, IReadOnlyDictionary<int, List<string>> facts)
    {
        var files = NotesText.Files(articles.Values.Select(a => a.Title));
        var text = new NotesText.Block();
        foreach (var q in questions)
        {
            text.Add("question", q.Number.ToString(CultureInfo.InvariantCulture)).Add("group", q.Group).Add("prompt", q.Prompt).Add("answer", q.Answer).Add("reasoning types", q.ReasoningTypes);
            foreach (var file in q.Articles)
                text.Add("article", $"{articles[file].Title} | {files[articles[file].Title]}");
            foreach (var fact in facts.GetValueOrDefault(q.Number) ?? [])
                text.Add("fact", fact);
            text.End();
        }
        return text.ToString();
    }

    /// <summary>
    /// The notepad on full articles: the articles of <see cref="NotesQuestions"/> (<c>twelve</c>, in eight sessions) or of
    /// <see cref="NotesProbeQuestion"/> (<c>probe</c>, in two) cut into paragraphs and read as NNK-328 reads MuSiQue
    /// (entries, sticky, no known entry shown), then the end of reading, the model's: per article, then over all by name
    /// in up to <see cref="NotesPasses"/> passes. The notes are written as text to <paramref name="folder"/> with the
    /// questions and their facts (<see cref="FactsFile"/>) and the row tree by entry ids. Replies are cached in their own
    /// file (<c>frames-notes</c>), the baseline's served too, and its spend counts towards <see cref="NotesCap"/>. No search
    /// and no answer is run.
    /// </summary>
    public static async Task<JsonObject> NotesAsync(string directory, string stage, string folder, decimal maxCost, CancellationToken ct)
    {
        if (stage is not ("probe" or "twelve"))
            throw new ArgumentException($"frames notes runs probe or twelve, not '{stage}'");
        var (all, articles) = Read(directory);
        var questions = stage == "probe"
            ? all.Where(q => q.Number == NotesProbeQuestion).ToList()
            : [.. NotesQuestions.Select(n => all.Single(q => q.Number == n))];
        var read = questions.SelectMany(q => q.Articles).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(f => articles[f]).ToList();
        var facts = ReadFacts(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, FactsFile)));

        var role = ModelRole.Read(ModelRole.Answering);
        var cacheDirectory = Path.Combine(Path.GetDirectoryName(directory)!, "cache");
        var cacheFile = Path.Combine(cacheDirectory, MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames-notes"));
        var baseline = Path.Combine(cacheDirectory, MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames"));
        Directory.CreateDirectory(cacheDirectory);
        var spentBefore = MusiqueNotes.Ledger(cacheFile);
        var cap = Math.Max(0, Math.Min(maxCost, NotesCap - spentBefore));
        var limit = Qa.Limit(cap);
        var model = new MusiqueNotes.NoteCache(role.Create(limit, TimeSpan.FromMinutes(5)), cacheFile, baseline);
        var result = role.Describe();
        result["stage"] = stage;
        result["questions"] = new JsonArray([.. questions.Select(q => (JsonNode)q.Number)]);
        result["articles"] = read.Count;
        result["article_characters"] = read.Sum(a => a.Body.Length);
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);

        var paragraphs = read.SelectMany(Paragraphs).ToList();
        var notepad = new Notepad();
        var lanes = MusiqueNotes.Lanes(MusiqueNotes.Pieces(paragraphs), stage == "probe" ? 2 : 8);
        var reading = await MusiqueNotes.ReadAsync(notepad, lanes, sticky: true, model, ct, entries: true);
        result["pieces"] = lanes.Sum(l => l.Count);
        result["read"] = MusiqueNotes.Figures(notepad, reading, paragraphs.Count);
        var withRow = notepad.Rows.Select(r => r.Paragraph).ToHashSet(StringComparer.Ordinal);
        result["paragraphs_with_no_row"] = new JsonArray([.. paragraphs.Where(p => !withRow.Contains(p.Source))
            .Select(p => (JsonNode)$"{p.Source} | {p.Body.ReplaceLineEndings(" / ")[..Math.Min(160, p.Body.ReplaceLineEndings(" / ").Length)]}")]);
        var asRead = notepad.Whos.OrderBy(w => int.Parse(w.Id.AsSpan(1), CultureInfo.InvariantCulture)).ToList();
        result["entries_as_read"] = MusiqueNotes.EntriesAsRead(notepad, asRead);
        result["relative"] = MusiqueNotes.Relative(notepad);
        if (reading.Stopped is not null || reading.Failed > 0)
            result["stopped"] = reading.Stopped ?? $"{reading.Failed} pieces failed: no end of reading";
        else
        {
            // A pass shows every entry left and may write up to AllOutputTokens, as may an article of a thousand entries:
            // thirty minutes a call.
            var longCalls = new MusiqueNotes.NoteCache(role.Create(limit, TimeSpan.FromMinutes(30)), cacheFile, baseline);
            var perArticle = await MusiqueNotes.ClusterArticlesAsync(notepad, longCalls, ct, stage == "probe" ? 2 : 8, MusiqueNotes.AllOutputTokens);
            result["per_article"] = perArticle;
            if (perArticle["stopped"] is null && (int)perArticle["calls_failed"]! > 0)
                perArticle["stopped"] = $"{(int)perArticle["calls_failed"]!} calls of the per-article step failed: no step over all";
            if (perArticle["stopped"] is null)
            {
                var overAll = await MusiqueNotes.ClusterAllAsync(notepad, longCalls, ct, passes: NotesPasses);
                result["over_all"] = overAll;
                if (overAll["stopped"] is null && overAll["errors"]!.AsArray().Count > 0)
                    overAll["stopped"] = $"{overAll["errors"]!.AsArray().Count} calls of the step over all failed: the notes are not written";
                result["stopped"] = overAll["stopped"]?.DeepClone();
            }
            else
                result["stopped"] = perArticle["stopped"]!.DeepClone();
            result["merges_to_read"] = new JsonObject
            {
                ["per_article"] = MusiqueNotes.EntryMergesToRead(notepad, NotesMergeSample, "article"),
                ["over_all"] = MusiqueNotes.EntryMergesToRead(notepad, NotesMergeSample, [.. Enumerable.Range(1, NotesPasses).Select(MusiqueNotes.AllHow)]),
            };
            var relevance = MusiqueNotes.Relevance(notepad);
            result["named_in_most_articles"] = new JsonArray([.. relevance.Take(15).Select(x => (JsonNode)$"{x.Who.Id} {x.Who.Name} ({x.Who.Type}): {x.Articles} articles, {x.Rows} rows")]);
            result["relevance"] = new JsonArray([.. relevance.Where(x => x.Articles > 1).Select(x => (JsonNode)$"{x.Who.Id} {x.Who.Name}: {x.Articles} articles, {x.Rows} rows")]);
            // A step over all stopped by the spending limit after a pass leaves notes of the passes made: written, and said.
            if (result["stopped"] is null || result["over_all"] is JsonObject { } made && (int)made["passes"]! > 1 && made["errors"]!.AsArray().Count == 0)
            {
                result["written_after_a_stop"] = result["stopped"] is not null;
                await NotesText.WriteAsync(folder, notepad, [], ct);
                await File.WriteAllTextAsync(Path.Combine(folder, NotesText.QuestionsFile), QuestionsText(questions, articles, facts), ct);
                var tree = RowTree.Build(notepad, byId: true);
                await tree.WriteAsync(folder, ct);
                var written = await File.ReadAllTextAsync(Path.Combine(folder, RowTree.FileName), ct);
                await RowTree.Read(folder).WriteAsync(folder, ct);
                if (await File.ReadAllTextAsync(Path.Combine(folder, RowTree.FileName), ct) != written)
                    throw new InvalidDataException($"{RowTree.FileName} read back and written again is not the same");
                result["tree"] = tree.Shape();
                result["joined"] = Joined(notepad, questions, articles);
                result["folder"] = folder;
            }
        }
        result["entries"] = new JsonArray([.. asRead.Select(w => (JsonNode)$"{MusiqueNotes.AsRead(w)} | {w.Paragraph}{(w.MergedInto is null ? "" : $" | into {notepad.Resolve(w.Id)}")}")]);
        var cost = reading.Cost + ((decimal?)result["per_article"]?["cost"] ?? 0);
        var perCharacter = cost / Math.Max(1, read.Sum(a => a.Body.Length));
        var twelve = NotesQuestions.SelectMany(n => all.Single(q => q.Number == n).Articles).Distinct(StringComparer.Ordinal).Sum(f => articles[f].Body.Length);
        result["projection"] = stage != "probe" ? null : new JsonObject
        {
            ["reading_and_per_article"] = Math.Round(cost, 4),
            ["per_million_characters"] = Math.Round(perCharacter * 1_000_000, 4),
            ["characters_of_the_twelve"] = twelve,
            ["projected_reading_and_per_article"] = Math.Round(perCharacter * twelve, 4),
            ["rule"] = "reading and the per-article step per character x the twelve questions' articles; the step over all is priced from its own calls",
        };
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["card_spend_after"] = Math.Round(MusiqueNotes.Ledger(cacheFile), 4);
        return result;
    }

    private static string Checked(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > 64L * 1024 * 1024 || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"{file} is missing, a link, or over 64 MB: fetch.py frames writes it");
        return file;
    }
}
