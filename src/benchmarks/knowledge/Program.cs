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
// dotnet run -- musique <dir> retrieval|answers|unanswerable|tags|spike|spike-rest|spike-answers|spike-lanes|spike-lanes-answers|agent|supporting|entities|entity-search|entity-answers|notes [maxCost]
//                                                     MuSiQue's dev sample (fetch.py
//                                                     musique): supporting paragraphs in the top 5, 10 and 20 in each
//                                                     search mode, no model call; or answers on MuSiQue-Ans, written
//                                                     for its evaluate_v1.0.py; or MuSiQue-Full's unanswerable
//                                                     questions; or the pooled paragraphs' names, places and dates, one
//                                                     call each; or the tag and search spike's arms on its 40
//                                                     questions over those tags, no model call; or those arms on the sample's
//                                                     other 260 with the settings chosen on the 40, no model call;
//                                                     or answers on the 40 over those arms; or the 22 questions
//                                                     of musique-lanes-sample.txt in each arm's first six and in
//                                                     two lanes, search results and linked paragraphs, no model
//                                                     call; or answers on the 22 for hybrid and the best layout;
//                                                     or the 40 answered after one search and by an agent that
//                                                     searches again (agent [maxCost] [first n questions]; with
//                                                     --whole-sample the 300 in place of the 40, with
//                                                     --retry-failed only what the label's run failed);
//                                                     or the 300 asked twice with only their supporting
//                                                     paragraphs in the context; or the pooled paragraphs'
//                                                     entities read in windows (entities [maxCost] [maxTokens],
//                                                     default 2000), aliases merged, against the recorded tags;
//                                                     or the library's entity search on the 40 and the 260
//                                                     beside hybrid and followed links (entity-search [maxCost]);
//                                                     or answers on the 40 over hybrid's and its six;
//                                                     or the 40's paragraphs noted as rows and searched by
//                                                     connecting them (notes [maxCost] probe|compare|pool cold|sticky);
//                                                     or that reading replayed from its cache, no call, and written
//                                                     as text a bench loads back (notes export <folder>);
//                                                     or searches A to E tried and scored on that text alone
//                                                     (notes bench <folder> [maxCost] [probe]);
//                                                     or the 730 read again with every name a who by id,
//                                                     written as text with the tree of those links
//                                                     (notes linked probe|pool <folder> [maxCost]);
//                                                     or D2, browsing that tree, and D on its rows, scored as
//                                                     the bench scores (notes tree <folder> [maxCost] [probe]);
//                                                     or what a notes folder links, no model call
//                                                     (notes links <folder>...);
//                                                     or the ten questions' paragraphs read with every thing a row
//                                                     mentions a who with a note, each article reviewed by the model,
//                                                     and the row tree's walk beside that of an earlier notes folder
//                                                     (notes mentions probe|ten <folder> <before folder> [maxCost]);
//                                                     or the same paragraphs read with every name a row writes an
//                                                     entry of its article, the model making one what is one thing,
//                                                     per article then over all, and the walk by entry ids
//                                                     (notes entries probe|ten|forty-probe|forty <folder> <before folder> [maxCost])
// dotnet run -- frames <dir> baseline|probe [maxCost]  FRAMES' 50 questions (fetch.py frames): gold articles found by
//                                                     hybrid and answers three ways, or the notepad's price on 5 articles
//                                                     (frames <dir> notes probe|twelve <folder> [maxCost]: the notepad
//                                                     on 12 questions' articles, or on question 49's two, as local text;
//                                                     frames <dir> structure probe|twelve <folder> [maxCost]: those notes
//                                                     as a structure of names, things and bits, settled a name at a time;
//                                                     frames <dir> search probe|twelve <folder> [maxCost]: that
//                                                     structure searched, a question read into rows with blanks;
//                                                     frames <dir> fresh probe|run <folder> [maxCost]: ten other
//                                                     questions read, settled and searched in one run)
// dotnet run -- schema-delay <dir> [maxCost] [questions] [skip]  the time to the first text of Claude's reply to
//                                                     entity search's requests, first and repeated, and the replies
//                                                     naming no entity offered, on MuSiQue's questions
//                                                     past the first [skip] (SchemaDelay; default 0.20, 20 and 0)
// retrieval, qa, beir and musique take, anywhere: --store memory|postgres (default memory; musique's answers,
// unanswerable, tags, spike-…, agent, supporting, entities and entity-… run in memory only) and --label <text> (added to the results' name; not
// for musique's spike, whose results spike-rest and spike-answers read by name).
//
// [maxPerSource] is a number of chunks per article, or a number then "j" to join them into one result (2j).
// <dir> holds what fetch.py multihop fetched; the embedding model is in <dir>/../bge-small-en-v1.5 (fetch.py model).
// [fields] are the header fields put on chunks, comma-separated, or "none" (default title,source,published_at). Defaults for qa: 25 per type, top 6, Hybrid, $0.20. The whole run has a
// deadline. Results go to <dir>/../results-<command>-<label>.json (beir: results-<dir's name>.json); retrieval also writes each query's evidence ranks
// to results-retrieval-<label>-queries.json. --store postgres builds the index in the table multihop_chunks (beir:
// <dir's name>_chunks), emptied first, on the server whose connection string is in KNOWLEDGE_BENCH_POSTGRES. qa reads its OpenRouter key from
// OPENROUTER_API_KEY; a model's provider, model and key are set per role (ModelRole).

var store = (Option(ref args, "--store") ?? "memory").ToLowerInvariant();
var where = store switch
{
    "memory" => BenchStore.Memory,
    "postgres" => BenchStore.Postgres,
    _ => throw new ArgumentException($"--store is memory or postgres, not '{store}'"),
};
var runLabel = Option(ref args, "--label");
var heldOut = Array.IndexOf(args, "--held-out") >= 0;
var wholeSample = Array.IndexOf(args, "--whole-sample") >= 0;
var retryFailed = Array.IndexOf(args, "--retry-failed") >= 0;
args = [.. args.Where(a => a is not ("--held-out" or "--whole-sample" or "--retry-failed"))];
// Checked before the run, since the results are written only once it has finished.
if (runLabel is not null && (runLabel.Length == 0 || runLabel.IndexOfAny([.. Path.GetInvalidFileNameChars(), '/', '\\']) >= 0))
    throw new ArgumentException($"--label '{runLabel}' must be a non-empty file name part, without path separators");
if (args.Length < 2)
    throw new ArgumentException("usage: <retrieval|qa|rescore|beir|musique|frames|schema-delay> <directory|file> [fields] [perType] [top] [mode] [maxCost] [--store memory|postgres] [--label text]");
// Without its trailing separator, so the directory's name and its parent are those of the directory itself.
var (command, directory) = (args[0], Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1])));
if (heldOut && command != "qa")
    throw new ArgumentException($"--held-out samples qa's questions; {command} takes every query");
if ((wholeSample || retryFailed) && (command != "musique" || args.ElementAtOrDefault(2) != "agent"))
    throw new ArgumentException("--whole-sample and --retry-failed are for musique's agent");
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

if (command == "schema-delay")
{
    int Count(int at, int otherwise) => args.ElementAtOrDefault(at) is { } n ? int.Parse(n, System.Globalization.CultureInfo.InvariantCulture) : otherwise;
    using var delayDeadline = new CancellationTokenSource(TimeSpan.FromHours(1));
    var delay = await SchemaDelay.RunAsync(directory,
        decimal.Parse(args.ElementAtOrDefault(2) ?? "0.20", System.Globalization.CultureInfo.InvariantCulture), Count(3, 20), Count(4, 0), delayDeadline.Token);
    var delayOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-schema-delay{RunSuffix()}.json");
    await File.WriteAllTextAsync(delayOutput, delay.ToJsonString(indented));
    delay.Remove("rows");
    Console.WriteLine(delay.ToJsonString(indented));
    Console.WriteLine($"→ {delayOutput}");
    return;
}

// frames <dir> baseline|probe [maxCost]: FRAMES' 50 questions over their articles on disk (Frames): the gold articles in
// hybrid's top 10 and 20 and the answers with no text, over hybrid's results and over the gold articles; or the
// notepad's reading of five articles, priced and projected over the set.
if (command == "frames")
{
    if (args.ElementAtOrDefault(2) == "structure")
    {
        var structureStage = args.ElementAtOrDefault(3) ?? throw new ArgumentException("frames <dir> structure probe|twelve <folder> [maxCost]");
        var structureFolder = args.ElementAtOrDefault(4) ?? throw new ArgumentException("frames <dir> structure probe|twelve <folder> [maxCost]");
        using var structureDeadline = new CancellationTokenSource(TimeSpan.FromHours(3));
        var structureCost = decimal.Parse(args.ElementAtOrDefault(5) ?? "0.10", System.Globalization.CultureInfo.InvariantCulture);
        var structure = await FramesStructure.RunAsync(directory, structureStage, structureFolder, structureCost, structureDeadline.Token);
        var structureOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-frames-structure-{structureStage}{RunSuffix()}.json");
        await File.WriteAllTextAsync(structureOutput, structure.ToJsonString(indented));
        foreach (var bulky in new[] { "walks_as_read", "walks_notes_stage", "walks_settled", "verdicts_to_read", "disagreements", "cases" })
            structure.Remove(bulky);
        Console.WriteLine(structure.ToJsonString(indented));
        Console.WriteLine($"→ {structureOutput}");
        return;
    }
    if (args.ElementAtOrDefault(2) == "search")
    {
        var searchStage = args.ElementAtOrDefault(3) ?? throw new ArgumentException("frames <dir> search probe|twelve <folder> [maxCost]");
        var searchFolder = args.ElementAtOrDefault(4) ?? throw new ArgumentException("frames <dir> search probe|twelve <folder> [maxCost]");
        using var searchDeadline = new CancellationTokenSource(TimeSpan.FromHours(2));
        var searchCost = decimal.Parse(args.ElementAtOrDefault(5) ?? "0.10", System.Globalization.CultureInfo.InvariantCulture);
        var search = await FramesSearch.RunAsync(directory, searchStage, searchFolder, searchCost, searchDeadline.Token);
        var searchOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-frames-search-{searchStage}{RunSuffix()}.json");
        await File.WriteAllTextAsync(searchOutput, search.ToJsonString(indented));
        search.Remove("look_ups");
        Console.WriteLine(search.ToJsonString(indented));
        Console.WriteLine($"→ {searchOutput}");
        return;
    }
    if (args.ElementAtOrDefault(2) == "fresh")
    {
        var freshStage = args.ElementAtOrDefault(3) ?? throw new ArgumentException("frames <dir> fresh probe|run <folder> [maxCost]");
        var freshFolder = args.ElementAtOrDefault(4) ?? throw new ArgumentException("frames <dir> fresh probe|run <folder> [maxCost]");
        using var freshDeadline = new CancellationTokenSource(TimeSpan.FromHours(8));
        var freshCost = decimal.Parse(args.ElementAtOrDefault(5) ?? "0.20", System.Globalization.CultureInfo.InvariantCulture);
        var fresh = await FramesFresh.RunAsync(directory, freshStage, freshFolder, freshCost, freshDeadline.Token);
        var freshOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-frames-fresh-{freshStage}{RunSuffix()}.json");
        await File.WriteAllTextAsync(freshOutput, fresh.ToJsonString(indented));
        foreach (var bulky in new[] { "searched", "look_ups", "settling" })
            fresh.Remove(bulky);
        Console.WriteLine(fresh.ToJsonString(indented));
        Console.WriteLine($"→ {freshOutput}");
        return;
    }
    if (args.ElementAtOrDefault(2) == "notes")
    {
        var notesStage = args.ElementAtOrDefault(3) ?? throw new ArgumentException("frames <dir> notes probe|twelve <folder> [maxCost]");
        var notesFolder = args.ElementAtOrDefault(4) ?? throw new ArgumentException("frames <dir> notes probe|twelve <folder> [maxCost]");
        using var notesDeadline = new CancellationTokenSource(TimeSpan.FromHours(6));
        var notesCost = decimal.Parse(args.ElementAtOrDefault(5) ?? "0.20", System.Globalization.CultureInfo.InvariantCulture);
        var notes = await Frames.NotesAsync(directory, notesStage, notesFolder, notesCost, notesDeadline.Token);
        var notesOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-frames-notes-{notesStage}{RunSuffix()}.json");
        await File.WriteAllTextAsync(notesOutput, notes.ToJsonString(indented));
        foreach (var bulky in new[] { "entries", "relevance", "merges_to_read", "relative" })
            notes.Remove(bulky);
        Console.WriteLine(notes.ToJsonString(indented));
        Console.WriteLine($"→ {notesOutput}");
        return;
    }
    var framesPart = args.ElementAtOrDefault(2);
    if (framesPart is not ("baseline" or "probe"))
        throw new ArgumentException("frames <dir> baseline|probe [maxCost]");
    if (where != BenchStore.Memory)
        throw new ArgumentException("frames runs in memory");
    using var framesDeadline = new CancellationTokenSource(TimeSpan.FromHours(4));
    var framesCost = decimal.Parse(args.ElementAtOrDefault(3) ?? "1.00", System.Globalization.CultureInfo.InvariantCulture);
    var frames = framesPart == "baseline"
        ? await Frames.BaselineAsync(directory, framesCost, framesDeadline.Token)
        : await Frames.ProbeAsync(directory, framesCost, framesDeadline.Token);
    var framesOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-frames-{framesPart}{RunSuffix()}.json");
    await File.WriteAllTextAsync(framesOutput, frames.ToJsonString(indented));
    frames.Remove("rows");
    (frames["retrieval"] as JsonObject)?.Remove("per_question");
    foreach (var (_, arm) in (frames["answers"] as JsonObject) ?? [])
        arm!.AsObject().Remove("misses");
    Console.WriteLine(frames.ToJsonString(indented));
    Console.WriteLine($"→ {framesOutput}");
    return;
}

// musique <dir> entity-spike [maxCost]: entity search on the questions of musique-entity-spike-selection.jsonl alone,
// recorded and with each switch (MusiqueEntitySpike); after entity-search, whose caches it reads.
if (command == "musique" && args.ElementAtOrDefault(2) == "entity-spike")
{
    using var spikeDeadline = new CancellationTokenSource(TimeSpan.FromHours(2));
    var spike = await MusiqueEntitySpike.RunAsync(directory,
        decimal.Parse(args.ElementAtOrDefault(3) ?? "0.50", System.Globalization.CultureInfo.InvariantCulture), spikeDeadline.Token);
    var spikeOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-entity-spike{RunSuffix()}.json");
    await File.WriteAllTextAsync(spikeOutput, spike.ToJsonString(indented));
    foreach (var (_, run) in spike["runs"]!.AsObject())
        run!.AsObject().Remove("rows");
    Console.WriteLine(spike.ToJsonString(indented));
    Console.WriteLine($"→ {spikeOutput}");
    return;
}

if (command == "musique")
{
    var part = args.ElementAtOrDefault(2) ?? throw new ArgumentException("musique <dir> retrieval|answers|unanswerable|tags|spike|spike-rest|spike-answers|spike-lanes|spike-lanes-answers|agent|supporting|entities|entity-search|entity-answers [maxCost]");
    if (part is not ("retrieval" or "answers" or "unanswerable" or "tags" or "spike" or "spike-rest" or "spike-answers" or "spike-lanes" or "spike-lanes-answers" or "agent" or "supporting" or "entities" or "entity-search" or "entity-answers" or "notes"))
        throw new ArgumentException($"musique runs retrieval, answers, unanswerable, tags, spike, spike-rest, spike-answers, spike-lanes, spike-lanes-answers, agent, supporting, entities, entity-search, entity-answers or notes, not '{part}'");
    if (part != "retrieval" && where != BenchStore.Memory)
        throw new ArgumentException($"musique {part} runs in memory; --store postgres is for retrieval");
    if (part == "spike" && runLabel is not null)
        throw new ArgumentException($"musique spike takes no --label: spike-rest and spike-answers read its settings from {MusiqueSpike.ResultsFile}");
    if (part == "entity-search" && runLabel is not null)
        throw new ArgumentException($"musique entity-search takes no --label: entity-answers reads its six from {MusiqueEntitySearch.ResultsFile}");
    if (part == "notes" && args.ElementAtOrDefault(3) == "links")
    {
        var linksOf = new JsonArray([.. args.Skip(4).Select(f => (JsonNode)NoteBench.LinksOf(Path.GetFullPath(f)))]);
        var linksOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-notes-links{RunSuffix()}.json");
        await File.WriteAllTextAsync(linksOutput, linksOf.ToJsonString(indented));
        Console.WriteLine(linksOf.ToJsonString(indented));
        Console.WriteLine($"→ {linksOutput}");
        return;
    }
    if (part == "notes" && args.ElementAtOrDefault(3) == "row-tree")
    {
        var folder = Path.GetFullPath(args.ElementAtOrDefault(4) ?? throw new ArgumentException("musique <dir> notes row-tree <folder>"));
        var rowTree = await RowTree.WalkAsync(folder, CancellationToken.None);
        var rowTreeOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-notes-row-tree{RunSuffix()}.json");
        await File.WriteAllTextAsync(rowTreeOutput, rowTree.ToJsonString(indented));
        Console.WriteLine(rowTree.ToJsonString(indented));
        Console.WriteLine($"→ {rowTreeOutput}");
        return;
    }
    if (part == "notes" && args.ElementAtOrDefault(3) == "linked")
    {
        var stage = args.ElementAtOrDefault(4) ?? throw new ArgumentException("musique <dir> notes linked probe|pool <folder> [maxCost]");
        var folder = Path.GetFullPath(args.ElementAtOrDefault(5) ?? throw new ArgumentException("musique <dir> notes linked probe|pool <folder> [maxCost]"));
        using var linkedDeadline = new CancellationTokenSource(TimeSpan.FromHours(4));
        var linked = await MusiqueNotes.LinkedAsync(directory, stage, folder,
            decimal.Parse(args.ElementAtOrDefault(6) ?? "1.00", System.Globalization.CultureInfo.InvariantCulture), linkedDeadline.Token);
        var linkedOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-notes-linked-{stage}{RunSuffix()}.json");
        await File.WriteAllTextAsync(linkedOutput, linked.ToJsonString(indented));
        Console.WriteLine(linked.ToJsonString(indented));
        Console.WriteLine($"→ {linkedOutput}");
        return;
    }
    if (part == "notes" && args.ElementAtOrDefault(3) == "mentions")
    {
        const string usage = "musique <dir> notes mentions probe|ten <folder> <before folder> [maxCost]";
        var stage = args.ElementAtOrDefault(4) ?? throw new ArgumentException(usage);
        var folder = Path.GetFullPath(args.ElementAtOrDefault(5) ?? throw new ArgumentException(usage));
        var before = Path.GetFullPath(args.ElementAtOrDefault(6) ?? throw new ArgumentException(usage));
        using var mentionsDeadline = new CancellationTokenSource(TimeSpan.FromHours(2));
        var mentions = await MusiqueNotes.MentionsAsync(directory, stage, folder, before,
            decimal.Parse(args.ElementAtOrDefault(7) ?? "0.50", System.Globalization.CultureInfo.InvariantCulture), mentionsDeadline.Token);
        var mentionsOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-notes-mentions-{stage}{RunSuffix()}.json");
        await File.WriteAllTextAsync(mentionsOutput, mentions.ToJsonString(indented));
        Console.WriteLine(new JsonObject
        {
            ["read"] = mentions["read"]?.DeepClone(),
            ["names_as_read"] = mentions["names_as_read"]?.DeepClone(),
            ["per_question"] = mentions["per_question"]?.DeepClone(),
            ["projection"] = mentions["projection"]?.DeepClone(),
            ["stopped"] = mentions["stopped"]?.DeepClone(),
            ["spent_this_run"] = mentions["spent_this_run"]?.DeepClone(),
            ["card_spend_after"] = mentions["card_spend_after"]?.DeepClone(),
        }.ToJsonString(indented));
        Console.WriteLine($"→ {mentionsOutput}");
        return;
    }
    if (part == "notes" && args.ElementAtOrDefault(3) == "entries")
    {
        const string usage = "musique <dir> notes entries probe|ten|forty-probe|forty <folder> <before folder> [maxCost]";
        var stage = args.ElementAtOrDefault(4) ?? throw new ArgumentException(usage);
        var folder = Path.GetFullPath(args.ElementAtOrDefault(5) ?? throw new ArgumentException(usage));
        var before = Path.GetFullPath(args.ElementAtOrDefault(6) ?? throw new ArgumentException(usage));
        // The 40's reading of 730 paragraphs and up to five passes over all, each call of which may take half an hour,
        // outlast two hours.
        using var entriesDeadline = new CancellationTokenSource(TimeSpan.FromHours(stage.StartsWith("forty", StringComparison.Ordinal) ? 6 : 2));
        var entries = await MusiqueNotes.EntriesAsync(directory, stage, folder, before,
            decimal.Parse(args.ElementAtOrDefault(7) ?? "1.00", System.Globalization.CultureInfo.InvariantCulture), entriesDeadline.Token);
        var entriesOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-notes-entries-{stage}{RunSuffix()}.json");
        await File.WriteAllTextAsync(entriesOutput, entries.ToJsonString(indented));
        Console.WriteLine(new JsonObject
        {
            ["read"] = entries["read"]?.DeepClone(),
            ["entries_as_read"] = entries["entries_as_read"]?.DeepClone(),
            ["per_article"] = entries["per_article"]?["entries_after"]?.DeepClone(),
            ["over_all"] = entries["over_all"]?["entries_after"]?.DeepClone(),
            ["per_question"] = entries["per_question"]?.DeepClone(),
            ["links_joined"] = entries["links_joined"]?.DeepClone(),
            ["links_joined_of_the_ten"] = entries["links_joined_of_the_ten"]?.DeepClone(),
            ["projection"] = entries["projection"]?.DeepClone(),
            ["stopped"] = entries["stopped"]?.DeepClone(),
            ["spent_this_run"] = entries["spent_this_run"]?.DeepClone(),
            ["card_spend_after"] = entries["card_spend_after"]?.DeepClone(),
        }.ToJsonString(indented));
        Console.WriteLine($"→ {entriesOutput}");
        return;
    }
    if (part == "notes" && args.ElementAtOrDefault(3) is "bench" or "tree")
    {
        var run = args[3] == "tree" ? NoteBench.Tree : NoteBench.Bench;
        var folder = Path.GetFullPath(args.ElementAtOrDefault(4) ?? throw new ArgumentException($"musique <dir> notes {args[3]} <folder> [maxCost] [probe]"));
        var benchProbe = args.ElementAtOrDefault(6) switch
        {
            null => false,
            "probe" => true,
            var other => throw new ArgumentException($"notes {args[3]} takes probe or nothing after maxCost, not '{other}'"),
        };
        using var benchDeadline = new CancellationTokenSource(TimeSpan.FromHours(2));
        var bench = await NoteBench.RunAsync(directory, folder,
            decimal.Parse(args.ElementAtOrDefault(5) ?? "1.50", System.Globalization.CultureInfo.InvariantCulture), benchProbe, run, benchDeadline.Token);
        var benchOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-{run.Name}{(benchProbe ? "-probe" : "")}{RunSuffix()}.json");
        await File.WriteAllTextAsync(benchOutput, bench.ToJsonString(indented));
        foreach (var (_, search) in bench["searches"]!.AsObject())
            search!.AsObject().Remove("rows");
        Console.WriteLine(bench.ToJsonString(indented));
        Console.WriteLine($"→ {benchOutput}");
        return;
    }
    if (part == "notes" && args.ElementAtOrDefault(3) == "export")
    {
        var folder = Path.GetFullPath(args.ElementAtOrDefault(4) ?? throw new ArgumentException("musique <dir> notes export <folder>"));
        var exported = await MusiqueNotes.ExportAsync(directory, folder, CancellationToken.None);
        var exportOutput = Path.Combine(Path.GetDirectoryName(directory)!, $"results-musique-notes-export{RunSuffix()}.json");
        await File.WriteAllTextAsync(exportOutput, exported.ToJsonString(indented));
        Console.WriteLine(exported.ToJsonString(indented));
        Console.WriteLine($"→ {exportOutput}");
        return;
    }
    var maxCost = decimal.Parse(args.ElementAtOrDefault(3) ?? "0.20", System.Globalization.CultureInfo.InvariantCulture);
    var root = Path.GetDirectoryName(directory)!;
    var name = part == "notes"
        ? $"musique-notes-{args.ElementAtOrDefault(4) ?? "probe"}{(args.ElementAtOrDefault(5) is { } notesMode ? $"-{notesMode}" : "")}{RunSuffix()}"
        : $"musique-{part}{RunSuffix()}";
    using var musiqueDeadline = new CancellationTokenSource(part is "tags" or "entities" or "entity-search" or "notes" ? TimeSpan.FromHours(4) : TimeSpan.FromMinutes(90));
    var musique = part switch
    {
        "retrieval" => await Musique.RetrievalAsync(directory, where, musiqueDeadline.Token),
        "answers" => await Musique.AnswersAsync(directory, maxCost, Path.Combine(root, $"predictions-{name}.jsonl"),
            Path.Combine(root, "musique-sample-ans.jsonl"), musiqueDeadline.Token),
        "unanswerable" => await Musique.UnanswerableAsync(directory, maxCost, musiqueDeadline.Token),
        "tags" => await MusiqueTags.RunAsync(directory, maxCost, musiqueDeadline.Token),
        "spike" => await MusiqueSpike.RunAsync(directory, musiqueDeadline.Token),
        "spike-rest" => await MusiqueSpike.RestAsync(directory, musiqueDeadline.Token),
        "spike-answers" => await MusiqueSpike.AnswersAsync(directory, maxCost, arm => Path.Combine(root, $"predictions-{name}-{arm}.jsonl"),
            Path.Combine(root, "musique-spike-sample-ans.jsonl"), musiqueDeadline.Token),
        "spike-lanes" => await MusiqueLanes.RunAsync(directory, musiqueDeadline.Token),
        "spike-lanes-answers" => await MusiqueLanes.AnswersAsync(directory, maxCost, arm => Path.Combine(root, $"predictions-{name}-{arm}.jsonl"),
            Path.Combine(root, "musique-lanes-sample-ans.jsonl"), musiqueDeadline.Token),
        "agent" => await MusiqueAgent.RunAsync(directory, maxCost, wholeSample,
            retryFailed ? JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, $"results-{name}.json")))!.AsObject() : null,
            args.ElementAtOrDefault(4) is { } first ? int.Parse(first, System.Globalization.CultureInfo.InvariantCulture) : null,
            arm => Path.Combine(root, $"predictions-{name}-{arm}.jsonl"), Path.Combine(root, "musique-agent-sample-ans.jsonl"), musiqueDeadline.Token),
        "supporting" => await MusiqueSupporting.RunAsync(directory, maxCost, musiqueDeadline.Token),
        "entities" => await MusiqueEntities.RunAsync(directory, maxCost,
            int.Parse(args.ElementAtOrDefault(4) ?? "2000", System.Globalization.CultureInfo.InvariantCulture), musiqueDeadline.Token),
        "entity-search" => await MusiqueEntitySearch.RunAsync(directory, maxCost, musiqueDeadline.Token),
        "entity-answers" => await MusiqueEntitySearch.AnswersAsync(directory, maxCost, arm => Path.Combine(root, $"predictions-{name}-{arm}.jsonl"),
            Path.Combine(root, "musique-entity-sample-ans.jsonl"), musiqueDeadline.Token),
        "notes" => await MusiqueNotes.RunAsync(directory, maxCost, args.ElementAtOrDefault(4) ?? "probe", args.ElementAtOrDefault(5), musiqueDeadline.Token),
        _ => throw new ArgumentException($"musique runs retrieval, answers, unanswerable, tags, spike, spike-rest, spike-answers, spike-lanes, spike-lanes-answers, agent, supporting, entities, entity-search or entity-answers, not '{part}'"),
    };
    if (musique["queries"] is JsonNode perQuestion)
    {
        musique.Remove("queries");
        await File.WriteAllTextAsync(Path.Combine(root, $"results-{name}-queries.json"), perQuestion.ToJsonString());
    }
    var musiqueOutput = Path.Combine(root, $"results-{name}.json");
    await File.WriteAllTextAsync(musiqueOutput, musique.ToJsonString(indented));
    musique.Remove("rows");
    if (part == "agent")
    {
        foreach (var (_, arm) in musique["arms"]!.AsObject())
            arm!.AsObject().Remove("rows");
        foreach (var arm in MusiqueAgent.Arms)
        {
            // MuSiQue's script scores every line of the sample, so a question with no answer would count as a wrong one.
            var (armFailed, armNotAsked) = ((int)musique["arms"]![arm]!["failed"]!, (int)musique["arms"]![arm]!["not_asked"]!);
            if (armFailed > 0 || armNotAsked > 0)
            {
                Console.WriteLine($"{arm}: {armFailed} failed and {armNotAsked} not asked: MuSiQue's script would score them as wrong answers");
                continue;
            }
            foreach (var suffix in new[] { "", "-flagged-wrong" })
                Console.WriteLine($"Scored by MuSiQue's script: cd {directory} && python3 evaluate_v1.0.py {Path.Combine(root, $"predictions-{name}-{arm}{suffix}.jsonl")} {Path.Combine(root, "musique-agent-sample-ans.jsonl")}");
        }
    }
    musique.Remove("dropped_tags");
    musique.Remove("dropped_entities");
    (musique["recorded_tags"] as JsonObject)?.Remove("missing_tags");
    (musique["aliases"] as JsonObject)?.Remove("merged_pairs");
    foreach (var detail in new[] { "questions", "followed_links_grid", "borrowed_names_grid", "library_gaps" })
        musique.Remove(detail);
    Console.WriteLine(musique.ToJsonString(indented));
    Console.WriteLine($"→ {musiqueOutput}");
    // MuSiQue's script scores every line of the sample, so a question with no answer would count as a wrong one.
    if (part is "answers" or "spike-answers" or "spike-lanes-answers" or "entity-answers")
    {
        if ((int)musique["failed"]! > 0 || (int)musique["not_asked"]! > 0)
        {
            Console.WriteLine($"{(int)musique["failed"]!} failed and {(int)musique["not_asked"]!} not asked: MuSiQue's script would score them as wrong answers");
        }
        else
        {
            var gold = Path.Combine(root, part switch { "answers" => "musique-sample-ans.jsonl", "spike-answers" => "musique-spike-sample-ans.jsonl", "entity-answers" => "musique-entity-sample-ans.jsonl", _ => "musique-lanes-sample-ans.jsonl" });
            IEnumerable<string> asked = part switch { "answers" => [""], "spike-answers" => MusiqueSpike.Arms, "entity-answers" => ["hybrid", "entity_search"], _ => ["hybrid", (string)musique["layout"]!] };
            foreach (var suffix in part == "answers" ? asked : asked.Select(arm => "-" + arm))
            {
                var predicted = Path.Combine(root, $"predictions-{name}{suffix}.jsonl");
                Console.WriteLine($"Scored by MuSiQue's script: cd {directory} && python3 evaluate_v1.0.py {predicted} {gold}");
                if (part == "entity-answers")
                    Console.WriteLine($"Answerable only: cd {directory} && python3 evaluate_v1.0.py {MusiqueEntitySearch.Answerable(predicted)} {MusiqueEntitySearch.Answerable(gold)}");
            }
        }
    }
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
