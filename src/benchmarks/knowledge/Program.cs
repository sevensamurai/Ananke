using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Knowledge;

// dotnet run -- retrieval <dir> [fields] [maxPerSource] [variant] [modes]      every query, no model call; variant
//                                                     Plain, OutletFilter or OutletSplit; modes e.g. Sparse,Hybrid
// dotnet run -- qa <dir> [fields] [perType] [top] [mode] [maxCost] [maxPerSource] [gold] [--held-out]  a sample per
//                                                     type, one call each; "gold" hands the model the evidence
//                                                     sentences, no search; --held-out samples only queries outside
//                                                     the 50 per type the search settings were tuned on
// dotnet run -- rescore <results-qa-….json>                                    the saved answers scored again, no call
// dotnet run -- beir <dir>                            a BEIR set (fetch.py beir-…): nDCG@10 and Recall@100 on its test
//                                                     queries in each search mode, no model call
// dotnet run -- musique <dir> retrieval|answers|unanswerable [maxCost]   MuSiQue's dev sample (fetch.py musique):
//                                                     supporting paragraphs in the top 5, 10 and 20 in each search
//                                                     mode, no model call; or answers on MuSiQue-Ans, written for its
//                                                     evaluate_v1.0.py; or MuSiQue-Full's unanswerable questions
// retrieval, qa, beir and musique take, anywhere: --store memory|postgres (default memory; musique's answers and
// unanswerable run in memory only) and --label <text> (added to the results' name).
//
// [maxPerSource] is a number of chunks per article, or a number then "j" to join them into one result (2j).
// <dir> holds what fetch.py multihop fetched; the embedding model is in <dir>/../bge-small-en-v1.5 (fetch.py model).
// [fields] are the header fields put on chunks, comma-separated, or "none" (default title,source,published_at). Defaults for qa: 25 per type, top 6, Hybrid, $0.20. The whole run has a
// deadline. Results go to <dir>/../results-<command>-<label>.json (beir: results-<dir's name>.json); retrieval also writes each query's evidence ranks
// to results-retrieval-<label>-queries.json. --store postgres builds the index in the table multihop_chunks (beir:
// <dir's name>_chunks), emptied first, on the server whose connection string is in KNOWLEDGE_BENCH_POSTGRES. qa reads its OpenRouter key from
// OPENROUTER_API_KEY.

var store = (Option(ref args, "--store") ?? "memory").ToLowerInvariant();
var where = store switch
{
    "memory" => BenchStore.Memory,
    "postgres" => BenchStore.Postgres,
    _ => throw new ArgumentException($"--store is memory or postgres, not '{store}'"),
};
var runLabel = Option(ref args, "--label");
var heldOut = Array.IndexOf(args, "--held-out") >= 0;
args = [.. args.Where(a => a != "--held-out")];
// Checked before the run, since the results are written only once it has finished.
if (runLabel is not null && (runLabel.Length == 0 || runLabel.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) >= 0))
    throw new ArgumentException($"--label '{runLabel}' must be a non-empty file name part, without path separators");
if (args.Length < 2)
    throw new ArgumentException("usage: <retrieval|qa|rescore|beir|musique> <directory|file> [fields] [perType] [top] [mode] [maxCost] [--store memory|postgres] [--label text]");
// Without its trailing separator, so the directory's name and its parent are those of the directory itself.
var (command, directory) = (args[0], Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1])));
if (heldOut && command != "qa")
    throw new ArgumentException($"--held-out samples qa's questions; {command} takes every query");
var indented = new JsonSerializerOptions { WriteIndented = true };
if (command == "rescore")
{
    Console.WriteLine(Rescore(directory).ToJsonString(indented));
    return;
}

if (command == "beir")
{
    using var beirDeadline = new CancellationTokenSource(TimeSpan.FromHours(12));
    var beir = await Beir.RunAsync(directory, where, beirDeadline.Token);
    var beirOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-{Path.GetFileName(directory)}{RunSuffix()}.json");
    await File.WriteAllTextAsync(beirOutput, beir.ToJsonString(indented));
    Console.WriteLine(beir.ToJsonString(indented));
    Console.WriteLine($"→ {beirOutput}");
    return;
}

if (command == "musique")
{
    var part = args.ElementAtOrDefault(2) ?? throw new ArgumentException("musique <dir> retrieval|answers|unanswerable [maxCost]");
    if (part is not ("retrieval" or "answers" or "unanswerable"))
        throw new ArgumentException($"musique runs retrieval, answers or unanswerable, not '{part}'");
    if (part != "retrieval" && where != BenchStore.Memory)
        throw new ArgumentException($"musique {part} runs in memory; --store postgres is for retrieval");
    var maxCost = decimal.Parse(args.ElementAtOrDefault(3) ?? "0.20", System.Globalization.CultureInfo.InvariantCulture);
    var root = Path.GetDirectoryName(directory)!;
    var name = $"musique-{part}{RunSuffix()}";
    using var musiqueDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(90));
    var musique = part switch
    {
        "retrieval" => await Musique.RetrievalAsync(directory, where, musiqueDeadline.Token),
        "answers" => await Musique.AnswersAsync(directory, maxCost, Path.Combine(root, $"predictions-{name}.jsonl"),
            Path.Combine(root, "musique-sample-ans.jsonl"), musiqueDeadline.Token),
        "unanswerable" => await Musique.UnanswerableAsync(directory, maxCost, musiqueDeadline.Token),
        _ => throw new ArgumentException($"musique runs retrieval, answers or unanswerable, not '{part}'"),
    };
    if (musique["queries"] is JsonNode perQuestion)
    {
        musique.Remove("queries");
        await File.WriteAllTextAsync(Path.Combine(root, $"results-{name}-queries.json"), perQuestion.ToJsonString());
    }
    var musiqueOutput = Path.Combine(root, $"results-{name}.json");
    await File.WriteAllTextAsync(musiqueOutput, musique.ToJsonString(indented));
    musique.Remove("rows");
    Console.WriteLine(musique.ToJsonString(indented));
    Console.WriteLine($"→ {musiqueOutput}");
    // MuSiQue's script scores every line of the sample, so a question with no answer would count as a wrong one.
    if (part == "answers" && ((int)musique["failed"]! > 0 || (int)musique["not_asked"]! > 0))
        Console.WriteLine($"{(int)musique["failed"]!} failed and {(int)musique["not_asked"]!} not asked: MuSiQue's script would score them as wrong answers");
    else if (part == "answers")
        Console.WriteLine($"Scored by MuSiQue's script: cd {directory} && python3 evaluate_v1.0.py {Path.Combine(root, $"predictions-{name}.jsonl")} {Path.Combine(root, "musique-sample-ans.jsonl")}");
    return;
}

var fieldsArg = args.ElementAtOrDefault(2) ?? "title,source,published_at";
IReadOnlyList<string> fields = fieldsArg == "none" ? [] : fieldsArg.Split(',');

using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(90));
await using var index = await BenchIndex.BuildAsync(directory, fields, where, deadline.Token);
var queries = Corpus.Queries(directory);
var results = new JsonObject
{
    ["store"] = store,
    ["fields_on_chunks"] = new JsonArray([.. fields.Select(f => (JsonNode)f)]),
    ["chunks"] = index.Chunks,
    ["max_chunk_chars"] = index.MaxChunkChars,
    ["index_seconds"] = Math.Round(index.Took.TotalSeconds, 1),
};

string label;
if (command == "retrieval")
{
    var (maxPerSource, join) = PerSource(args.ElementAtOrDefault(3));
    results["max_per_source"] = maxPerSource;
    results["join_per_source"] = join;
    var variant = Enum.Parse<Retrieval.Variant>(args.ElementAtOrDefault(4) ?? "Plain");
    IReadOnlyList<SearchMode>? modes = args.ElementAtOrDefault(5) is { } m ? [.. m.Split(',').Select(Enum.Parse<SearchMode>)] : null;
    var (byMode, perQuery) = await Retrieval.RunAsync(index, queries, maxPerSource, join, deadline.Token, variant, modes);
    results["variant"] = variant.ToString();
    results["by_mode"] = byMode;
    label = $"{fieldsArg.Replace(',', '+')}{(maxPerSource is { } n ? $"-per{n}{(join ? "j" : "")}" : "")}{(variant == Retrieval.Variant.Plain ? "" : $"-{variant}")}{RunSuffix()}";
    var queriesFile = Path.Combine(Path.GetDirectoryName(directory)!, $"results-retrieval-{label}-queries.json");
    await File.WriteAllTextAsync(queriesFile, perQuery.ToJsonString());
    Console.WriteLine($"→ {queriesFile}");
}
else if (command == "qa")
{
    var settings = new Qa.Settings(
        PerType: int.Parse(args.ElementAtOrDefault(3) ?? "25", System.Globalization.CultureInfo.InvariantCulture),
        Top: int.Parse(args.ElementAtOrDefault(4) ?? "6", System.Globalization.CultureInfo.InvariantCulture),
        Mode: Enum.Parse<SearchMode>(args.ElementAtOrDefault(5) ?? "Hybrid"),
        MaxCost: decimal.Parse(args.ElementAtOrDefault(6) ?? "0.20", System.Globalization.CultureInfo.InvariantCulture),
        MaxPerSource: PerSource(args.ElementAtOrDefault(7)).Max,
        Join: PerSource(args.ElementAtOrDefault(7)).Join,
        Gold: args.ElementAtOrDefault(8) == "gold",
        HeldOut: heldOut);
    results["settings"] = JsonSerializer.SerializeToNode(settings);
    results["qa"] = await Qa.RunAsync(index, queries, settings, deadline.Token);
    label = $"{fieldsArg.Replace(',', '+')}-{settings.Mode}-top{settings.Top}-{settings.PerType}{(settings.MaxPerSource is { } n ? $"-per{n}{(settings.Join ? "j" : "")}" : "")}{(settings.Gold ? "-gold" : "")}{(settings.HeldOut ? "-heldout" : "")}{RunSuffix()}";
}
else
{
    throw new ArgumentException($"unknown command '{command}'");
}

var output = Path.Combine(Path.GetDirectoryName(directory)!, $"results-{command}-{label}.json");
await File.WriteAllTextAsync(output, results.ToJsonString(indented));
var shown = results.DeepClone().AsObject();
if (shown["qa"] is JsonObject qa)
    qa.Remove("rows");
Console.WriteLine(shown.ToJsonString(indented));
Console.WriteLine($"→ {output}");

// The store (when not memory) and the run's label, added to the results' names.
string RunSuffix() => $"{(where != BenchStore.Memory ? $"-{store}" : "")}{(runLabel is null ? "" : $"-{runLabel}")}";

// Takes "--name value" out of the arguments and returns the value, or null when it isn't there.
static string? Option(ref string[] args, string name)
{
    var at = Array.IndexOf(args, name);
    if (at < 0)
        return null;
    if (at + 1 >= args.Length)
        throw new ArgumentException($"{name} needs a value");
    var value = args[at + 1];
    args = [.. args[..at], .. args[(at + 2)..]];
    if (Array.IndexOf(args, name) >= 0)
        throw new ArgumentException($"{name} is given twice");
    return value;
}

// "2" → at most two chunks per article; "2j" → up to two, joined into one result per article.
static (int? Max, bool Join) PerSource(string? text) =>
    text is null ? (null, false)
    : text.EndsWith('j') ? (int.Parse(text[..^1], System.Globalization.CultureInfo.InvariantCulture), true)
    : (int.Parse(text, System.Globalization.CultureInfo.InvariantCulture), false);

// The saved answers of a QA run scored again by every rule, overall and by type, without calling the model.
static JsonObject Rescore(string file)
{
    var rows = JsonNode.Parse(File.ReadAllText(file))!["qa"]!["rows"]!.AsArray()
        .OfType<JsonObject>().Where(r => r.ContainsKey("answer")).ToList();
    foreach (var row in rows)
    {
        var (answer, gold) = ((string)row["answer"]!, (string)row["gold"]!);
        row["official"] = Qa.Official(answer, gold);
        row["official_words"] = Qa.OfficialWords(answer, gold);
        row["strict"] = Qa.Strict(answer, gold);
    }
    var result = Qa.Scores(rows);
    var byType = new JsonObject();
    foreach (var group in rows.GroupBy(r => (string)r["type"]!).OrderBy(g => g.Key, StringComparer.Ordinal))
        byType[group.Key] = Qa.Scores([.. group]);
    result["by_type"] = byType;
    result["changed_by_words"] = new JsonArray([.. rows.Where(r => (bool)r["official_words"]! != (bool)r["official"]!)
        .Select(r => (JsonNode)$"{r["gold"]} <- {r["answer"]}")]);
    return result;
}
