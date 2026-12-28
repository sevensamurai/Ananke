using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Benchmarks.Knowledge;
using Ananke.Benchmarks.Knowledge.Demo;

// dotnet run --project benchmarks/knowledge-demo -- <data> [--rule top-rarest|rarest] [--picks n] [--per-step n]
//                                                   [--answers on|off] [--step] [--prompt] [--max-cost usd]
// <data> is the folder fetch.py musique wrote (the harness's .data/musique); the embedding model, musique-tags.json
// and the traces are beside it. Questions are read until quit: a question typed, or #n for the nth of the spike's 40.

if (args.Length == 0 || args[0].StartsWith("--", StringComparison.Ordinal))
{
    Console.WriteLine("usage: <data> [--rule top-rarest|rarest] [--picks n] [--per-step n] [--answers on|off] [--step] [--prompt] [--max-cost usd]");
    return 2;
}
var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[0]));
var root = Path.GetDirectoryName(directory)!;
var settings = new DemoSettings();
var maxCost = 0.50m;
for (var i = 1; i < args.Length; i++)
{
    var name = args[i];
    if (name == "--max-cost")
    {
        maxCost = decimal.Parse(Value(args, ref i), CultureInfo.InvariantCulture);
        continue;
    }
    if (Change(ref settings, name.TrimStart('-'), name is "--step" or "--prompt" ? "on" : Value(args, ref i)) is { } error)
    {
        Console.WriteLine(error);
        return 2;
    }
}

Console.WriteLine("Loading the MuSiQue pool, its tags and the search index (the first run embeds 4,465 paragraphs) …");
using var loading = new CancellationTokenSource(TimeSpan.FromMinutes(60));
var all = Musique.Read(Path.Combine(directory, Musique.AnswerableFile), Musique.SampleIds(), answerable: true);
var byId = all.ToDictionary(q => q.Id, StringComparer.Ordinal);
var spike = Musique.SampleIds(Musique.SpikeSampleFile).Select(id => byId[id]).ToList();
var poolDocuments = Musique.Pool(all);
var pool = all.SelectMany(q => q.Paragraphs).DistinctBy(Musique.Key)
    .ToDictionary(Musique.Key, p => new PoolParagraph(Musique.Key(p), p.Title, p.Text), StringComparer.Ordinal);
var tagsFile = Path.Combine(root, MusiqueTags.TagsFile);
if (!File.Exists(tagsFile))
{
    Console.WriteLine($"{tagsFile} is missing: run the harness's musique <dir> tags first, or copy its musique-tags.json there");
    return 2;
}
var tags = JsonSerializer.Deserialize<Dictionary<string, List<MusiqueTags.Tag>>>(
    await File.ReadAllTextAsync(tagsFile, loading.Token), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
await using var index = await BenchIndex.BuildAsync(directory, poolDocuments, ["title"], dateField: null, "musique_chunks", BenchStore.Memory, loading.Token);
index.Embedder.Save();

var role = ModelRole.Read(ModelRole.Answering);
IAgentModel? model = null;
if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(role.KeyVariable)))
    Console.WriteLine($"No key in {role.KeyVariable}: answers are off, and no model is called.");
else
    model = role.Create(Qa.Limit(maxCost));
var workflow = new QuestionWorkflow(index.Store, pool, tags, model);
var traces = Path.Combine(root, "demo-traces");
Directory.CreateDirectory(traces);

Console.WriteLine($"{pool.Count} paragraphs, {tags.Count} tagged; answering model: {(model is null ? "none" : $"{role.Provider} {role.Model}")}, at most ${maxCost} this session.");
Console.WriteLine(Help());
Console.WriteLine(Shown(settings));
while (true)
{
    Console.Write("\n> ");
    var line = Console.ReadLine();
    if (line is null)
        break;
    line = line.Trim();
    if (line.Length == 0)
        continue;
    if (line is "quit" or "exit" or ":quit" or ":q")
        break;
    if (line.StartsWith(':'))
    {
        var parts = line[1..].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts[0] == "help")
            Console.WriteLine(Help());
        else if (parts[0] == "settings")
            Console.WriteLine(Shown(settings));
        else if (Change(ref settings, parts[0], parts.ElementAtOrDefault(1) ?? "") is { } error)
            Console.WriteLine(error);
        else
            Console.WriteLine(Shown(settings));
        continue;
    }

    Musique.Question? known = null;
    if (line.StartsWith('#'))
    {
        if (!int.TryParse(line[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1 || n > spike.Count)
        {
            Console.WriteLine($"#n is one of the spike's {spike.Count} questions, #1 to #{spike.Count}");
            continue;
        }
        known = spike[n - 1];
        Console.WriteLine($"#{n} {known.Id}: {known.Text}");
    }
    var question = known?.Text ?? line;
    var supporting = known?.Paragraphs.Where(p => p.IsSupporting).Select(Musique.Key).ToHashSet(StringComparer.Ordinal);
    var state = new DemoState(question, settings, supporting);
    var execution = await workflow.Build(step =>
    {
        Console.WriteLine($"\n── {step.Job} ({step.Seconds.ToString("0.00", CultureInfo.InvariantCulture)} s)");
        foreach (var text in step.Lines)
            Console.WriteLine(text);
        if (settings.Stepping)
        {
            Console.Write("[Enter for the next job]");
            Console.ReadLine();
        }
        return Task.CompletedTask;
    }).RunAsync(state);

    var trace = new JsonObject
    {
        ["question"] = question,
        ["spike_id"] = known?.Id,
        ["settings"] = JsonSerializer.SerializeToNode(settings, new JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } }),
        ["model"] = model is null ? null : role.Describe(),
        ["steps"] = new JsonArray([.. state.Trace.Select(s => (JsonNode)s.Data.DeepClone())]),
        ["result"] = state.Result,
        ["not_found"] = state.NotFoundReason,
    };
    if (!execution.IsSuccess)
    {
        Console.WriteLine($"\nThe workflow stopped at {execution.CurrentJob}: {execution.Result?.Error}");
        trace["error"] = execution.Result?.Error;
    }
    if (known is not null)
        trace["chain"] = Chain(known, state);
    if (!settings.Answers || model is null)
        Console.WriteLine("\nAnswers are off: no model was called.");
    else if (state.Trace.Any(s => s.Job == "check"))
        Console.WriteLine(state.Result is null ? $"\nResult: not found ({state.NotFoundReason})" : $"\nResult: {state.Result}");
    var file = Path.Combine(traces, $"{TimeProvider.System.GetUtcNow():yyyyMMddTHHmmssfff}-{known?.Id ?? "typed"}.json");
    await File.WriteAllTextAsync(file, trace.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    Console.WriteLine($"Trace: {file}");
}
index.Embedder.Save();
return 0;

// The chain of one of the spike's 40: each hop, its supporting paragraph and the job that found it, and the expected answer.
static JsonArray Chain(Musique.Question known, DemoState state)
{
    Console.WriteLine("\nThe chain:");
    var chain = new JsonArray();
    var hop = 0;
    foreach (var step in known.Decomposition)
    {
        hop++;
        var paragraph = known.Paragraphs.FirstOrDefault(p => p.Idx == step.SupportIdx);
        var at = paragraph is null ? -1 : state.Found.FindIndex(f => f.Paragraph.Source == Musique.Key(paragraph));
        var where = at < 0 ? "NOT FOUND" : $"found by {state.Found[at].Job}, {at + 1} of {state.Found.Count}";
        Console.WriteLine($"  hop {hop}: {step.Text} → {step.Answer}");
        Console.WriteLine($"         {paragraph?.Title ?? "(no paragraph)"}: {where}");
        chain.Add(new JsonObject
        {
            ["hop"] = step.Text,
            ["answer"] = step.Answer,
            ["title"] = paragraph?.Title,
            ["found_by"] = at < 0 ? null : state.Found[at].Job,
            ["found_at"] = at < 0 ? null : at + 1,
        });
    }
    Console.WriteLine($"Expected answer: {known.Answer}{(known.AnswerAliases.Count > 0 ? $" (also: {string.Join(", ", known.AnswerAliases)})" : "")}");
    return chain;
}

// A setting changed by name, from an option at start or a command between questions; the error, or null.
static string? Change(ref DemoSettings settings, string name, string value)
{
    bool? onOff = value switch { "on" => true, "off" => false, _ => null };
    switch (name)
    {
        case "rule" when value is "top-rarest" or "rarest":
            settings = settings with { Rule = value == "rarest" ? PickRule.Rarest : PickRule.TopRarest };
            return null;
        case "rule":
            return "rule is top-rarest or rarest";
        case "picks" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var picks):
            settings = settings with { Picks = picks };
            return null;
        case "picks":
            return "picks is a number, 0 or more";
        case "per-step" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var perStep) && perStep > 0:
            settings = settings with { PerStep = perStep };
            return null;
        case "per-step":
            return "per-step is a number, 1 or more";
        case "answers" when onOff is { } answers:
            settings = settings with { Answers = answers };
            return null;
        case "step" when onOff is { } stepping:
            settings = settings with { Stepping = stepping };
            return null;
        case "prompt" when onOff is { } prompt:
            settings = settings with { ShowPrompt = prompt };
            return null;
        case "answers" or "step" or "prompt":
            return $"{name} is on or off";
        default:
            return $"no setting '{name}': {Help()}";
    }
}

static string Value(string[] args, ref int i) =>
    ++i < args.Length ? args[i] : throw new ArgumentException($"{args[i - 1]} needs a value");

static string Shown(DemoSettings s) =>
    $"settings: rule {QuestionWorkflow.Rule(s.Rule)}, picks {s.Picks}, per-step {s.PerStep}, answers {OnOff(s.Answers)}, step {OnOff(s.Stepping)}, prompt {OnOff(s.ShowPrompt)}";

static string OnOff(bool on) => on ? "on" : "off";

static string Help() =>
    "Type a question, or #1 to #40 for one of the spike's 40. Between questions: :rule top-rarest|rarest, :picks <n>, " +
    ":per-step <n>, :answers on|off, :step on|off, :prompt on|off, :settings, :help, quit.";
