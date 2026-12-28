using System.Text.Json.Nodes;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Linking;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Two lanes for the answers' six paragraphs, on the questions of <see cref="SampleFile"/>, with no model call. The
/// search lane is hybrid's results in hybrid's order, never moved. The link lane is the paragraphs reached in one hop
/// from hybrid's results through shared tags (<see cref="MusiqueSpike.ActivationAsync"/>, with the followed-links
/// settings in <see cref="MusiqueSpike.ResultsFile"/>), other than the search lane's part of the six, ranked by their
/// activation alone. Each layout of the six (<see cref="Layouts"/>) is scored beside hybrid, blended followed links and
/// borrowed names: the questions with every supporting paragraph in the first six, and the supporting paragraphs there.
/// </summary>
internal static class MusiqueLanes
{
    /// <summary>The 22 question ids, with the rule that picked them from the spike's 40.</summary>
    public const string SampleFile = "musique-lanes-sample.txt";

    /// <summary>The layouts, in the order a tie is broken.</summary>
    public static readonly string[] Layouts = ["lanes_4_2", "lanes_3_3", "lanes_each_3"];

    /// <summary>How many of hybrid's first results are checked for a supporting paragraph a layout leaves out of its six.</summary>
    public const int Kept = 4;

    private static readonly Dictionary<string, string> Described = new(StringComparer.Ordinal)
    {
        ["lanes_4_2"] = "hybrid's first 4, then the link lane's first 2",
        ["lanes_3_3"] = "hybrid's first 3, then the link lane's first 3",
        ["lanes_each_3"] = "each of hybrid's first 3, followed by the paragraph most strongly linked to it and not already taken (the link lane's next when it has none)",
    };

    /// <summary>The link lane: the paragraphs with an activation, other than <paramref name="search"/>, by activation, then source id.</summary>
    internal static List<string> LinkLane(IReadOnlyDictionary<string, double> activation, IReadOnlyCollection<string> search) =>
        [.. activation.Where(a => !search.Contains(a.Key))
            .OrderByDescending(a => a.Value).ThenBy(a => a.Key, StringComparer.Ordinal).Select(a => a.Key)];

    /// <summary>How many of a layout's six are hybrid's first results.</summary>
    private static int FromSearch(string layout) => layout == "lanes_4_2" ? 4 : 3;

    /// <summary>A layout's six paragraphs, by source id, in the order they are given.</summary>
    internal static async Task<List<string>> SixAsync(
        string layout, IReadOnlyList<KnowledgeChunk> hybrid, IReadOnlyDictionary<string, double> activation, IDocumentLinkGraph graph, CancellationToken ct)
    {
        var searched = hybrid.Select(Retrieval.Source).Distinct(StringComparer.Ordinal).ToList();
        var fromSearch = FromSearch(layout);
        var search = searched.Take(fromSearch).ToList();
        var lane = LinkLane(activation, search);
        if (layout != "lanes_each_3")
            return [.. search, .. lane.Take(MusiqueSpike.AnswerTop - fromSearch)];

        var six = new List<string>();
        foreach (var result in search)
        {
            six.Add(result);
            var links = await graph.GetLinksAsync(result, 1, ct);
            var strongest = links.Where(l => !search.Contains(l.TargetId) && !six.Contains(l.TargetId))
                .OrderByDescending(l => l.Weight).ThenBy(l => l.TargetId, StringComparer.Ordinal).Select(l => l.TargetId).FirstOrDefault()
                ?? lane.FirstOrDefault(s => !six.Contains(s));
            if (strongest is not null)
                six.Add(strongest);
        }
        return six;
    }

    /// <summary>Each layout's six for every question loaded, by layout.</summary>
    internal static async Task<Dictionary<string, List<List<string>>>> LaidOutAsync(
        MusiqueSpike.Loaded loaded, IDocumentLinkGraph graph, MusiqueSpike.Settings followed, CancellationToken ct)
    {
        var laid = Layouts.ToDictionary(l => l, _ => new List<List<string>>(), StringComparer.Ordinal);
        foreach (var hybrid in loaded.Hybrid)
        {
            var activation = await MusiqueSpike.ActivationAsync(hybrid, graph, followed.Hops, followed.Seeds, ct);
            foreach (var layout in Layouts)
                laid[layout].Add(await SixAsync(layout, hybrid, activation, graph, ct));
        }
        return laid;
    }

    /// <summary>The supporting paragraphs of a question, by source id, in MuSiQue's order.</summary>
    private static List<string> Supporting(Musique.Question question) =>
        [.. question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).Distinct(StringComparer.Ordinal)];

    /// <summary>The layout with the most questions with every supporting paragraph in its six; on a tie, the first in <see cref="Layouts"/>.</summary>
    internal static string Best(IReadOnlyList<Musique.Question> questions, IReadOnlyDictionary<string, List<List<string>>> laid) =>
        Layouts.Select((l, at) => (l, at, Complete: questions.Where((q, i) => Supporting(q).All(laid[l][i].Take(MusiqueSpike.AnswerTop).Contains)).Count()))
            .OrderByDescending(x => x.Complete).ThenBy(x => x.at).First().l;

    public static async Task<JsonObject> RunAsync(string directory, CancellationToken ct)
    {
        var (followed, borrowedCutOff, settings) = await MusiqueSpike.ChosenAsync(directory, ct);
        var loaded = await MusiqueSpike.LoadAsync(directory, Musique.SampleIds(SampleFile), ct);
        await using var index = loaded.Index;
        var ranked = await MusiqueSpike.RankedAsync(directory, loaded, followed, borrowedCutOff, ct);
        var graph = await MusiqueSpike.LinksAsync(loaded.Tags, followed.CutOff, ct);
        var laid = await LaidOutAsync(loaded, graph, followed, ct);
        var arms = MusiqueSpike.Arms.Concat(Layouts).ToList();
        var six = arms.ToDictionary(arm => arm, arm => (ranked.TryGetValue(arm, out var r) ? r : laid[arm]).Select(l => l.Take(MusiqueSpike.AnswerTop).ToList()).ToList(), StringComparer.Ordinal);
        var numbers = Musique.SampleIds(Musique.SpikeSampleFile).Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i + 1, StringComparer.Ordinal);
        var titles = loaded.Pool.ToDictionary(d => d.Source, d => d.Tags["title"], StringComparer.Ordinal);

        var figures = new JsonObject();
        foreach (var arm in arms)
        {
            var complete = new List<int>();
            var (inSix, supporting, keptLost) = (0, 0, 0);
            for (var i = 0; i < loaded.Questions.Count; i++)
            {
                var needed = Supporting(loaded.Questions[i]);
                var hybridFirst = ranked["hybrid"][i].Take(Kept).ToHashSet(StringComparer.Ordinal);
                supporting += needed.Count;
                inSix += needed.Count(six[arm][i].Contains);
                keptLost += needed.Count(s => hybridFirst.Contains(s) && !six[arm][i].Contains(s));
                if (needed.All(six[arm][i].Contains))
                    complete.Add(numbers[loaded.Questions[i].Id]);
            }
            figures[arm] = new JsonObject
            {
                ["questions_complete_in_six"] = complete.Count,
                ["complete"] = new JsonArray([.. complete.Select(n => (JsonNode)n)]),
                ["supporting_in_six"] = inSix,
                ["supporting"] = supporting,
                [$"hybrid_first_{Kept}_supporting_missing"] = keptLost,
            };
        }
        int Complete(string arm) => (int)figures[arm]!["questions_complete_in_six"]!;
        var best = Best(loaded.Questions, laid);

        var questions = new JsonArray();
        for (var i = 0; i < loaded.Questions.Count; i++)
        {
            var question = loaded.Questions[i];
            var hybrid = loaded.Hybrid[i];
            var activation = await MusiqueSpike.ActivationAsync(hybrid, graph, followed.Hops, followed.Seeds, ct);
            var paragraphs = new JsonArray();
            foreach (var source in Supporting(question))
            {
                var paragraph = new JsonObject
                {
                    ["title"] = titles[source],
                    ["hybrid_rank"] = ranked["hybrid"][i].IndexOf(source) is var at and >= 0 ? at + 1 : null,
                    ["in_six"] = new JsonArray([.. arms.Where(arm => six[arm][i].Contains(source)).Select(arm => (JsonNode)arm)]),
                };
                // For a layout that misses it: its rank in that layout's link lane, and the linked paragraphs taken instead.
                var missed = new JsonObject();
                foreach (var layout in Layouts.Where(l => !six[l][i].Contains(source)))
                {
                    var search = ranked["hybrid"][i].Take(FromSearch(layout)).ToList();
                    var lane = LinkLane(activation, search);
                    missed[layout] = new JsonObject
                    {
                        ["link_lane_rank"] = lane.IndexOf(source) is var r and >= 0 ? r + 1 : null,
                        ["taken_instead"] = new JsonArray([.. six[layout][i].Except(search).Select(s => (JsonNode)titles[s])]),
                    };
                }
                if (missed.Count > 0)
                    paragraph["missed_by"] = missed;
                paragraphs.Add(paragraph);
            }
            questions.Add(new JsonObject
            {
                ["number"] = numbers[question.Id],
                ["id"] = question.Id,
                ["question"] = question.Text,
                ["answer"] = question.Answer,
                ["supporting"] = paragraphs,
            });
        }

        return new JsonObject
        {
            ["sample"] = loaded.Questions.Count,
            ["chosen_by"] = "the 40's questions where blended followed links did poorly: see " + SampleFile,
            ["paragraphs"] = loaded.Pool.Count,
            ["model_calls"] = 0,
            ["settings"] = settings.DeepClone(),
            ["layouts"] = new JsonObject(Layouts.Select(l => KeyValuePair.Create(l, (JsonNode?)Described[l]))),
            ["arms"] = figures,
            ["right_direction"] = new JsonObject(Layouts.Select(l => KeyValuePair.Create(l, (JsonNode?)(
                Complete(l) > Complete("hybrid") && Complete(l) > Complete("followed_links") && (int)figures[l]![$"hybrid_first_{Kept}_supporting_missing"]! == 0)))),
            ["best_layout"] = best,
            ["questions"] = questions,
        };
    }

    /// <summary>
    /// Answers on the 22, asked once per arm in one run: over hybrid's first six and over the six of the layout with
    /// the most questions complete in them (<see cref="Best"/>), worked out again here with no model call.
    /// </summary>
    public static async Task<JsonObject> AnswersAsync(string directory, decimal maxCost, Func<string, string> predictions, string gold, CancellationToken ct)
    {
        var (followed, _, settings) = await MusiqueSpike.ChosenAsync(directory, ct);
        var loaded = await MusiqueSpike.LoadAsync(directory, Musique.SampleIds(SampleFile), ct);
        await using var index = loaded.Index;
        var laid = await LaidOutAsync(loaded, await MusiqueSpike.LinksAsync(loaded.Tags, followed.CutOff, ct), followed, ct);
        var best = Best(loaded.Questions, laid);
        var result = await MusiqueSpike.AskAsync(loaded, [("hybrid", [.. loaded.Hybrid.Select(h => h.Select(Retrieval.Source).ToList())]), (best, laid[best])],
            maxCost, predictions, gold, ct);
        result["settings"] = settings.DeepClone();
        result["layout"] = best;
        return result;
    }
}
