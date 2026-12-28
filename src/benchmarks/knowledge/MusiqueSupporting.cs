using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Which of the sample's 300 can be answered from their own supporting paragraphs: each question asked
/// <see cref="Runs"/> times with only those paragraphs in the context, each under its title as the index holds it, in
/// the prompt and on the model of <see cref="Musique.AnswersAsync"/>, every call under one spending cap. An answer
/// matches when it shares a word with the expected answer or one of its aliases (<see cref="Qa.OfficialWords"/>),
/// <i>Insufficient Information</i> never matching; a question asked in every run and matched in none is not
/// answerable. Whether it would be by <see cref="Qa.Strict"/>, the normalized answer equal to one of them, is kept
/// beside it. No search is made.
/// </summary>
internal static class MusiqueSupporting
{
    /// <summary>Unchanged runs per question: answers differ between them.</summary>
    public const int Runs = 2;

    /// <summary>The spike's first 30 questions are those hybrid search fails, the last 10 those it passes.</summary>
    private const int SpikeFailing = 30;

    /// <summary>The question's supporting paragraphs, in the set's order, each under its title, as the answers command
    /// joins its results.</summary>
    internal static string Context(Musique.Question question) =>
        string.Join("\n\n--------------\n\n", question.Paragraphs.Where(p => p.IsSupporting).OrderBy(p => p.Idx)
            .Select(p => $"[title: {p.Title}]\n{p.Text.Trim()}"));

    /// <summary>The answer shares a word with the expected answer or an alias; <i>Insufficient Information</i> never
    /// does.</summary>
    internal static bool Matches(string answer, Musique.Question question) =>
        !Musique.Insufficient(answer) && question.AnswerAliases.Prepend(question.Answer).Any(gold => Qa.OfficialWords(answer, gold));

    /// <summary>The normalized answer equals the expected answer or an alias.</summary>
    internal static bool MatchesStrictly(string answer, Musique.Question question) =>
        question.AnswerAliases.Prepend(question.Answer).Any(gold => Qa.Strict(answer, gold));

    /// <summary>A question's row: its answers by run, whether each matched by either rule, and whether it is answerable
    /// by each, null when a run has no answer and none of the others matched. An empty reply, or one cut off by the
    /// output limit or the content filter, is no answer.</summary>
    internal static JsonObject Row(Musique.Question question, IReadOnlyList<JsonObject?> runs)
    {
        var answers = runs.Select(r => r is not null && r.ContainsKey("answer") && !string.IsNullOrWhiteSpace((string?)r["answer"])
            && (string?)r["stop"] is not (nameof(AgentStopReason.MaxTokens) or nameof(AgentStopReason.ContentFilter))
                ? (string)r["answer"]! : null).ToList();
        var matched = answers.Select(a => a is not null && Matches(a, question)).ToList();
        var strictly = answers.Select(a => a is not null && MatchesStrictly(a, question)).ToList();
        bool? Answerable(List<bool> by) => by.Any(m => m) ? true : answers.All(a => a is not null) ? false : null;
        return new JsonObject
        {
            ["id"] = question.Id,
            ["hops"] = question.Hops,
            ["question"] = question.Text,
            ["gold"] = question.Answer,
            ["aliases"] = new JsonArray([.. question.AnswerAliases.Select(a => (JsonNode)a)]),
            ["answers"] = new JsonArray([.. answers.Select(a => (JsonNode?)a)]),
            ["matched"] = new JsonArray([.. matched.Select(m => (JsonNode)m)]),
            ["matched_strictly"] = new JsonArray([.. strictly.Select(m => (JsonNode)m)]),
            ["answerable"] = Answerable(matched),
            ["answerable_strictly"] = Answerable(strictly),
        };
    }

    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, CancellationToken ct)
    {
        var questions = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), Musique.SampleIds(), answerable: true);
        var items = Enumerable.Range(1, Runs).SelectMany(run => questions.Select(q => (Run: run, Question: q))).ToList();
        var asked = await Qa.AskAllAsync(items, maxCost, item => new JsonObject { ["id"] = item.Question.Id, ["run"] = item.Run }, async (model, item) =>
        {
            var (answer, response) = await Qa.AskAsync(model, item.Question.Text, Context(item.Question), ct);
            return new JsonObject
            {
                ["id"] = item.Question.Id,
                ["run"] = item.Run,
                ["answer"] = answer,
                ["stop"] = response.StopReason.ToString(),
            };
        }, ct);

        var rows = questions.Select((q, i) => Row(q, [.. Enumerable.Range(0, Runs).Select(run => asked.Rows[run * questions.Count + i])])).ToList();
        var spike = Musique.SampleIds(Musique.SpikeSampleFile);
        var byId = rows.ToDictionary(r => (string)r["id"]!, StringComparer.Ordinal);
        var result = new JsonObject
        {
            ["sample"] = questions.Count,
            ["runs"] = Runs,
            ["rule"] = "in either run, the answer shares a word with the expected answer or an alias (Qa.OfficialWords), Insufficient Information aside",
            ["all"] = Count(rows),
            ["by_hops"] = new JsonObject(rows.GroupBy(r => (string)r["hops"]!).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)Count([.. g])))),
            ["spike_failing"] = Count([.. spike.Take(SpikeFailing).Select(id => byId[id])]),
            ["spike_passing"] = Count([.. spike.Skip(SpikeFailing).Select(id => byId[id])]),
            ["questions"] = new JsonArray([.. rows]),
        };
        asked.Describe(result);
        return result;
    }

    /// <summary>Answerable, not answerable (with their ids) and unknown among <paramref name="rows"/>, and not answerable
    /// by the strict rule.</summary>
    internal static JsonObject Count(IReadOnlyList<JsonObject> rows)
    {
        List<string> Not(string key) => [.. rows.Where(r => (bool?)r[key] == false).Select(r => (string)r["id"]!)];
        var (not, strictly) = (Not("answerable"), Not("answerable_strictly"));
        return new JsonObject
        {
            ["questions"] = rows.Count,
            ["answerable"] = rows.Count(r => (bool?)r["answerable"] == true),
            ["not_answerable"] = not.Count,
            ["unknown"] = rows.Count(r => r["answerable"] is null),
            ["not_answerable_ids"] = new JsonArray([.. not.Select(id => (JsonNode)id)]),
            ["not_answerable_strictly"] = strictly.Count,
            ["not_answerable_strictly_ids"] = new JsonArray([.. strictly.Select(id => (JsonNode)id)]),
        };
    }
}
