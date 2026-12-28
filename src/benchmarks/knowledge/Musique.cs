using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Knowledge;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// MuSiQue's dev sample (<see cref="SampleFile"/>), as <c>fetch.py musique</c> fetches the sets. Each sampled question's
/// paragraphs are pooled into one corpus, a paragraph that several questions share indexed once, under a key made from
/// its title and text, with its title on its chunks. Retrieval scores the share of each question's supporting
/// paragraphs in the top 5, 10 and 20 (one result per paragraph) in each search mode, with no model call. Answers put
/// the top results in the harness's QA prompt and are written as MuSiQue's evaluation script reads them; the
/// unanswerable questions of MuSiQue-Full, over a corpus pooled from their own paragraphs, count the answers that say
/// the information is insufficient.
/// </summary>
internal static class Musique
{
    public const string AnswerableFile = "musique_ans_v1.0_dev.jsonl";

    public const string FullFile = "musique_full_v1.0_dev.jsonl";

    /// <summary>The sample's question ids, beside the harness, with the seed and the line that drew them.</summary>
    public const string SampleFile = "musique-sample.txt";

    public static readonly int[] Cutoffs = [5, 10, 20];

    /// <summary>The setting the answers are given with: the MultiHop-RAG one, unchanged.</summary>
    public static readonly (SearchMode Mode, int Top, int MaxPerSource, bool Join) Answering = (SearchMode.Sparse, 6, 3, true);

    private const long MaxBytes = 128L * 1024 * 1024;

    internal sealed record Paragraph(
        int Idx,
        string Title,
        [property: JsonPropertyName("paragraph_text")] string Text,
        [property: JsonPropertyName("is_supporting")] bool IsSupporting);

    /// <summary>One hop: its question, where <c>#1</c> stands for the first hop's answer, its answer and its supporting paragraph.</summary>
    internal sealed record Hop(
        [property: JsonPropertyName("question")] string Text,
        string Answer,
        [property: JsonPropertyName("paragraph_support_idx")] int? SupportIdx);

    internal sealed record Question(
        string Id,
        IReadOnlyList<Paragraph> Paragraphs,
        [property: JsonPropertyName("question")] string Text,
        string Answer,
        [property: JsonPropertyName("answer_aliases")] IReadOnlyList<string> AnswerAliases,
        bool Answerable)
    {
        /// <summary>The number of hops, from the id's prefix (<c>2hop__…</c>, <c>3hop1__…</c>).</summary>
        public string Hops => Id[..4];

        /// <summary>The single-hop questions it was composed from, in order.</summary>
        [JsonPropertyName("question_decomposition")]
        public IReadOnlyList<Hop> Decomposition { get; init; } = [];

        /// <summary>The line it was read from, written again unchanged as the sample's ground truth.</summary>
        [JsonIgnore]
        public string Line { get; init; } = "";
    }

    /// <summary>A paragraph's source id: its title and text hashed, so the same paragraph in two questions is one document.</summary>
    internal static string Key(Paragraph paragraph) =>
        "musique:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{paragraph.Title}\n{paragraph.Text}")))[..16];

    /// <summary>The tag and search spike's 40 question ids, drawn from the sample, with the seed and the rule that drew them.</summary>
    public const string SpikeSampleFile = "musique-spike-sample.txt";

    /// <summary>A sample's ids, in the order drawn.</summary>
    internal static IReadOnlyList<string> SampleIds(string file = SampleFile) =>
        [.. File.ReadLines(Path.Combine(AppContext.BaseDirectory, file)).Where(l => l.Length > 0 && !l.StartsWith('#'))];

    /// <summary>The sampled questions of a set, in the sample's order; <paramref name="answerable"/> picks MuSiQue-Full's twin.</summary>
    internal static List<Question> Read(string file, IReadOnlyList<string> ids, bool answerable)
    {
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, Question>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Checked(file)))
        {
            if (line.Length == 0)
                continue;
            var question = JsonSerializer.Deserialize<Question>(line, Json)! with { Line = line };
            if (question.Answerable == answerable && wanted.Contains(question.Id))
                found[question.Id] = question;
        }
        var missing = ids.Where(id => !found.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new InvalidDataException($"{file}: {missing.Count} sampled ids missing, the first {missing[0]}");
        return [.. ids.Select(id => found[id])];
    }

    /// <summary>Every question's paragraphs as documents, each paragraph once.</summary>
    internal static List<BenchDocument> Pool(IEnumerable<Question> questions) =>
        [.. questions.SelectMany(q => q.Paragraphs).DistinctBy(Key)
            .Select(p => new BenchDocument(Key(p), p.Text, new Dictionary<string, string> { ["title"] = p.Title }))];

    /// <summary>The share of <paramref name="supporting"/> in the first <paramref name="k"/> of <paramref name="ranked"/>.</summary>
    internal static double Recall(IReadOnlyList<string> ranked, IReadOnlySet<string> supporting, int k) =>
        supporting.Count == 0 ? 0 : (double)ranked.Take(k).Distinct(StringComparer.Ordinal).Count(supporting.Contains) / supporting.Count;

    /// <summary>The harness's prompt asks for these words when the context can't answer; such an answer is written as not answerable.</summary>
    internal static bool Insufficient(string answer) => Qa.Normal(answer) == "insufficient information";

    public static async Task<JsonObject> RetrievalAsync(string directory, BenchStore where, CancellationToken ct)
    {
        var questions = Read(Path.Combine(directory, AnswerableFile), SampleIds(), answerable: true);
        await using var index = await BuildAsync(directory, questions, "musique_chunks", where, ct);
        var byMode = new JsonObject();
        var perQuery = new JsonArray();
        foreach (var mode in Retrieval.Modes)
        {
            var rows = new List<(string Hops, double[] Recall, bool[] All)>();
            foreach (var question in questions)
            {
                ct.ThrowIfCancellationRequested();
                var found = await index.Store.SearchAsync(question.Text, new SearchOptions { Mode = mode, TopK = Cutoffs[^1], MaxPerSource = 1 }, ct);
                var ranked = found.Select(Retrieval.Source).ToList();
                var supporting = question.Paragraphs.Where(p => p.IsSupporting).Select(Key).ToHashSet(StringComparer.Ordinal);
                rows.Add((question.Hops, [.. Cutoffs.Select(k => Recall(ranked, supporting, k))], [.. Cutoffs.Select(k => Recall(ranked, supporting, k) == 1)]));
                perQuery.Add(new JsonObject
                {
                    ["mode"] = mode.ToString(),
                    ["id"] = question.Id,
                    ["supporting_ranks"] = new JsonArray([.. supporting.Select(s => ranked.IndexOf(s) is var at and >= 0 ? (JsonNode?)(at + 1) : null)]),
                });
            }
            index.Embedder.Save();
            var summary = Summary(rows);
            var byHops = new JsonObject();
            foreach (var group in rows.GroupBy(r => r.Hops).OrderBy(g => g.Key, StringComparer.Ordinal))
                byHops[group.Key] = Summary([.. group]);
            summary["by_hops"] = byHops;
            byMode[mode.ToString()] = summary;
        }
        var result = Describe(index, where, questions);
        result["by_mode"] = byMode;
        result["queries"] = perQuery;
        return result;
    }

    private static JsonObject Summary(IReadOnlyList<(string Hops, double[] Recall, bool[] All)> rows)
    {
        var summary = new JsonObject { ["questions"] = rows.Count };
        for (var i = 0; i < Cutoffs.Length; i++)
            summary[$"supporting_recall@{Cutoffs[i]}"] = Math.Round(rows.Average(r => r.Recall[i]), 4);
        for (var i = 0; i < Cutoffs.Length; i++)
            summary[$"all_supporting@{Cutoffs[i]}"] = Math.Round(rows.Average(r => r.All[i] ? 1.0 : 0), 4);
        return summary;
    }

    /// <summary>
    /// Answers on MuSiQue-Ans's sample. Besides the results, writes the predictions and the sample's own lines of the
    /// set (unchanged, in the same order) for MuSiQue's <c>evaluate_v1.0.py</c>; a prediction's supporting paragraphs
    /// are those of the question's own in its context.
    /// </summary>
    public static async Task<JsonObject> AnswersAsync(string directory, decimal maxCost, string predictions, string gold, CancellationToken ct)
    {
        var questions = Read(Path.Combine(directory, AnswerableFile), SampleIds(), answerable: true);
        await using var index = await BuildAsync(directory, questions, "musique_chunks", BenchStore.Memory, ct);
        var asked = await AskAsync(index, questions, maxCost, ct);
        var answered = asked.Answered;
        await File.WriteAllLinesAsync(predictions, asked.Rows.Select((row, i) => Prediction(questions[i], row)), ct);
        await File.WriteAllLinesAsync(gold, questions.Select(q => q.Line), ct);

        var result = Describe(index, BenchStore.Memory, questions);
        result["answered"] = answered.Count;
        result["insufficient"] = Share(answered, r => (bool)r["insufficient"]!);
        result["all_supporting_in_context"] = Share(answered, r => (bool)r["all_supporting_in_context"]!);
        asked.Describe(result);
        return result;
    }

    /// <summary>A question's line for MuSiQue's script, from its answered row; an empty answer when there is none.</summary>
    internal static string Prediction(Question question, JsonObject? row) => new JsonObject
    {
        ["id"] = question.Id,
        ["predicted_answer"] = (string?)row?["answer"] ?? "",
        ["predicted_support_idxs"] = row?["support_idxs"]?.DeepClone() ?? new JsonArray(),
        ["predicted_answerable"] = row?["answer"] is { } a && !Insufficient((string)a!),
    }.ToJsonString();

    /// <summary>
    /// Whether the pool holds every supporting paragraph of <paramref name="answerable"/> that its unanswerable twin
    /// lacks (one to three of them), so the pool can answer the twin.
    /// </summary>
    internal static bool MissingInPool(Question answerable, Question unanswerable, IReadOnlySet<string> pooled)
    {
        var own = unanswerable.Paragraphs.Select(Key).ToHashSet(StringComparer.Ordinal);
        var missing = answerable.Paragraphs.Where(p => p.IsSupporting).Select(Key).Where(k => !own.Contains(k)).ToList();
        return missing.Count > 0 && missing.All(pooled.Contains);
    }

    /// <summary>
    /// MuSiQue-Full's unanswerable twins of the sample, over a corpus of their own paragraphs: the share answered
    /// as insufficient information. A question whose missing supporting paragraphs other questions brought into the
    /// pool, every one of them, is counted apart, since the pool can answer it.
    /// </summary>
    public static async Task<JsonObject> UnanswerableAsync(string directory, decimal maxCost, CancellationToken ct)
    {
        var ids = SampleIds();
        var questions = Read(Path.Combine(directory, FullFile), ids, answerable: false);
        var answerable = Read(Path.Combine(directory, AnswerableFile), ids, answerable: true).ToDictionary(q => q.Id, StringComparer.Ordinal);
        var pooled = Pool(questions).Select(d => d.Source).ToHashSet(StringComparer.Ordinal);
        await using var index = await BuildAsync(directory, questions, "musique_unanswerable_chunks", BenchStore.Memory, ct);
        var asked = await AskAsync(index, questions, maxCost, ct);
        foreach (var row in asked.Answered)
        {
            var id = (string)row["id"]!;
            row["missing_supporting_in_pool"] = MissingInPool(answerable[id], questions.First(q => q.Id == id), pooled);
        }
        var answered = asked.Answered;
        var clean = answered.Where(r => !(bool)r["missing_supporting_in_pool"]!).ToList();
        var result = Describe(index, BenchStore.Memory, questions);
        result["answered"] = answered.Count;
        result["insufficient"] = Share(answered, r => (bool)r["insufficient"]!);
        result["missing_supporting_in_pool"] = answered.Count - clean.Count;
        result["insufficient_where_the_pool_lacks_it"] = Share(clean, r => (bool)r["insufficient"]!);
        asked.Describe(result);
        return result;
    }

    private static Task<Qa.Asked> AskAsync(BenchIndex index, List<Question> questions, decimal maxCost, CancellationToken ct) =>
        Qa.AskAllAsync(questions, maxCost, q => new JsonObject { ["id"] = q.Id }, async (model, question) =>
        {
            var top = await index.Store.SearchAsync(question.Text, new SearchOptions
            {
                Mode = Answering.Mode,
                TopK = Answering.Top,
                MaxPerSource = Answering.MaxPerSource,
                JoinPerSource = Answering.Join,
            }, ct);
            return await AnswerAsync(model, question, top, ct);
        }, ct);

    /// <summary>One question asked over the results given, in the harness's prompt, and the row kept of it.</summary>
    internal static async Task<JsonObject> AnswerAsync(IAgentModel model, Question question, IReadOnlyList<KnowledgeChunk> top, CancellationToken ct)
    {
        var (answer, response) = await Qa.AskAsync(model, question.Text, string.Join("\n\n--------------\n\n", top.Select(c => c.Text)), ct);
        var own = question.Paragraphs.ToDictionary(Key, p => p, StringComparer.Ordinal);
        var inContext = top.Select(Retrieval.Source).Where(own.ContainsKey).Select(k => own[k]).ToList();
        var supporting = question.Paragraphs.Where(p => p.IsSupporting).ToList();
        return new JsonObject
        {
            ["id"] = question.Id,
            ["question"] = question.Text,
            ["gold"] = question.Answer,
            ["answer"] = answer,
            ["insufficient"] = Insufficient(answer),
            ["support_idxs"] = new JsonArray([.. inContext.Select(p => (JsonNode)p.Idx)]),
            ["all_supporting_in_context"] = supporting.Count > 0 && supporting.All(inContext.Contains),
            ["stop"] = response.StopReason.ToString(),
            ["context"] = new JsonArray([.. top.Select(c => (JsonNode)Retrieval.Source(c))]),
        };
    }

    private static Task<BenchIndex> BuildAsync(string directory, List<Question> questions, string table, BenchStore where, CancellationToken ct) =>
        BenchIndex.BuildAsync(directory, Pool(questions), ["title"], dateField: null, table, where, ct);

    private static JsonObject Describe(BenchIndex index, BenchStore where, List<Question> questions) => new()
    {
        ["store"] = where.ToString().ToLowerInvariant(),
        ["sample"] = questions.Count,
        ["paragraphs"] = Pool(questions).Count,
        ["chunks"] = index.Chunks,
        ["max_chunk_chars"] = index.MaxChunkChars,
        ["fields_on_chunks"] = new JsonArray("title"),
        ["index_seconds"] = Math.Round(index.Took.TotalSeconds, 1),
    };

    internal static double Share(IReadOnlyList<JsonObject> rows, Func<JsonObject, bool> test) =>
        rows.Count == 0 ? 0 : Math.Round(rows.Count(test) / (double)rows.Count, 4);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static string Checked(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > MaxBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"{file} is missing, a link, or over {MaxBytes} bytes");
        return file;
    }
}
