using System.Text.Json.Nodes;
using Ananke.Orchestration.Knowledge;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Retrieval on every query that has evidence, in each search mode, with no model call. A retrieved chunk is relevant
/// when its article is one of the query's evidence articles; a fact is found when a top-k chunk contains its text.
/// Each query is searched twice: the top 10 for the scores, and the top 100 for the rank at which each evidence
/// article first appears, written per query so a miss can be read later.
/// </summary>
internal static class Retrieval
{
    public static readonly SearchMode[] Modes = [SearchMode.Dense, SearchMode.Sparse, SearchMode.Hybrid];

    public const int Deep = 100;

    /// <summary>How a query is searched.</summary>
    public enum Variant
    {
        /// <summary>One search, as a product would run it.</summary>
        Plain,

        /// <summary>One search, filtered in the store to the outlets the question names.</summary>
        OutletFilter,

        /// <summary>One search per outlet the question names, filtered to it, then merged by taking each one's next result in turn.</summary>
        OutletSplit,
    }

    public static async Task<(JsonObject ByMode, JsonArray Queries)> RunAsync(
        BenchIndex index, IReadOnlyList<Query> queries, int? maxPerSource, bool join, CancellationToken ct,
        Variant variant = Variant.Plain, IReadOnlyList<SearchMode>? modes = null)
    {
        var withEvidence = queries.Select((q, i) => (Query: q, Id: i)).Where(x => x.Query.Evidence.Count > 0).ToList();
        var outlets = Corpus.Articles(index.DataDirectory).Select(a => a.Source).Distinct(StringComparer.Ordinal).ToList();
        var byMode = new JsonObject();
        var perQuery = new JsonArray();
        foreach (var mode in modes ?? Modes)
        {
            var rows = new List<Row>();
            foreach (var (query, id) in withEvidence)
            {
                ct.ThrowIfCancellationRequested();
                var named = variant == Variant.Plain ? [] : Named(query.Text, outlets);
                var top = await SearchAsync(index, query.Text, mode, 10, maxPerSource, join, variant, named, ct);
                var deep = await SearchAsync(index, query.Text, mode, Deep, maxPerSource, join, variant, named, ct);
                rows.Add(Score(query, top));
                perQuery.Add(Detail(mode, id, query, top, deep));
            }
            index.Embedder.Save();

            var types = new JsonObject();
            foreach (var group in rows.GroupBy(r => r.Type).OrderBy(g => g.Key, StringComparer.Ordinal))
                types[group.Key] = Summary([.. group]);
            var summary = Summary(rows);
            summary["by_type"] = types;
            byMode[mode.ToString()] = summary;
        }
        return (byMode, perQuery);
    }

    private static async Task<IReadOnlyList<KnowledgeChunk>> SearchAsync(
        BenchIndex index, string text, SearchMode mode, int k, int? maxPerSource, bool join, Variant variant,
        IReadOnlyList<string> named, CancellationToken ct)
    {
        SearchOptions Options(KnowledgeFilter? filter) => new()
        {
            Mode = mode,
            TopK = k,
            MaxPerSource = maxPerSource,
            JoinPerSource = join,
            Filter = filter,
        };
        if (variant == Variant.Plain || named.Count == 0)
            return await index.Store.SearchAsync(text, Options(null), ct);
        if (variant == Variant.OutletFilter)
            return await index.Store.SearchAsync(text, Options(new KnowledgeFilter { AnyOf = { ["outlet"] = named } }), ct);

        var lists = new List<IReadOnlyList<KnowledgeChunk>>();
        foreach (var outlet in named)
            lists.Add(await index.Store.SearchAsync(text, Options(new KnowledgeFilter { ["outlet"] = outlet }), ct));
        var merged = new List<KnowledgeChunk>();
        for (var rank = 0; merged.Count < k && lists.Any(l => rank < l.Count); rank++)
        {
            foreach (var list in lists.Where(l => rank < l.Count))
            {
                if (merged.Count < k)
                    merged.Add(list[rank]);
            }
        }
        return merged;
    }

    /// <summary>
    /// The corpus's outlets the question names: the full name, or the part before <c> | </c> or <c> - </c>
    /// (<c>Cnbc | World Business News Leader</c> is named as <c>CNBC</c>), compared without case.
    /// </summary>
    internal static IReadOnlyList<string> Named(string question, IReadOnlyList<string> outlets)
    {
        var text = question.ToLowerInvariant();
        return [.. outlets.Where(o =>
        {
            var name = o.ToLowerInvariant();
            var shortName = name.Split([" | ", " - "], StringSplitOptions.None)[0].Trim();
            return text.Contains(name, StringComparison.Ordinal) || (shortName.Length >= 3 && text.Contains(shortName, StringComparison.Ordinal));
        })];
    }

    internal sealed record Row(string Type, double EvidenceRecall4, double EvidenceRecall10, bool All4, bool All10, double Mrr10, double FactRecall4, double FactRecall10, int Distinct6, int Evidence);

    internal static Row Score(Query query, IReadOnlyList<KnowledgeChunk> top)
    {
        var evidence = query.Evidence.Select(e => e.Url).ToHashSet(StringComparer.Ordinal);
        var sources = top.Select(Source).ToList();
        double Recall(int k) => (double)evidence.Count(sources.Take(k).Contains) / evidence.Count;
        bool All(int k) => evidence.All(sources.Take(k).Contains);
        var first = sources.FindIndex(evidence.Contains);
        double Facts(int k)
        {
            var texts = top.Take(k).Select(c => Normal(c.Text)).ToList();
            return (double)query.Evidence.Count(e => texts.Any(t => t.Contains(Normal(e.Fact), StringComparison.Ordinal))) / query.Evidence.Count;
        }
        return new Row(query.Type, Recall(4), Recall(10), All(4), All(10), first < 0 ? 0 : 1.0 / (first + 1), Facts(4), Facts(10),
            sources.Take(6).Distinct(StringComparer.Ordinal).Count(), evidence.Count);
    }

    /// <summary>
    /// One query in one mode: for each evidence item, the rank (from 1) of the first result from its article within
    /// the top 100 and the rank of the first top-10 result holding its fact, both null when absent; and the top 10.
    /// </summary>
    internal static JsonObject Detail(SearchMode mode, int id, Query query, IReadOnlyList<KnowledgeChunk> top, IReadOnlyList<KnowledgeChunk> deep)
    {
        var deepSources = deep.Select(Source).ToList();
        var topTexts = top.Select(c => Normal(c.Text)).ToList();
        int? Rank(int index) => index < 0 ? null : index + 1;
        return new JsonObject
        {
            ["mode"] = mode.ToString(),
            ["id"] = id,
            ["type"] = query.Type,
            ["evidence"] = new JsonArray([.. query.Evidence.Select(e => (JsonNode)new JsonObject
            {
                ["url"] = e.Url,
                ["outlet"] = e.Source,
                ["published_at"] = e.Published_at,
                ["article_rank"] = Rank(deepSources.IndexOf(e.Url)),
                ["fact_rank"] = Rank(topTexts.FindIndex(t => t.Contains(Normal(e.Fact), StringComparison.Ordinal))),
            })]),
            ["top10"] = new JsonArray([.. top.Select(c => (JsonNode)new JsonObject
            {
                ["url"] = Source(c),
                ["outlet"] = c.Metadata.GetValueOrDefault("outlet", ""),
                ["score"] = Math.Round(c.Score, 5),
            })]),
        };
    }

    internal static string Source(KnowledgeChunk chunk) => chunk.Metadata.GetValueOrDefault("source", "");

    internal static string Normal(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    private static JsonObject Summary(IReadOnlyList<Row> rows) => new()
    {
        ["queries"] = rows.Count,
        ["evidence_recall@4"] = Math.Round(rows.Average(r => r.EvidenceRecall4), 4),
        ["evidence_recall@10"] = Math.Round(rows.Average(r => r.EvidenceRecall10), 4),
        ["all_evidence@4"] = Math.Round(rows.Average(r => r.All4 ? 1.0 : 0), 4),
        ["all_evidence@10"] = Math.Round(rows.Average(r => r.All10 ? 1.0 : 0), 4),
        ["mrr@10"] = Math.Round(rows.Average(r => r.Mrr10), 4),
        ["fact_recall@4"] = Math.Round(rows.Average(r => r.FactRecall4), 4),
        ["fact_recall@10"] = Math.Round(rows.Average(r => r.FactRecall10), 4),
        ["distinct_articles_in_top6"] = Math.Round(rows.Average(r => r.Distinct6), 2),
        ["top6_from_fewer_articles_than_the_evidence"] = Math.Round(rows.Average(r => r.Distinct6 < r.Evidence ? 1.0 : 0), 4),
    };
}
