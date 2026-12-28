using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Tags on MuSiQue's pooled paragraphs: one model call per paragraph, held to a JSON schema, lists the names (people,
/// organisations, titled works), places and dates the paragraph states, each as its exact text with its kind. A tag
/// whose text is not in its paragraph is dropped and counted. Replies are cached per model and
/// reasoning effort under <c>cache/</c>, so a second run makes no call for a paragraph already tagged. A probe of
/// <see cref="Probe"/> calls prices the run first: when the projected spend for the paragraphs still untagged is above
/// the cap, or no probe reply can be read as tags, no further call is made.
/// </summary>
internal static class MusiqueTags
{
    public static readonly string[] Kinds = ["person", "organisation", "work", "place", "date"];

    /// <summary>Calls made, and priced, before the rest of the pool is tagged.</summary>
    public const int Probe = 100;

    /// <summary>The kept tags of every tagged paragraph, by its source id, beside the results.</summary>
    public const string TagsFile = "musique-tags.json";

    private const int Parallel = 32;

    private const string Prompt =
        """
        List the names, places and dates stated in the paragraph below. Each tag is the exact text as it stands in the
        paragraph, character for character, with its kind:
        - person: the name of a person
        - organisation: the name of an organisation (a company, band, team, party, school, army, government body)
        - work: the title of a work (a book, film, song, album, series, game, painting, newspaper)
        - place: the name of a place (a country, city, region, building, river, mountain)
        - date: a date or a year, as written
        Only what the paragraph writes out: no pronoun or description standing for a name, no name it does not write,
        no relation between tags. A name written two ways is two tags. Each tag once.

        Paragraph:

        """;

    private static readonly string Schema = JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new
        {
            tags = new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    properties = new
                    {
                        text = new { type = "string", description = "The exact text as it stands in the paragraph" },
                        kind = new { type = "string", @enum = Kinds },
                    },
                    required = new[] { "text", "kind" },
                    additionalProperties = false,
                },
            },
        },
        required = new[] { "tags" },
        additionalProperties = false,
    });

    internal sealed record Tag(string Text, string Kind);

    /// <summary>The tags of a reply; a reply that is not the schema's JSON throws.</summary>
    internal static List<Tag> Parse(string reply) =>
        [.. (JsonNode.Parse(reply)?["tags"] ?? throw new JsonException("a reply without tags")).AsArray().Select(t => new Tag(
            t?["text"]?.GetValue<string>() ?? throw new JsonException("a tag without text"),
            t["kind"]?.GetValue<string>() ?? throw new JsonException("a tag without kind")))];

    /// <summary>A paragraph's tags, each once, split into those whose text is in the paragraph and of a known kind, and
    /// the rest.</summary>
    internal static (List<Tag> Kept, List<Tag> Dropped) Check(string paragraph, IEnumerable<Tag> tags)
    {
        var (kept, dropped) = (new List<Tag>(), new List<Tag>());
        foreach (var tag in tags.Distinct())
        {
            var holds = !string.IsNullOrWhiteSpace(tag.Text) && paragraph.Contains(tag.Text, StringComparison.Ordinal) && Kinds.Contains(tag.Kind);
            (holds ? kept : dropped).Add(tag);
        }
        return (kept, dropped);
    }

    /// <summary>
    /// Every tagged paragraph's kept tags, by source id, and the counts: tags kept and dropped by kind, paragraphs
    /// with no kept tag, and each dropped tag. A paragraph with no reply is counted as untagged.
    /// </summary>
    internal static (Dictionary<string, List<Tag>> Kept, JsonObject Summary) Checked(
        IReadOnlyList<BenchDocument> pool, IReadOnlyDictionary<string, List<Tag>> replies)
    {
        var kept = new Dictionary<string, List<Tag>>(StringComparer.Ordinal);
        var dropped = new JsonArray();
        var (keptByKind, droppedByKind) = (new SortedDictionary<string, int>(StringComparer.Ordinal), new SortedDictionary<string, int>(StringComparer.Ordinal));
        foreach (var paragraph in pool)
        {
            if (!replies.TryGetValue(paragraph.Source, out var tags))
                continue;
            var check = Check(paragraph.Body, tags);
            kept[paragraph.Source] = check.Kept;
            foreach (var tag in check.Kept)
                keptByKind[tag.Kind] = keptByKind.GetValueOrDefault(tag.Kind) + 1;
            foreach (var tag in check.Dropped)
            {
                droppedByKind[tag.Kind] = droppedByKind.GetValueOrDefault(tag.Kind) + 1;
                dropped.Add(new JsonObject { ["source"] = paragraph.Source, ["text"] = tag.Text, ["kind"] = tag.Kind });
            }
        }
        var summary = new JsonObject
        {
            ["paragraphs"] = pool.Count,
            ["tagged"] = kept.Count,
            ["untagged"] = pool.Count - kept.Count,
            ["paragraphs_with_no_tag"] = kept.Values.Count(t => t.Count == 0),
            ["kept"] = keptByKind.Values.Sum(),
            ["dropped"] = droppedByKind.Values.Sum(),
            ["kept_by_kind"] = ByKind(keptByKind),
            ["dropped_by_kind"] = ByKind(droppedByKind),
            ["dropped_tags"] = dropped,
        };
        return (kept, summary);
    }

    private static JsonObject ByKind(SortedDictionary<string, int> counts) =>
        new([.. counts.Select(c => KeyValuePair.Create(c.Key, (JsonNode?)c.Value))]);

    /// <summary>
    /// Tags the sample's pooled paragraphs not yet in the cache, every call spending from one limit of
    /// <paramref name="maxCost"/> USD, and writes the kept tags to <see cref="TagsFile"/> beside the results.
    /// </summary>
    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, CancellationToken ct)
    {
        var root = Path.GetDirectoryName(directory)!;
        var pool = Musique.Pool(Musique.Read(Path.Combine(directory, Musique.AnswerableFile), Musique.SampleIds(), answerable: true));
        var role = ModelRole.Read(ModelRole.Answering);
        var modelId = role.Model;
        var cacheFile = Path.Combine(root, "cache", CacheName(modelId, role.Effort, role.Provider, role.Endpoint));
        Directory.CreateDirectory(Path.GetDirectoryName(cacheFile)!);
        var cached = ReadCache(cacheFile);
        var todo = pool.Where(d => !cached.ContainsKey(d.Source)).ToList();

        var limit = Qa.Limit(maxCost);
        var result = new JsonObject
        {
            ["model"] = modelId,
            ["provider"] = role.Provider,
            ["endpoint"] = role.EndpointShown,
            ["max_cost"] = maxCost,
            ["cached"] = pool.Count - todo.Count,
        };
        var failed = todo.Count == 0 ? 0 : await TagAsync(todo, role.Create(limit), limit, maxCost, modelId, cacheFile, cached, result, ct);

        result["calls"] = limit.Calls;
        result["failed"] = failed;
        result["spent"] = Math.Round(limit.Spent, 4);
        result["capped_replies"] = limit.CappedReplies;
        result["unpriced_calls"] = limit.UnpricedCalls;
        result["spent_on_the_pool"] = Math.Round(cached.Values.Sum(o => (decimal?)o["cost"] ?? 0), 4);
        var replies = cached.ToDictionary(c => c.Key, c => Parse(c.Value["reply"]!.ToJsonString()), StringComparer.Ordinal);
        var (kept, summary) = Checked(pool, replies);
        foreach (var (name, value) in summary.ToList())
        {
            summary.Remove(name);
            result[name] = value;
        }
        if (!await SaveAsync(Path.Combine(root, TagsFile), kept, pool.Count - kept.Count, ct))
            Console.WriteLine($"{TagsFile} is left as it was: it covers more paragraphs than this run, which left more than {Probe} untagged");
        return result;
    }

    /// <summary>Writes the kept tags, unless more paragraphs are <paramref name="untagged"/> than a probe covers and the
    /// file there covers more than <paramref name="kept"/>; whether it wrote them.</summary>
    internal static async Task<bool> SaveAsync(string tagsFile, Dictionary<string, List<Tag>> kept, int untagged, CancellationToken ct)
    {
        if (untagged > Probe && File.Exists(tagsFile)
            && JsonNode.Parse(await File.ReadAllTextAsync(tagsFile, ct))!.AsObject().Count > kept.Count)
            return false;
        await File.WriteAllTextAsync(tagsFile, JsonSerializer.Serialize(kept, Json), ct);
        return true;
    }

    /// <summary>
    /// Tags <paramref name="todo"/>: the probe, then the rest unless no probe reply could be read as tags or the probe
    /// prices the run above <paramref name="maxCost"/>. Adds the probe's price and why the run stopped, if it did, to
    /// <paramref name="result"/>, and returns how many calls failed.
    /// </summary>
    internal static async Task<int> TagAsync(
        IReadOnlyList<BenchDocument> todo, IAgentModel model, SpendingLimit limit, decimal maxCost, string modelId, string cacheFile,
        Dictionary<string, JsonObject> cached, JsonObject result, CancellationToken ct)
    {
        var probe = todo.Take(Probe).ToList();
        var (failed, stopped) = await TagAllAsync(probe, model, modelId, cacheFile, cached, ct);
        var projected = limit.Calls == 0 ? 0 : Math.Round(limit.Spent / limit.Calls * todo.Count, 4);
        result["probe_calls"] = limit.Calls;
        result["probe_spent"] = Math.Round(limit.Spent, 4);
        result["projected"] = projected;
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"probe: {limit.Calls} calls, ${limit.Spent:0.####}; projected for the {todo.Count} untagged paragraphs: ${projected:0.####}, cap ${maxCost}"));
        if (stopped is null && limit.Calls == 0)
            stopped = "no probe call was answered, so the run could not be priced: no full run";
        else if (stopped is null && failed == probe.Count)
            stopped = $"none of the probe's {limit.Calls} replies could be read as tags: no further call is made";
        else if (stopped is null && projected > maxCost)
            stopped = string.Create(CultureInfo.InvariantCulture, $"projected ${projected} is above the cap of ${maxCost}: no full run");
        else if (stopped is null && todo.Count > Probe)
        {
            var rest = await TagAllAsync([.. todo.Skip(Probe)], model, modelId, cacheFile, cached, ct);
            (failed, stopped) = (failed + rest.Failed, rest.Stopped);
        }
        if (stopped is not null)
            result["stopped"] = stopped;
        return failed;
    }

    /// <summary>The cache's file name for a model and, when one is named, a reasoning effort; a provider other than
    /// OpenRouter, and an OpenAI-compatible endpoint, are named too, so replies from another provider are never reused;
    /// <paramref name="command"/> names the command whose replies the file holds.</summary>
    internal static string CacheName(string modelId, string? effort, string provider = ModelRole.OpenRouter, Uri? endpoint = null, string command = "tags") =>
        $"musique-{command}-{(provider == ModelRole.OpenRouter ? "" : $"{FileSafe(provider)}-")}"
        + $"{(endpoint is null ? "" : $"{FileSafe(endpoint.Authority)}-")}{FileSafe(modelId)}"
        + $"{(effort is null ? "" : $"-effort-{FileSafe(effort)}")}.jsonl";

    private static string FileSafe(string name) =>
        string.Concat(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '.' ? c : '_'));

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The cached replies by source id; a line cut short by a stopped run is skipped, and a source written
    /// twice keeps its last reply.</summary>
    internal static Dictionary<string, JsonObject> ReadCache(string cacheFile)
    {
        var cached = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (!File.Exists(cacheFile))
            return cached;
        foreach (var line in File.ReadLines(cacheFile).Where(l => l.Length > 0))
        {
            JsonObject? entry;
            try
            {
                entry = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }
            if (entry?["source"]?.GetValue<string>() is { } source && entry["reply"] is not null)
                cached[source] = entry;
        }
        return cached;
    }

    /// <summary>Adds a line to the cache, ending first a last line cut short by a stopped run.</summary>
    internal static void Append(string cacheFile, string line)
    {
        using var file = new FileStream(cacheFile, FileMode.OpenOrCreate, FileAccess.ReadWrite);
        var cut = false;
        if (file.Length > 0)
        {
            file.Seek(-1, SeekOrigin.End);
            cut = file.ReadByte() != '\n';
        }
        file.Write(Encoding.UTF8.GetBytes((cut ? "\n" : "") + line + "\n"));
    }

    /// <summary>Tags each paragraph with one call, appending each reply to the cache as it comes; the calls that failed,
    /// and the spending limit's message when it stopped them.</summary>
    private static async Task<(int Failed, string? Stopped)> TagAllAsync(
        IReadOnlyList<BenchDocument> paragraphs, IAgentModel model, string modelId, string cacheFile,
        Dictionary<string, JsonObject> cached, CancellationToken ct)
    {
        var gate = new Lock();
        var rows = await Qa.AskAllAsync(paragraphs, model, Parallel, d => new JsonObject { ["source"] = d.Source }, async (_, paragraph) =>
        {
            var response = await model.GenerateAsync(new AgentRequest
            {
                Messages = [AgentMessage.User(Prompt + paragraph.Body)],
                ResponseFormat = new AgentResponseFormat("musique_tags", Schema),
            }, ct);
            var reply = JsonNode.Parse(response.Text ?? "")!;
            Parse(reply.ToJsonString());
            var line = new JsonObject
            {
                ["source"] = paragraph.Source,
                ["model"] = modelId,
                ["cost"] = response.Usage?.Cost,
                ["stop"] = response.StopReason.ToString(),
                ["reply"] = reply,
            };
            lock (gate)
            {
                Append(cacheFile, line.ToJsonString());
                cached[paragraph.Source] = line;
            }
            return line;
        }, ct);
        return (rows.Count(r => r is not null && r.ContainsKey("error")), rows.Select(r => (string?)r?["stopped"]).FirstOrDefault(m => m is not null));
    }
}
