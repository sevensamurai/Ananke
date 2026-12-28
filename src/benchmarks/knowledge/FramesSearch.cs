using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// <see cref="StructureSearch"/> on FRAMES' twelve questions over the structure <see cref="FramesStructure"/> settled,
/// rebuilt with no call from its <c>things.txt</c> (<see cref="FramesStructure.SettledAsync"/>). <c>probe</c> searches <see cref="ProbeQuestions"/>,
/// <c>twelve</c> the twelve in the notes stage's order, one look-up count kept across them. Each question's record is
/// written to a folder as text, with the look-up counts after the run; beside each answer, the baseline's hybrid and gold
/// answers are listed. Replies are cached in their own file (<c>frames-search</c>), whose total is the spend: no call is
/// made past <see cref="Cap"/> of it.
/// </summary>
internal static class FramesSearch
{
    public const decimal Cap = 1.50m;

    public static readonly int[] ProbeQuestions = [41, 25];

    public static async Task<JsonObject> RunAsync(string directory, string stage, string folder, decimal maxCost, CancellationToken ct)
    {
        if (stage is not ("probe" or "twelve"))
            throw new ArgumentException($"frames search runs probe or twelve, not '{stage}'");
        var settled = Path.Combine(directory, "structure");
        var (structure, questions, articles) = await FramesStructure.SettledAsync(directory, settled, ct);
        var walks = FramesStructure.ReadWalks(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, FramesStructure.WalksFile)));
        var walked = FramesStructure.Walks(structure, walks);
        var paragraphs = questions.SelectMany(q => q.Articles).Distinct(StringComparer.Ordinal).SelectMany(f => Frames.Paragraphs(articles[f]))
            .ToDictionary(p => p.Source, p => p.Body, StringComparer.Ordinal);
        var baseline = BaselineAnswers(Path.Combine(Path.GetDirectoryName(directory)!, "results-frames-baseline.json"));

        var role = ModelRole.Read(ModelRole.Answering);
        var cacheFile = Path.Combine(Path.GetDirectoryName(directory)!, "cache", MusiqueTags.CacheName(role.Model, role.Effort, role.Provider, role.Endpoint, "frames-search"));
        var spentBefore = MusiqueNotes.Ledger(cacheFile);
        var cap = Math.Max(0, Math.Min(maxCost, Cap - spentBefore));
        var limit = Qa.Limit(cap);
        var caller = new StructureSearch.Caller(new MusiqueNotes.NoteCache(role.Create(limit, TimeSpan.FromMinutes(5)), cacheFile), cap);
        var result = role.Describe();
        result["stage"] = stage;
        result["structure"] = FramesStructure.Shape(structure);
        result["settled_from"] = Path.Combine(settled, "things.txt");
        result["walks_held"] = $"{walked.Count(q => (bool)q!["holds"]!)} of {walked.Count}";
        result["card_spend_before"] = Math.Round(spentBefore, 4);
        result["cap_for_this_run"] = Math.Round(cap, 4);
        result["view_lines"] = StructureSearch.ViewLines;

        var lookUps = new StructureSearch.LookUps();
        var numbers = stage == "probe" ? ProbeQuestions : Frames.NotesQuestions;
        var rows = await SearchAllAsync(structure, [.. numbers.Select(n => questions.Single(q => q.Number == n))], paragraphs, caller, lookUps, baseline, folder, ct);
        result["questions"] = rows;
        result["look_ups"] = new JsonArray([.. lookUps.All.Select(c => (JsonNode)$"{c.Value} {c.Key} {structure.Thing(c.Key).Names[0]}")]);
        result["folder"] = folder;
        result["calls"] = limit.Calls;
        result["spent_this_run"] = Math.Round(limit.Spent, 4);
        result["card_spend_after"] = Math.Round(MusiqueNotes.Ledger(cacheFile), 4);
        return result;
    }

    /// <summary>
    /// Searches each question in order, one look-up count kept across them, and writes its record (<c>q&lt;n&gt;.txt</c>,
    /// with the baseline's hybrid and gold answers) and the look-up counts after them (<c>look-ups.txt</c>) to
    /// <paramref name="folder"/>; a question stopped by the spending limit ends the run. A row per question searched.
    /// </summary>
    internal static async Task<JsonArray> SearchAllAsync(NameStructure structure, IReadOnlyList<Frames.Question> questions, IReadOnlyDictionary<string, string> paragraphs,
        StructureSearch.Caller caller, StructureSearch.LookUps lookUps, Dictionary<(int, string), string> baseline, string folder, CancellationToken ct)
    {
        Directory.CreateDirectory(folder);
        var rows = new JsonArray();
        foreach (var question in questions)
        {
            var searched = await StructureSearch.SearchAsync(structure, question.Prompt, caller, lookUps, paragraphs, ct);
            var record = new StringBuilder()
                .Append(CultureInfo.InvariantCulture, $"question {question.Number} ({question.Group})\nexpected: {question.Answer}\nhybrid: {Baseline(baseline, question.Number, "hybrid")}\ngold: {Baseline(baseline, question.Number, "gold")}\n\n")
                .Append(searched.Record).Append(CultureInfo.InvariantCulture, $"\nsearch answer: {searched.Answer}\n");
            await File.WriteAllTextAsync(Path.Combine(folder, $"q{question.Number}.txt"), record.ToString(), ct);
            rows.Add(new JsonObject
            {
                ["question"] = question.Number,
                ["prompt"] = question.Prompt,
                ["expected"] = question.Answer,
                ["answer"] = searched.Answer,
                ["hybrid"] = Baseline(baseline, question.Number, "hybrid"),
                ["gold"] = Baseline(baseline, question.Number, "gold"),
                ["rows"] = new JsonArray([.. (searched.Reading?.Rows ?? []).Select(r => (JsonNode)r.ToString())]),
                ["read_again_on"] = new JsonArray([.. searched.Failed.Select(f => (JsonNode)f)]),
                ["first_rows"] = new JsonArray([.. (searched.FirstReading?.Rows ?? []).Select(r => (JsonNode)r.ToString())]),
                ["entries"] = new JsonArray([.. searched.Entries.Select(e => (JsonNode)$"{e.Name} -> {e.How}, {e.Candidates.Count} things, {e.Thing ?? "none"}")]),
                ["branches"] = searched.Branches.Count,
                ["fills"] = new JsonArray([.. searched.Branches.SelectMany(b => b.Fills.Values.OrderBy(f => f.Row).Select(f => (JsonNode)$"branch {b.Id} row {f.Row}: {f.Blank} = {string.Join("; ", f.Things.Select(t => $"{t} {structure.Thing(t).Names[0]}").Concat(f.Value.Length > 0 ? [f.Value] : []))}"))]),
                ["stopped_at"] = new JsonArray([.. searched.Branches.SelectMany(b => b.NotFilled.Values.Select(v => (JsonNode)$"branch {b.Id}: {v}"))]),
                ["not_followed"] = new JsonArray([.. searched.NotFollowed.Select(n => (JsonNode)n)]),
                ["facts_used"] = new JsonArray([.. searched.FactsUsed.Select(f => (JsonNode)f)]),
                ["calls"] = searched.Calls.Count,
                ["calls_by_kind"] = new JsonObject([.. searched.Calls.GroupBy(c => c.Kind).Select(g => KeyValuePair.Create(g.Key, (JsonNode?)g.Count()))]),
                ["input_tokens"] = searched.Calls.Sum(c => c.InputTokens ?? 0),
                ["output_tokens"] = searched.Calls.Sum(c => c.OutputTokens ?? 0),
                ["calls_without_tokens"] = searched.Calls.Count(c => c.InputTokens is null),
                ["cost"] = searched.Calls.Sum(c => c.Cost),
                ["largest_view_lines"] = searched.LargestViewLines,
                ["largest_view_tokens"] = searched.LargestViewTokens,
                ["stopped"] = searched.Stopped,
            });
            if (searched.Stopped is not null)
                break;
        }
        var counts = new StringBuilder();
        foreach (var (thing, count) in lookUps.All)
            counts.Append(CultureInfo.InvariantCulture, $"{count} {thing} {structure.Thing(thing).Names[0]} ({string.Join('/', structure.Thing(thing).Types)})\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "look-ups.txt"), counts.ToString(), ct);
        return rows;
    }

    /// <summary>The baseline's given answer per question and arm; empty when its results are not on disk.</summary>
    internal static Dictionary<(int, string), string> BaselineAnswers(string file) => File.Exists(file)
        ? (JsonNode.Parse(File.ReadAllText(file))!["rows"] as JsonArray ?? []).OfType<JsonObject>().Where(r => r["given"] is not null)
            .ToDictionary(r => ((int)r["question"]!, (string)r["arm"]!), r => ((string)r["given"]!).ReplaceLineEndings(" "))
        : [];

    private static string Baseline(Dictionary<(int, string), string> answers, int question, string arm) => answers.GetValueOrDefault((question, arm), "");
}
