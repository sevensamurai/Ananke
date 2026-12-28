using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Tools;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The tag and search spike's 40 questions (<see cref="Musique.SpikeSampleFile"/>), or the whole sample of 300
/// (<see cref="Musique.SampleFile"/>), over the pool of the 300, in three arms: one search then the answer, on the answering role's model (<see cref="ModelRole.Answering"/>) and on the agent
/// role's (<see cref="ModelRole.Agent"/>); and the agent, the agent role's model holding
/// <see cref="KnowledgeSearchTool"/>, searching again with what it read, at most <see cref="MaxSearches"/> times. Every
/// search is hybrid, one result per paragraph, its first <see cref="Results"/> of a top 20, so one query gives every arm
/// the same paragraphs. Each answer is checked against what the searches returned: a search that names a person,
/// place, organisation, titled work or date that neither the question nor an earlier result names, and an answer that
/// no returned paragraph holds, flag the question (<see cref="UnseenNames"/>, <see cref="AnswerUnseen"/>).
/// </summary>
internal static partial class MusiqueAgent
{
    /// <summary>The arms, as the results and the predictions' file names name them.</summary>
    public static readonly string[] Arms = [OneSearchAnswering, OneSearchAgentModel, Agent];

    public const string OneSearchAnswering = "one_search_answering_model";

    public const string OneSearchAgentModel = "one_search_agent_model";

    public const string Agent = "agent";

    /// <summary>At most this many searches a question.</summary>
    public const int MaxSearches = 6;

    /// <summary>Paragraphs a search returns.</summary>
    public const int Results = 6;

    private const int Parallel = 4;

    private static readonly SearchOptions Search = new() { Mode = SearchMode.Hybrid, TopK = Results, MaxPerSource = 1 };

    private const string ToolDescription =
        "Search a collection of Wikipedia paragraphs. Returns the six paragraphs that best match the query, each under its title.";

    private const string SystemPrompt =
        "You answer a question by searching a collection of Wikipedia paragraphs with the search_knowledge tool. Use only " +
        "the question and the paragraphs your searches return, never what you know otherwise: a search may name only " +
        "people, places, organisations, titled works and dates that the question or a paragraph already returned names. " +
        "When a paragraph names the next thing to look up, search again with it. You may search at most 6 times. The " +
        "answer to the question is a word or entity. If the paragraphs returned do not give the answer, respond " +
        "'Insufficient Information'. When you answer, answer directly without explanation.";

    // Capitalised at the start of a question or a query, and never a name.
    private static readonly HashSet<string> NotNames = new(
        ["a", "an", "the", "and", "or", "of", "in", "on", "at", "to", "for", "from", "by", "with", "as", "is", "was", "are",
         "were", "be", "been", "did", "does", "do", "has", "have", "had", "who", "whom", "whose", "what", "when", "where",
         "which", "why", "how", "that", "this", "these", "those", "it", "its", "he", "she", "they", "his", "her", "their",
         "if", "not", "no"], StringComparer.Ordinal);

    /// <summary>
    /// The words of a search that stand for names: those that begin with a capital letter or hold a digit, lower-cased,
    /// apart from a few words a sentence starts with (<c>Who</c>, <c>The</c>). Lower-case words (spouse, born) are never
    /// names.
    /// </summary>
    internal static IEnumerable<string> NameWords(string text) =>
        Word().Matches(text).Select(m => m.Value)
            .Where(w => char.IsUpper(w[0]) || w.Any(char.IsDigit))
            .Select(w => w.ToLowerInvariant())
            .Where(w => !NotNames.Contains(w))
            .Distinct(StringComparer.Ordinal);

    /// <summary>The name words of <paramref name="query"/> that are in neither the question nor any text seen before it.</summary>
    internal static List<string> UnseenNames(string query, string question, IEnumerable<string> seen)
    {
        var known = Word().Matches(string.Join('\n', [question, .. seen])).Select(m => m.Value.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        return [.. NameWords(query).Where(w => !known.Contains(w))];
    }

    /// <summary>Whether an answer, other than <c>Insufficient Information</c>, is in none of the returned paragraphs, its
    /// words in order, whatever their case or punctuation.</summary>
    internal static bool AnswerUnseen(string answer, IEnumerable<string> returned) =>
        !Musique.Insufficient(answer) && Qa.Normal(answer) is { Length: > 0 } words
        && !returned.Any(text => $" {Qa.Normal(text)} ".Contains($" {words} ", StringComparison.Ordinal));

    /// <summary>
    /// A store that holds a question's searches to a number, records each with what it returned, and gives a search's
    /// first <see cref="SearchOptions.TopK"/> of a top 20, so the same query returns the same paragraphs whatever the
    /// number asked for.
    /// </summary>
    internal sealed class RecordingStore(IKnowledgeStore inner, int maxSearches) : IKnowledgeStore
    {
        private readonly Lock _lock = new();
        private readonly List<(string Query, IReadOnlyList<KnowledgeChunk> Returned)> _searches = [];

        public IReadOnlyList<(string Query, IReadOnlyList<KnowledgeChunk> Returned)> Searches
        {
            get { lock (_lock) return [.. _searches]; }
        }

        public async Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(string query, SearchOptions? options = null, CancellationToken ct = default)
        {
            options ??= Search;
            int at;
            lock (_lock)
            {
                if (_searches.Count >= maxSearches)
                    throw new InvalidOperationException($"The limit of {maxSearches} searches for this question is reached; answer with what you have.");
                at = _searches.Count;
                _searches.Add((query, []));
            }
            IReadOnlyList<KnowledgeChunk> returned = [.. (await inner.SearchAsync(query, options with { TopK = Musique.Cutoffs[^1] }, ct)).Take(options.TopK)];
            lock (_lock)
                _searches[at] = (query, returned);
            return returned;
        }

        public Task UpsertAsync(IEnumerable<KnowledgeDocument> documents, CancellationToken ct = default) =>
            throw new NotSupportedException("the agent only searches");

        public Task DeleteAsync(KnowledgeFilter filter, CancellationToken ct = default) =>
            throw new NotSupportedException("the agent only searches");
    }

    /// <summary>The agent's answer, held to a JSON schema once its searches are done.</summary>
    internal sealed record AgentAnswer(
        [property: Description("The answer alone, a word or entity with no explanation, or 'Insufficient Information' when the paragraphs returned do not give it.")]
        string Answer);

    /// <summary>The ids of the questions asked, in their file's order: the spike's 40, or with <paramref name="wholeSample"/>
    /// the 300; only the <paramref name="first"/> of them when given.</summary>
    internal static IReadOnlyList<string> QuestionIds(bool wholeSample, int? first)
    {
        var ids = Musique.SampleIds(wholeSample ? Musique.SampleFile : Musique.SpikeSampleFile);
        return [.. ids.Take(first ?? ids.Count)];
    }

    /// <summary>An arm's answered rows in an earlier run's results, by question id; none when there is no earlier run.</summary>
    internal static Dictionary<string, JsonObject> Answered(JsonObject? earlier, string arm) =>
        earlier is null ? [] : earlier["arms"]![arm]!["rows"]!.AsArray().OfType<JsonObject>().Where(r => r.ContainsKey("answer"))
            .ToDictionary(r => (string)r["id"]!, r => r.DeepClone().AsObject(), StringComparer.Ordinal);

    /// <summary>Refuses to complete an earlier run over questions that leave out some it answered: its results are
    /// overwritten, so those answers would be lost.</summary>
    internal static void CheckKeepsAnswers(JsonObject earlier, IReadOnlyList<string> ids)
    {
        var left = Arms.SelectMany(arm => Answered(earlier, arm).Keys).Except(ids, StringComparer.Ordinal).Count();
        if (left > 0)
            throw new InvalidOperationException($"the run to complete answered {left} questions that this one leaves out; give it that run's own --whole-sample and [first n]");
    }

    /// <summary>Asks the questions in each arm; with <paramref name="earlier"/>, a run's results, only those it has no
    /// answer for, its own answers kept and its spend added to this one's.</summary>
    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, bool wholeSample, JsonObject? earlier, int? first, Func<string, string> predictions, string gold, CancellationToken ct)
    {
        var all = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), Musique.SampleIds(), answerable: true);
        var byId = all.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var ids = QuestionIds(wholeSample, first);
        if (earlier is not null)
            CheckKeepsAnswers(earlier, ids);
        var questions = ids.Select(id => byId[id]).ToList();
        await using var index = await BenchIndex.BuildAsync(directory, Musique.Pool(all), ["title"], dateField: null, "musique_chunks", BenchStore.Memory, ct);

        var answering = ModelRole.Read(ModelRole.Answering);
        var agent = ModelRole.Read(ModelRole.Agent);
        if (earlier is not null && !(JsonNode.DeepEquals(earlier["answering_model"], answering.Describe()) && JsonNode.DeepEquals(earlier["agent_model"], agent.Describe())))
            throw new InvalidOperationException("the run to complete was asked of other models");
        var limit = Qa.Limit(maxCost);
        var models = new Dictionary<string, IAgentModel>(StringComparer.Ordinal)
        {
            [OneSearchAnswering] = answering.Create(limit),
            [OneSearchAgentModel] = agent.Create(limit),
            [Agent] = agent.Create(limit),
        };

        var arms = new JsonObject();
        foreach (var arm in Arms)
        {
            var answers = Answered(earlier, arm);
            List<Musique.Question> unanswered = [.. questions.Where(q => !answers.ContainsKey(q.Id))];
            var asked = await Qa.AskAllAsync(unanswered, models[arm], Parallel, q => new JsonObject { ["id"] = q.Id },
                (model, question) => AskAsync(index.Store, model, arm, question, ct), ct);
            foreach (var (question, row) in unanswered.Zip(asked))
            {
                if (row is not null)
                    answers[question.Id] = row;
            }
            var rows = questions.Select(q => answers.GetValueOrDefault(q.Id)).ToList();
            index.Embedder.Save();
            foreach (var row in rows.OfType<JsonObject>())
                row["arm"] = arm;
            await File.WriteAllLinesAsync(predictions(arm), questions.Select((q, i) => Musique.Prediction(q, rows[i])), ct);
            // The same, a flagged question's answer left empty, so the script counts it wrong.
            await File.WriteAllLinesAsync(predictions(arm + "-flagged-wrong"), questions.Select((q, i) =>
                Musique.Prediction(q, rows[i] is { } row && (bool?)row["flagged"] == true ? new JsonObject { ["answer"] = "" } : rows[i])), ct);
            var answered = rows.OfType<JsonObject>().Where(r => r.ContainsKey("answer")).ToList();
            var figures = Figures(answered);
            figures["by_hops"] = new JsonObject(answered.GroupBy(r => ((string)r["id"]!)[..4]).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)Figures([.. g]))));
            figures["failed"] = rows.Count(r => r is not null && r.ContainsKey("error"));
            figures["not_asked"] = rows.Count(r => r is null || r.ContainsKey("stopped"));
            figures["rows"] = new JsonArray([.. rows.OfType<JsonObject>()]);
            arms[arm] = figures;
        }
        await File.WriteAllLinesAsync(gold, questions.Select(q => q.Line), ct);

        return new JsonObject
        {
            ["sample"] = questions.Count,
            ["paragraphs"] = index.Chunks,
            ["search"] = $"Hybrid, one result per paragraph, the first {Results} of a top 20",
            ["max_searches"] = MaxSearches,
            ["answering_model"] = answering.Describe(),
            ["agent_model"] = agent.Describe(),
            ["spent"] = Math.Round(limit.Spent, 4) + ((decimal?)earlier?["spent"] ?? 0),
            ["calls"] = limit.Calls + ((long?)earlier?["calls"] ?? 0),
            ["tokens"] = limit.Tokens + ((long?)earlier?["tokens"] ?? 0),
            ["capped_replies"] = limit.CappedReplies + ((long?)earlier?["capped_replies"] ?? 0),
            ["unpriced_calls"] = limit.UnpricedCalls + ((long?)earlier?["unpriced_calls"] ?? 0),
            ["arms"] = arms,
        };
    }

    /// <summary>
    /// One question in one arm, its model's calls priced apart: one search with the question and the dataset's prompt
    /// over its paragraphs, or the agent; the row with each search, what it returned and the flags.
    /// </summary>
    internal static async Task<JsonObject> AskAsync(IKnowledgeStore index, IAgentModel model, string arm, Musique.Question question, CancellationToken ct)
    {
        var own = new SpendingLimit(maxTokens: long.MaxValue, fallbackRates: Qa.FallbackRates);
        var priced = model.WithSpendingLimit(own);
        var store = new RecordingStore(index, arm == Agent ? MaxSearches : 1);
        var clock = Stopwatch.StartNew();
        string answer;
        if (arm == Agent)
        {
            var job = AgentJobFactory.Create<AgentAnswer, AgentAnswer>("musique-agent", priced)
                .WithSystemPrompt(SystemPrompt)
                .WithPrompt(_ => $"Question: {question.Text}")
                .WithTools(KnowledgeSearchTool.Create("musique", store, ToolDescription, defaultOptions: Search))
                .WithMaxToolRounds(MaxSearches)
                .MapResult((_, reply) => reply)
                .Build();
            answer = (await job.ExecuteAsync(new AgentAnswer(""), ct)).Answer.Trim();
        }
        else
        {
            var six = await store.SearchAsync(question.Text, Search, ct);
            answer = (await Qa.AskAsync(priced, question.Text, string.Join("\n\n--------------\n\n", six.Select(c => c.Text)), ct)).Answer;
        }
        return Row(question, answer, store.Searches, own, clock.Elapsed);
    }

    /// <summary>A question's row: its answer, each search with what it returned and the names it brought in unseen, the
    /// supporting paragraphs retrieved, the flags, tokens, cost and seconds.</summary>
    internal static JsonObject Row(Musique.Question question, string answer, IReadOnlyList<(string Query, IReadOnlyList<KnowledgeChunk> Returned)> searches, SpendingLimit spent, TimeSpan took)
    {
        var seen = new List<string>();
        var searched = new JsonArray();
        var flaggedSearch = false;
        foreach (var (query, returned) in searches)
        {
            var unseen = UnseenNames(query, question.Text, seen);
            flaggedSearch |= unseen.Count > 0;
            searched.Add(new JsonObject
            {
                ["query"] = query,
                ["returned"] = new JsonArray([.. returned.Select(c => (JsonNode)Retrieval.Source(c))]),
                ["unseen_names"] = new JsonArray([.. unseen.Select(w => (JsonNode)w)]),
            });
            seen.AddRange(returned.Select(c => c.Text));
        }
        var flaggedAnswer = AnswerUnseen(answer, seen);
        var own = question.Paragraphs.ToDictionary(Musique.Key, p => p, StringComparer.Ordinal);
        var retrieved = searches.SelectMany(s => s.Returned).Select(Retrieval.Source).Distinct(StringComparer.Ordinal)
            .Where(own.ContainsKey).Select(k => own[k]).ToList();
        var supporting = question.Paragraphs.Where(p => p.IsSupporting).ToList();
        return new JsonObject
        {
            ["id"] = question.Id,
            ["question"] = question.Text,
            ["gold"] = question.Answer,
            ["answer"] = answer,
            ["insufficient"] = Musique.Insufficient(answer),
            ["searches"] = searched,
            ["support_idxs"] = new JsonArray([.. retrieved.Select(p => (JsonNode)p.Idx)]),
            ["supporting_retrieved"] = supporting.Count(retrieved.Contains),
            ["supporting"] = supporting.Count,
            ["all_supporting_retrieved"] = supporting.Count > 0 && supporting.All(retrieved.Contains),
            ["flagged_search"] = flaggedSearch,
            ["flagged_answer"] = flaggedAnswer,
            ["flagged"] = flaggedSearch || flaggedAnswer,
            ["calls"] = spent.Calls,
            ["tokens"] = spent.Tokens,
            ["cost"] = Math.Round(spent.Spent, 6),
            ["seconds"] = Math.Round(took.TotalSeconds, 1),
        };
    }

    /// <summary>An arm's counts and its means per question.</summary>
    internal static JsonObject Figures(IReadOnlyList<JsonObject> rows)
    {
        // A row's numbers are held as the types they were made from, so each is read through its JSON text.
        double Mean(string key) => rows.Count == 0 ? 0 : rows.Average(r => double.Parse(r[key]!.ToJsonString(), CultureInfo.InvariantCulture));
        return new JsonObject
        {
            ["answered"] = rows.Count,
            ["all_supporting_retrieved"] = rows.Count(r => (bool)r["all_supporting_retrieved"]!),
            ["insufficient"] = rows.Count(r => (bool)r["insufficient"]!),
            ["flagged"] = rows.Count(r => (bool)r["flagged"]!),
            ["flagged_search"] = rows.Count(r => (bool)r["flagged_search"]!),
            ["flagged_answer"] = rows.Count(r => (bool)r["flagged_answer"]!),
            ["searches_per_question"] = Math.Round(rows.Count == 0 ? 0 : rows.Average(r => r["searches"]!.AsArray().Count), 2),
            ["tokens_per_question"] = Math.Round(Mean("tokens"), 0),
            ["cost_per_question"] = Math.Round(Mean("cost"), 6),
            ["seconds_per_question"] = Math.Round(Mean("seconds"), 1),
        };
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex Word();
}
