using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Linking;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The tag and search spike's arms on its 40 questions (<see cref="Musique.SpikeSampleFile"/>), over the pool of the
/// 300 and the tags <see cref="MusiqueTags"/> kept, with no model call. Hybrid is the published search (top 20, one
/// result per paragraph). Followed links: paragraphs that share a tag are linked, a rarer tag weighing more and a tag in
/// more than <see cref="Settings.CutOff"/> paragraphs not followed; from hybrid's first <see cref="Settings.Seeds"/>
/// results, links are followed for up to <see cref="Settings.Hops"/> hops, and each paragraph reached gets its
/// activation times <see cref="Settings.Blend"/> added to its search score, so a paragraph is raised and never dropped.
/// Borrowed names: each paragraph is indexed with one more header field, <see cref="RelatedField"/>, the titles of the
/// paragraphs that share a tag with it in at most a cut-off number of paragraphs, and searched by one hybrid search.
/// Each arm's settings are chosen on the 40: fewest passing questions losing a supporting paragraph from the top 20,
/// then most failing questions with every one in it, then the failing questions' recall at 20. The rest of the
/// 300 are searched by the same arms with those settings. Answers are asked on the 40 over the first
/// <see cref="AnswerTop"/> paragraphs of each arm with the settings chosen.
/// </summary>
internal static partial class MusiqueSpike
{
    /// <summary>The first this many of the spike's sample are the questions hybrid fails; the rest it passes.</summary>
    public const int Failing = 30;

    public const string RelatedField = "related";

    public const string Relationship = "shares_tag";

    /// <summary>How many paragraphs the answers are given, as in the published answers.</summary>
    public const int AnswerTop = 6;

    /// <summary>The spike's results file, beside the data's folder; the rest of the sample and the answers take the chosen settings from it.</summary>
    public const string ResultsFile = "results-musique-spike.json";

    /// <summary>The arms, as the results name them.</summary>
    public static readonly string[] Arms = ["hybrid", "followed_links", "borrowed_names"];

    private static readonly SearchOptions HybridSearch = new() { Mode = SearchMode.Hybrid, TopK = Musique.Cutoffs[^1], MaxPerSource = 1 };

    public static readonly int[] CutOffs = [5, 10, 20, 50, 100];

    public static readonly int[] HopCounts = [1, 2, 3];

    public static readonly int[] SeedCounts = [3, 5, 10, 20];

    public static readonly double[] Blends = [0.1, 0.25, 0.5, 1, 2];

    public static readonly int[] BorrowedCutOffs = [5, 10, 20];

    /// <summary>What <see cref="LinkedKnowledgeStore"/> and <see cref="InMemoryDocumentLinkGraph"/> could not do, which this harness does.</summary>
    public static readonly string[] LibraryGaps =
    [
        "LinkedKnowledgeStore links chunk ids; MuSiQue's tags are a paragraph's, and a paragraph can be several chunks, so the harness links paragraphs (source ids) and holds the graph itself.",
        "LinkedKnowledgeStore scores a linked chunk seedScore x linkWeight x GraphScoreDiscount whatever the hop: a passage two or three hops away scores as one hop away. The harness multiplies the link weights along the path and keeps each paragraph's best path.",
        "LinkedKnowledgeStore never blends: a linked chunk already in the search's results keeps its search score, and one not in them gets only the graph score. The harness adds the graph score, times the blend, to the search score of every paragraph reached.",
        "LinkedKnowledgeStore merges and cuts to TopK, so a linked chunk can push one of the search's own results out before the caller sees the candidates. The harness keeps every hybrid result among the candidates and cuts only the ranked list.",
        "Hybrid scores are reciprocal-rank sums (about 1/60), so seedScore x weight is on no scale of its own; the harness divides by the first result's score so the blend is a share of it.",
        "InMemoryDocumentLinkGraph.GetLinksAsync with maxHops > 1 returns the links reached without their path, so a path's weight can't be read from it; the harness asks for one hop at a time.",
        "No shared-tag link builder: DocumentLinkExtractor asks a model per pair; links from shared tags weighted by rarity, with a cut-off, are built by the harness.",
        "No keyword-only field: header fields go into the chunk's text, so the borrowed names are embedded as well as indexed for keyword search, and a long list of them, ahead of the paragraph's own text, can push that text past the 512 tokens the embedder reads.",
    ];

    /// <summary>How followed links search.</summary>
    internal sealed record Settings(int CutOff, int Hops, int Seeds, double Blend);

    /// <summary>A tag's weight in a link: <c>ln(N / df) / ln(N)</c>, 1 for a tag in one paragraph of the <paramref name="paragraphs"/>, less the more it is in.</summary>
    internal static double Weight(int inParagraphs, int paragraphs) =>
        Math.Log((double)paragraphs / inParagraphs) / Math.Log(paragraphs);

    /// <summary>The paragraphs that hold each tag (by its text), for tags in two paragraphs up to <paramref name="cutOff"/>.</summary>
    internal static Dictionary<string, List<string>> Shared(IReadOnlyDictionary<string, List<MusiqueTags.Tag>> tags, int cutOff)
    {
        var holders = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (source, list) in tags.OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            foreach (var text in list.Select(t => t.Text).Distinct(StringComparer.Ordinal))
            {
                if (!holders.TryGetValue(text, out var at))
                    holders[text] = at = [];
                at.Add(source);
            }
        }
        return holders.Where(h => h.Value.Count >= 2 && h.Value.Count <= cutOff).ToDictionary(StringComparer.Ordinal);
    }

    /// <summary>
    /// Links both ways between paragraphs that share a tag in at most <paramref name="cutOff"/> paragraphs; a link's
    /// weight is <c>1 - Π(1 - w)</c> over the tags the two share, each <c>w</c> its <see cref="Weight"/>.
    /// </summary>
    internal static async Task<InMemoryDocumentLinkGraph> LinksAsync(IReadOnlyDictionary<string, List<MusiqueTags.Tag>> tags, int cutOff, CancellationToken ct)
    {
        var missed = new Dictionary<(string, string), double>();
        foreach (var holders in Shared(tags, cutOff).Values)
        {
            var w = Weight(holders.Count, tags.Count);
            for (var i = 0; i < holders.Count; i++)
            {
                for (var j = i + 1; j < holders.Count; j++)
                {
                    var pair = (holders[i], holders[j]);
                    missed[pair] = missed.GetValueOrDefault(pair, 1) * (1 - w);
                }
            }
        }
        var graph = new InMemoryDocumentLinkGraph();
        foreach (var ((a, b), m) in missed)
        {
            await graph.AddLinkAsync(a, b, Relationship, (float)(1 - m), ct);
            await graph.AddLinkAsync(b, a, Relationship, (float)(1 - m), ct);
        }
        return graph;
    }

    /// <summary>
    /// Every candidate of followed links, best first, by source id: hybrid's results, each with its score over the
    /// first one's, plus <see cref="Settings.Blend"/> times its activation; a paragraph only reached has its activation
    /// alone. Ties keep hybrid's order, then the source id's.
    /// </summary>
    internal static async Task<List<(string Source, double Score)>> FollowAsync(
        IReadOnlyList<KnowledgeChunk> hybrid, IDocumentLinkGraph graph, Settings settings, CancellationToken ct) =>
        Blended(hybrid, await ActivationAsync(hybrid, graph, settings.Hops, settings.Seeds, ct), settings.Blend);

    /// <summary>Hybrid's results by source id, each with its score over the first one's.</summary>
    private static Dictionary<string, double> Search(IReadOnlyList<KnowledgeChunk> hybrid)
    {
        var top = hybrid.Count == 0 ? 1 : hybrid[0].Score;
        var search = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var chunk in hybrid)
            search.TryAdd(Retrieval.Source(chunk), top > 0 ? chunk.Score / top : 0);
        return search;
    }

    /// <summary>
    /// Each paragraph reached from hybrid's first <paramref name="seeds"/> results in up to <paramref name="hops"/>
    /// hops, with its activation: the best over the paths from a seed of the seed's search score times each link's
    /// weight. A seed has no activation of its own; it has one only when another seed reaches it.
    /// </summary>
    internal static async Task<Dictionary<string, double>> ActivationAsync(
        IReadOnlyList<KnowledgeChunk> hybrid, IDocumentLinkGraph graph, int hops, int seeds, CancellationToken ct)
    {
        var search = Search(hybrid);
        var activation = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var seed in hybrid.Select(Retrieval.Source).Distinct(StringComparer.Ordinal).Take(seeds))
        {
            var frontier = new Dictionary<string, double>(StringComparer.Ordinal) { [seed] = search[seed] };
            var best = new Dictionary<string, double>(frontier, StringComparer.Ordinal);
            for (var hop = 0; hop < hops && frontier.Count > 0; hop++)
            {
                ct.ThrowIfCancellationRequested();
                var next = new Dictionary<string, double>(StringComparer.Ordinal);
                foreach (var (from, at) in frontier)
                {
                    foreach (var link in await graph.GetLinksAsync(from, 1, ct))
                    {
                        var reached = at * link.Weight;
                        if (link.TargetId != seed && reached > best.GetValueOrDefault(link.TargetId) && reached > next.GetValueOrDefault(link.TargetId))
                            next[link.TargetId] = reached;
                    }
                }
                foreach (var (to, reached) in next)
                    best[to] = reached;
                frontier = next;
            }
            best.Remove(seed);
            foreach (var (to, reached) in best)
                activation[to] = Math.Max(activation.GetValueOrDefault(to), reached);
        }
        return activation;
    }

    /// <summary>The candidates of <see cref="FollowAsync"/> from an <see cref="ActivationAsync"/> already worked out.</summary>
    internal static List<(string Source, double Score)> Blended(IReadOnlyList<KnowledgeChunk> hybrid, IReadOnlyDictionary<string, double> activation, double blend)
    {
        var search = Search(hybrid);
        var order = hybrid.Select(Retrieval.Source).Distinct(StringComparer.Ordinal).Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i, StringComparer.Ordinal);
        return [.. search.Keys.Union(activation.Keys, StringComparer.Ordinal)
            .Select(s => (Source: s, Score: search.GetValueOrDefault(s) + blend * activation.GetValueOrDefault(s)))
            .OrderByDescending(c => c.Score)
            .ThenBy(c => order.GetValueOrDefault(c.Source, int.MaxValue))
            .ThenBy(c => c.Source, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Each paragraph's borrowed names: the titles, other than its own, of the paragraphs it shares a tag with in at
    /// most <paramref name="cutOff"/> paragraphs, sorted and joined with <c>"; "</c>; none when there are none.
    /// </summary>
    internal static Dictionary<string, string> Borrowed(IReadOnlyList<BenchDocument> pool, IReadOnlyDictionary<string, List<MusiqueTags.Tag>> tags, int cutOff)
    {
        var titles = pool.ToDictionary(d => d.Source, d => d.Tags["title"], StringComparer.Ordinal);
        var names = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var holders in Shared(tags, cutOff).Values)
        {
            foreach (var source in holders)
            {
                if (!names.TryGetValue(source, out var set))
                    names[source] = set = new SortedSet<string>(StringComparer.Ordinal);
                foreach (var other in holders)
                {
                    if (titles.TryGetValue(other, out var title) && title != titles.GetValueOrDefault(source))
                        set.Add(title);
                }
            }
        }
        return names.Where(n => n.Value.Count > 0).ToDictionary(n => n.Key, n => string.Join("; ", n.Value), StringComparer.Ordinal);
    }

    /// <summary>The share of supporting paragraphs in each cut-off's top, and whether every one is in it.</summary>
    internal sealed record Scored(string Id, bool Failing, int?[] Ranks, double[] Recall, bool[] All);

    internal static Scored Score(Musique.Question question, bool failing, IReadOnlyList<string> ranked)
    {
        var supporting = question.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).Distinct(StringComparer.Ordinal).ToList();
        var top = ranked.Take(Musique.Cutoffs[^1]).ToList();
        var set = supporting.ToHashSet(StringComparer.Ordinal);
        return new Scored(question.Id, failing, [.. supporting.Select(s => top.IndexOf(s) is var at and >= 0 ? (int?)(at + 1) : null)],
            [.. Musique.Cutoffs.Select(k => Musique.Recall(top, set, k))], [.. Musique.Cutoffs.Select(k => Musique.Recall(top, set, k) == 1)]);
    }

    /// <summary>An arm's figures, apart for the failing and the passing questions.</summary>
    internal static JsonObject Summary(IReadOnlyList<Scored> rows) =>
        new() { ["failing"] = Figures([.. rows.Where(r => r.Failing)]), ["passing"] = Figures([.. rows.Where(r => !r.Failing)]) };

    /// <summary>The mean share of supporting paragraphs, and the number of questions with every one, in each cut-off's top.</summary>
    private static JsonObject Figures(IReadOnlyList<Scored> rows)
    {
        var figures = new JsonObject { ["questions"] = rows.Count };
        for (var i = 0; i < Musique.Cutoffs.Length; i++)
            figures[$"supporting_recall@{Musique.Cutoffs[i]}"] = rows.Count == 0 ? 0 : Math.Round(rows.Average(r => r.Recall[i]), 4);
        for (var i = 0; i < Musique.Cutoffs.Length; i++)
            figures[$"all_supporting@{Musique.Cutoffs[i]}"] = rows.Count(r => r.All[i]);
        return figures;
    }

    /// <summary>
    /// How settings are ranked: passing questions that lose a supporting paragraph from the top 20 (fewer first), then
    /// failing questions with every one in it, then the failing questions' recall at 20.
    /// </summary>
    internal static (int Lost, int Gained, double Recall) Rank(IReadOnlyList<Scored> rows) =>
        (rows.Count(r => !r.Failing && !r.All[^1]), rows.Count(r => r.Failing && r.All[^1]),
            rows.Where(r => r.Failing).Select(r => r.Recall[^1]).DefaultIfEmpty().Average());

    internal static bool Better((int Lost, int Gained, double Recall) a, (int Lost, int Gained, double Recall) b) =>
        a.Lost != b.Lost ? a.Lost < b.Lost : a.Gained != b.Gained ? a.Gained > b.Gained : a.Recall > b.Recall;

    /// <summary>
    /// Why hybrid misses a hop's paragraph: <c>first_hop_missed</c>, it is no later hop of another; <c>bridge_in_both</c>,
    /// every earlier answer it needs is named in a supporting paragraph found and in the one missed;
    /// <c>behind_earlier_miss</c>, the paragraph that gives one of those answers is missed too;
    /// <c>bridge_named_differently</c>, those paragraphs are found and an answer isn't named, in its words, in both.
    /// Null for a hop whose paragraph is found.
    /// </summary>
    internal static string? Miss(Musique.Question question, Musique.Hop hop, IReadOnlySet<string> found)
    {
        var byIdx = question.Paragraphs.ToDictionary(p => p.Idx);
        Musique.Paragraph Support(Musique.Hop of) => byIdx[of.SupportIdx!.Value];
        bool Found(Musique.Paragraph paragraph) => found.Contains(Musique.Key(paragraph));
        var missed = Support(hop);
        if (Found(missed))
            return null;
        var earlier = EarlierHop().Matches(hop.Text)
            .Select(m => question.Decomposition[int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) - 1]).ToList();
        if (earlier.Count == 0)
            return "first_hop_missed";
        var passages = question.Paragraphs.Where(p => p.IsSupporting && Found(p)).ToList();
        if (earlier.All(e => Names(missed, e.Answer) && passages.Any(p => Names(p, e.Answer))))
            return "bridge_in_both";
        return earlier.All(e => Found(Support(e))) ? "bridge_named_differently" : "behind_earlier_miss";
    }

    /// <summary>Whether a paragraph's title or text holds the words of <paramref name="name"/>, in order, whatever their case or punctuation.</summary>
    private static bool Names(Musique.Paragraph paragraph, string name) =>
        $" {Qa.Normal($"{paragraph.Title} {paragraph.Text}")} ".Contains($" {Qa.Normal(name)} ", StringComparison.Ordinal);

    [GeneratedRegex("#([1-9])", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex EarlierHop();

    /// <summary>The sample's ids the settings were not chosen on, in the sample's order.</summary>
    internal static IReadOnlyList<string> RestIds() => [.. Musique.SampleIds().Except(Musique.SampleIds(Musique.SpikeSampleFile), StringComparer.Ordinal)];

    /// <summary>The questions asked for, each with its hybrid results, the pool of the 300 they are searched in, its index and its tags.</summary>
    internal sealed record Loaded(
        List<Musique.Question> Questions, List<IReadOnlyList<KnowledgeChunk>> Hybrid, List<BenchDocument> Pool,
        Dictionary<string, List<MusiqueTags.Tag>> Tags, BenchIndex Index);

    internal static async Task<Loaded> LoadAsync(string directory, IReadOnlyList<string> ids, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var questions = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), Musique.SampleIds(), answerable: true);
        var byId = questions.ToDictionary(q => q.Id, StringComparer.Ordinal);
        var wanted = ids.Select(id => byId[id]).ToList();
        var pool = Musique.Pool(questions);
        var tagsFile = Path.Combine(root, MusiqueTags.TagsFile);
        if (!File.Exists(tagsFile))
            throw new FileNotFoundException($"{tagsFile} is missing: run musique <dir> tags first");
        var tags = JsonSerializer.Deserialize<Dictionary<string, List<MusiqueTags.Tag>>>(await File.ReadAllTextAsync(tagsFile, ct), Json)!;

        // Hybrid, once per question; followed links start from its results.
        var index = await BenchIndex.BuildAsync(directory, pool, ["title"], dateField: null, "musique_chunks", BenchStore.Memory, ct);
        var hybrid = new List<IReadOnlyList<KnowledgeChunk>>();
        foreach (var question in wanted)
            hybrid.Add(await index.Store.SearchAsync(question.Text, HybridSearch, ct));
        index.Embedder.Save();
        return new Loaded(wanted, hybrid, pool, tags, index);
    }

    /// <summary>The pool indexed with each paragraph's borrowed names.</summary>
    private static Task<BenchIndex> BorrowedIndexAsync(string directory, List<BenchDocument> pool, Dictionary<string, string> names, CancellationToken ct)
    {
        var documents = pool.Select(d => names.TryGetValue(d.Source, out var related)
            ? d with { Tags = new Dictionary<string, string>(d.Tags) { [RelatedField] = related } }
            : d).ToList();
        return BenchIndex.BuildAsync(directory, documents, ["title", RelatedField], dateField: null, "musique_borrowed_chunks", BenchStore.Memory, ct);
    }

    /// <summary>The settings <see cref="RunAsync"/> chose on the 40, read from <see cref="ResultsFile"/>.</summary>
    internal static async Task<(Settings Followed, int BorrowedCutOff, JsonNode Json)> ChosenAsync(string directory, CancellationToken ct)
    {
        var results = Path.Combine(Path.GetDirectoryName(directory)!, ResultsFile);
        if (!File.Exists(results))
            throw new FileNotFoundException($"{results} is missing: run musique <dir> spike first");
        var settings = JsonNode.Parse(await File.ReadAllTextAsync(results, ct))!["settings"]!;
        var followed = settings["followed_links"]!;
        return (new Settings((int)followed["cut_off"]!, (int)followed["hops"]!, (int)followed["seeds"]!, (double)followed["blend"]!),
            (int)settings["borrowed_names"]!["cut_off"]!, settings);
    }

    /// <summary>Each arm's ranked paragraphs, by source id, for every question loaded, with the settings given.</summary>
    internal static async Task<Dictionary<string, List<List<string>>>> RankedAsync(string directory, Loaded loaded, Settings followed, int borrowedCutOff, CancellationToken ct)
    {
        var ranked = Arms.ToDictionary(arm => arm, _ => new List<List<string>>(), StringComparer.Ordinal);
        var graph = await LinksAsync(loaded.Tags, followed.CutOff, ct);
        await using var borrowedIndex = await BorrowedIndexAsync(directory, loaded.Pool, Borrowed(loaded.Pool, loaded.Tags, borrowedCutOff), ct);
        for (var i = 0; i < loaded.Questions.Count; i++)
        {
            ranked["hybrid"].Add([.. loaded.Hybrid[i].Select(Retrieval.Source)]);
            ranked["followed_links"].Add([.. (await FollowAsync(loaded.Hybrid[i], graph, followed, ct)).Select(c => c.Source)]);
            ranked["borrowed_names"].Add([.. (await borrowedIndex.Store.SearchAsync(loaded.Questions[i].Text, HybridSearch, ct)).Select(Retrieval.Source)]);
        }
        borrowedIndex.Embedder.Save();
        return ranked;
    }

    /// <summary>
    /// The three arms on the sample's other questions (<see cref="RestIds"/>), with the settings in
    /// <see cref="ResultsFile"/> and none chosen here: over all of them, apart for those hybrid fails and passes, and by
    /// hop count.
    /// </summary>
    public static async Task<JsonObject> RestAsync(string directory, CancellationToken ct)
    {
        var (followed, borrowedCutOff, settings) = await ChosenAsync(directory, ct);
        var loaded = await LoadAsync(directory, RestIds(), ct);
        await using var index = loaded.Index;
        var ranked = await RankedAsync(directory, loaded, followed, borrowedCutOff, ct);
        var failing = loaded.Questions.Select((q, i) => !Score(q, failing: false, ranked["hybrid"][i]).All[^1]).ToList();
        var rows = Arms.ToDictionary(arm => arm, arm => loaded.Questions.Select((q, i) => Score(q, failing[i], ranked[arm][i])).ToList(), StringComparer.Ordinal);
        var arms = new JsonObject();
        foreach (var arm in Arms)
        {
            var figures = Summary(rows[arm]);
            figures["all"] = Figures(rows[arm]);
            figures["by_hops"] = new JsonObject(rows[arm].GroupBy(r => r.Id[..4]).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => KeyValuePair.Create(g.Key, (JsonNode?)Summary([.. g]))));
            arms[arm] = figures;
        }
        return new JsonObject
        {
            ["sample"] = loaded.Questions.Count,
            ["paragraphs"] = loaded.Pool.Count,
            ["model_calls"] = 0,
            ["settings"] = settings.DeepClone(),
            ["arms"] = arms,
            ["questions"] = new JsonArray([.. loaded.Questions.Select((q, i) => (JsonNode)new JsonObject
            {
                ["id"] = q.Id,
                ["group"] = failing[i] ? "failing" : "passing",
                ["supporting_ranks"] = new JsonObject(Arms.Select(arm => KeyValuePair.Create(arm, (JsonNode?)Ranks(rows[arm][i])))),
            })]),
        };
    }

    public static async Task<JsonObject> RunAsync(string directory, CancellationToken ct)
    {
        var loaded = await LoadAsync(directory, Musique.SampleIds(Musique.SpikeSampleFile), ct);
        await using var index = loaded.Index;
        var spike = loaded.Questions.Select((q, i) => (Question: q, Failing: i < Failing)).ToList();
        var (hybrid, pool, tags) = (loaded.Hybrid, loaded.Pool, loaded.Tags);
        var untagged = pool.Count(d => !tags.ContainsKey(d.Source));
        var hybridRows = spike.Select((s, i) => Score(s.Question, s.Failing, [.. hybrid[i].Select(Retrieval.Source)])).ToList();

        var grid = new JsonArray();
        (Settings Settings, List<Scored> Rows)? followed = null;
        foreach (var cutOff in CutOffs)
        {
            var graph = await LinksAsync(tags, cutOff, ct);
            foreach (var hops in HopCounts)
                foreach (var seeds in SeedCounts)
                {
                    // The blend does not change what is reached, so each question's activation is worked out once.
                    var activations = new List<Dictionary<string, double>>();
                    for (var i = 0; i < spike.Count; i++)
                        activations.Add(await ActivationAsync(hybrid[i], graph, hops, seeds, ct));
                    foreach (var blend in Blends)
                    {
                        var settings = new Settings(cutOff, hops, seeds, blend);
                        var rows = new List<Scored>();
                        for (var i = 0; i < spike.Count; i++)
                            rows.Add(Score(spike[i].Question, spike[i].Failing, [.. Blended(hybrid[i], activations[i], blend).Select(c => c.Source)]));
                        var rank = Rank(rows);
                        // Each link is held both ways in the graph; a pair of paragraphs is one link.
                        grid.Add(Row(settings, rank, graph.LinkCount / 2));
                        if (followed is null || Better(rank, Rank(followed.Value.Rows)))
                            followed = (settings, rows);
                    }
                }
        }

        var borrowedGrid = new JsonArray();
        (int CutOff, List<Scored> Rows)? borrowed = null;
        foreach (var cutOff in BorrowedCutOffs)
        {
            var names = Borrowed(pool, tags, cutOff);
            await using var borrowedIndex = await BorrowedIndexAsync(directory, pool, names, ct);
            var rows = new List<Scored>();
            foreach (var (question, failing) in spike)
                rows.Add(Score(question, failing, [.. (await borrowedIndex.Store.SearchAsync(question.Text, HybridSearch, ct)).Select(Retrieval.Source)]));
            borrowedIndex.Embedder.Save();
            var rank = Rank(rows);
            borrowedGrid.Add(new JsonObject
            {
                ["cut_off"] = cutOff,
                ["paragraphs_with_borrowed_names"] = names.Count,
                ["longest_borrowed_chars"] = names.Values.Select(n => n.Length).DefaultIfEmpty().Max(),
                ["passing_lost"] = rank.Lost,
                ["failing_all_supporting@20"] = rank.Gained,
                ["failing_supporting_recall@20"] = Math.Round(rank.Recall, 4),
            });
            if (borrowed is null || Better(rank, Rank(borrowed.Value.Rows)))
                borrowed = (cutOff, rows);
        }

        var (chosen, followedRows) = followed!.Value;
        var (borrowedCutOff, borrowedRows) = borrowed!.Value;
        var chosenGraph = await LinksAsync(tags, chosen.CutOff, ct);
        var candidates = new List<List<string>>();
        foreach (var results in hybrid)
            candidates.Add([.. (await FollowAsync(results, chosenGraph, chosen, ct)).Select(c => c.Source)]);
        return new JsonObject
        {
            ["sample"] = spike.Count,
            ["failing"] = Failing,
            ["paragraphs"] = pool.Count,
            ["untagged_paragraphs"] = untagged,
            ["model_calls"] = 0,
            ["search"] = "Hybrid, top 20, one result per paragraph",
            ["settings"] = new JsonObject
            {
                ["followed_links"] = new JsonObject
                {
                    ["cut_off"] = chosen.CutOff,
                    ["hops"] = chosen.Hops,
                    ["seeds"] = chosen.Seeds,
                    ["blend"] = chosen.Blend,
                },
                ["borrowed_names"] = new JsonObject { ["cut_off"] = borrowedCutOff },
                ["chosen_by"] = "on these 40: fewest passing questions losing a supporting paragraph from the top 20, then most failing questions with every one in it, then the failing questions' supporting recall at 20; the first in the grid's order on a tie",
                ["tag_weight"] = "ln(N / paragraphs holding it) / ln(N), N the tagged paragraphs; a link's weight 1 - product of (1 - weight) over the tags the two share; a tag is its text, compared exactly",
            },
            ["arms"] = new JsonObject
            {
                ["hybrid"] = Summary(hybridRows),
                ["followed_links"] = Summary(followedRows),
                ["borrowed_names"] = Summary(borrowedRows),
            },
            ["questions"] = new JsonArray([.. spike.Select((s, i) => (JsonNode)new JsonObject
            {
                ["id"] = s.Question.Id,
                ["group"] = s.Failing ? "failing" : "passing",
                ["question"] = s.Question.Text,
                ["answer"] = s.Question.Answer,
                ["followed_links_candidates"] = candidates[i].Count,
                ["hops"] = Hops(s.Question, hybrid[i], candidates[i]),
                ["supporting_ranks"] = new JsonObject
                {
                    ["hybrid"] = Ranks(hybridRows[i]),
                    ["followed_links"] = Ranks(followedRows[i]),
                    ["borrowed_names"] = Ranks(borrowedRows[i]),
                },
            })]),
            ["library_gaps"] = new JsonArray([.. LibraryGaps.Select(g => (JsonNode)g)]),
            ["followed_links_grid"] = grid,
            ["borrowed_names_grid"] = borrowedGrid,
        };
    }

    /// <summary>Each hop with its paragraph, why hybrid misses it, and its place among all of followed links' candidates (null when no link reaches it).</summary>
    private static JsonArray Hops(Musique.Question question, IReadOnlyList<KnowledgeChunk> hybrid, List<string> candidates)
    {
        var found = hybrid.Select(Retrieval.Source).ToHashSet(StringComparer.Ordinal);
        return new([.. question.Decomposition.Select(hop =>
        {
            var paragraph = question.Paragraphs.First(p => p.Idx == hop.SupportIdx);
            return (JsonNode)new JsonObject
            {
                ["question"] = hop.Text,
                ["answer"] = hop.Answer,
                ["title"] = paragraph.Title,
                ["source"] = Musique.Key(paragraph),
                ["miss"] = Miss(question, hop, found),
                ["followed_links_candidate_rank"] = candidates.IndexOf(Musique.Key(paragraph)) is var at and >= 0 ? at + 1 : null,
            };
        })]);
    }

    /// <summary>
    /// Answers on the 40, each asked once per arm in one run: over the first <see cref="AnswerTop"/> paragraphs of
    /// hybrid, of followed links and of borrowed names, with the settings in <see cref="ResultsFile"/>. A paragraph is
    /// given as it is in hybrid's index, whichever arm ranked it, so borrowed names are never in the context. Each arm's
    /// predictions go to the path <paramref name="predictions"/> gives for it, and the 40's own lines of the set to
    /// <paramref name="gold"/>, for MuSiQue's <c>evaluate_v1.0.py</c>.
    /// </summary>
    public static async Task<JsonObject> AnswersAsync(string directory, decimal maxCost, Func<string, string> predictions, string gold, CancellationToken ct)
    {
        var (followed, borrowedCutOff, settings) = await ChosenAsync(directory, ct);
        var loaded = await LoadAsync(directory, Musique.SampleIds(Musique.SpikeSampleFile), ct);
        await using var index = loaded.Index;
        var ranked = await RankedAsync(directory, loaded, followed, borrowedCutOff, ct);
        var result = await AskAsync(loaded, [.. Arms.Select(arm => (arm, ranked[arm]))], maxCost, predictions, gold, ct);
        result["settings"] = settings.DeepClone();
        return result;
    }

    /// <summary>
    /// Each question asked once per arm, over the arm's first <see cref="AnswerTop"/> paragraphs. Hybrid's are its own
    /// results; another arm's paragraph is given as it is in hybrid's index, whichever arm ranked it. Each arm's
    /// predictions go to the path <paramref name="predictions"/> gives for it, and the questions' own lines of the set
    /// to <paramref name="gold"/>.
    /// </summary>
    internal static async Task<JsonObject> AskAsync(
        Loaded loaded, IReadOnlyList<(string Arm, List<List<string>> Ranked)> arms, decimal maxCost, Func<string, string> predictions, string gold, CancellationToken ct)
    {
        var items = new List<(string Arm, Musique.Question Question, IReadOnlyList<KnowledgeChunk> Top)>();
        foreach (var (arm, ranked) in arms)
        {
            for (var i = 0; i < loaded.Questions.Count; i++)
            {
                var question = loaded.Questions[i];
                IReadOnlyList<KnowledgeChunk> top = [.. loaded.Hybrid[i].Take(AnswerTop)];
                if (arm != "hybrid")
                {
                    var chunks = new List<KnowledgeChunk>();
                    foreach (var source in ranked[i].Take(AnswerTop))
                        chunks.Add((await loaded.Index.Store.SearchAsync(question.Text, new SearchOptions { TopK = 1, Filter = new KnowledgeFilter { ["source"] = source } }, ct)).Single());
                    top = chunks;
                }
                items.Add((arm, question, top));
            }
        }

        var asked = await Qa.AskAllAsync(items, maxCost, item => new JsonObject { ["id"] = item.Question.Id }, (model, item) => Musique.AnswerAsync(model, item.Question, item.Top, ct), ct);
        var byArm = new JsonObject();
        foreach (var (arm, _) in arms)
        {
            var rows = items.Select((item, i) => (item.Arm, item.Question, Row: asked.Rows[i])).Where(r => r.Arm == arm).ToList();
            foreach (var (_, _, row) in rows)
                row?["arm"] = arm;
            await File.WriteAllLinesAsync(predictions(arm), rows.Select(r => Musique.Prediction(r.Question, r.Row)), ct);
            var answered = rows.Select(r => r.Row).OfType<JsonObject>().Where(r => r.ContainsKey("answer")).ToList();
            byArm[arm] = new JsonObject
            {
                ["answered"] = answered.Count,
                ["insufficient"] = Musique.Share(answered, r => (bool)r["insufficient"]!),
                ["all_supporting_in_context"] = Musique.Share(answered, r => (bool)r["all_supporting_in_context"]!),
            };
        }
        await File.WriteAllLinesAsync(gold, loaded.Questions.Select(q => q.Line), ct);

        var result = new JsonObject
        {
            ["sample"] = loaded.Questions.Count,
            ["top"] = AnswerTop,
            ["arms"] = byArm,
        };
        asked.Describe(result);
        return result;
    }

    private static JsonArray Ranks(Scored row) => new([.. row.Ranks.Select(r => r is { } at ? (JsonNode)at : null)]);

    private static JsonObject Row(Settings settings, (int Lost, int Gained, double Recall) rank, int links) => new()
    {
        ["cut_off"] = settings.CutOff,
        ["links"] = links,
        ["hops"] = settings.Hops,
        ["seeds"] = settings.Seeds,
        ["blend"] = settings.Blend,
        ["passing_lost"] = rank.Lost,
        ["failing_all_supporting@20"] = rank.Gained,
        ["failing_supporting_recall@20"] = Math.Round(rank.Recall, 4),
    };

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
}
