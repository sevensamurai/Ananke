using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Orchestration.Knowledge;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// A BEIR set as <c>fetch.py beir-…</c> fetches it (<c>corpus.jsonl.gz</c>, <c>queries.jsonl.gz</c>, <c>test.tsv</c>),
/// scored as BEIR scores it: nDCG@10 and Recall@100 on the test queries, averaged over every query with a judgement.
/// Each document is indexed under its id with its title on its chunks; a query is searched once for the top 100
/// documents (one result per document), and the first 10 of them are the top 10. No model call.
/// </summary>
internal static class Beir
{
    public const int Deep = 100;

    private const long MaxBytes = 512L * 1024 * 1024;

    internal sealed record Document(
        [property: System.Text.Json.Serialization.JsonPropertyName("_id")] string Id, string? Title, string Text);

    private sealed record QueryLine(
        [property: System.Text.Json.Serialization.JsonPropertyName("_id")] string Id, string Text);

    public static async Task<JsonObject> RunAsync(string directory, BenchStore where, CancellationToken ct)
    {
        var documents = ReadLines<Document>(Path.Combine(directory, "corpus.jsonl.gz"));
        var judged = Judgements(Path.Combine(directory, "test.tsv"));
        var queries = ReadLines<QueryLine>(Path.Combine(directory, "queries.jsonl.gz"))
            .Where(q => judged.ContainsKey(q.Id)).ToList();
        if (queries.Count == 0)
            throw new InvalidDataException($"{directory}: no query in queries.jsonl.gz has a judgement in test.tsv");
        var table = new string([.. Path.GetFileName(directory).Select(c => char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_')]) + "_chunks";

        var indexed = documents
            .Select(d => new BenchDocument(d.Id, d.Text,
                string.IsNullOrWhiteSpace(d.Title) ? new Dictionary<string, string>() : new Dictionary<string, string> { ["title"] = d.Title }))
            .ToList();

        await using var index = await BenchIndex.BuildAsync(directory, indexed, ["title"], dateField: null, table, where, ct);

        var byMode = new JsonObject();
        foreach (var mode in Retrieval.Modes)
        {
            var ndcg = new List<double>();
            var recall = new List<double>();
            var clock = Stopwatch.StartNew();
            foreach (var query in queries)
            {
                ct.ThrowIfCancellationRequested();
                var found = await index.Store.SearchAsync(query.Text, new SearchOptions { Mode = mode, TopK = Deep, MaxPerSource = 1 }, ct);
                var ranked = found.Select(Retrieval.Source).ToList();
                ndcg.Add(Ndcg(ranked, judged[query.Id], 10));
                recall.Add(Recall(ranked, judged[query.Id], Deep));
            }
            index.Embedder.Save();
            byMode[mode.ToString()] = new JsonObject
            {
                ["queries"] = queries.Count,
                ["ndcg@10"] = Math.Round(ndcg.Average(), 4),
                ["recall@100"] = Math.Round(recall.Average(), 4),
                ["search_seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1),
                ["search_ms_per_query"] = Math.Round(clock.Elapsed.TotalMilliseconds / queries.Count, 1),
            };
        }
        return new JsonObject
        {
            ["set"] = Path.GetFileName(directory),
            ["store"] = where.ToString().ToLowerInvariant(),
            ["documents"] = indexed.Count,
            ["chunks"] = index.Chunks,
            ["max_chunk_chars"] = index.MaxChunkChars,
            ["fields_on_chunks"] = new JsonArray("title"),
            ["index_seconds"] = Math.Round(index.Took.TotalSeconds, 1),
            ["by_mode"] = byMode,
        };
    }

    /// <summary>
    /// nDCG at <paramref name="k"/> as trec_eval computes it: each result's judged grade as its gain (0 when unjudged),
    /// discounted by log2(rank + 1), over the same sum for the judgements in the best order. A document ranked twice
    /// counts at its first rank only.
    /// </summary>
    internal static double Ndcg(IReadOnlyList<string> ranked, IReadOnlyDictionary<string, int> grades, int k)
    {
        static double Dcg(IEnumerable<int> gains) => gains.Select((g, i) => g / Math.Log2(i + 2)).Sum();
        var ideal = Dcg(grades.Values.Where(g => g > 0).OrderDescending().Take(k));
        return ideal == 0 ? 0 : Dcg(ranked.Distinct(StringComparer.Ordinal).Take(k).Select(id => Math.Max(0, grades.GetValueOrDefault(id)))) / ideal;
    }

    /// <summary>The share of the documents judged relevant (grade above 0) that are in the top <paramref name="k"/>.</summary>
    internal static double Recall(IReadOnlyList<string> ranked, IReadOnlyDictionary<string, int> grades, int k)
    {
        var relevant = grades.Where(g => g.Value > 0).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        return relevant.Count == 0 ? 0 : (double)ranked.Take(k).Distinct(StringComparer.Ordinal).Count(relevant.Contains) / relevant.Count;
    }

    /// <summary>A BEIR judgements file: a header line, then query id, document id and grade, tab-separated.</summary>
    internal static Dictionary<string, Dictionary<string, int>> Judgements(string file)
    {
        var judged = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (var line in File.ReadLines(Checked(file)).Skip(1))
        {
            var parts = line.Split('\t');
            if (parts.Length != 3)
                continue;
            if (!judged.TryGetValue(parts[0], out var grades))
                judged[parts[0]] = grades = new Dictionary<string, int>(StringComparer.Ordinal);
            grades[parts[1]] = int.Parse(parts[2], CultureInfo.InvariantCulture);
        }
        return judged;
    }

    private static List<T> ReadLines<T>(string file)
    {
        using var reader = new StreamReader(new GZipStream(File.OpenRead(Checked(file)), CompressionMode.Decompress));
        var items = new List<T>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length > 0)
                items.Add(JsonSerializer.Deserialize<T>(line, Json)!);
        }
        return items;
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static string Checked(string file)
    {
        var info = new FileInfo(file);
        if (!info.Exists || info.Length > MaxBytes || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"{file} is missing, a link, or over {MaxBytes} bytes");
        return file;
    }
}
