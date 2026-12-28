using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// Search by connecting rows of a <see cref="Notepad"/>: the question is read into what it gives and what it asks and
/// its first hop; each step looks up the keys, ranks the rows found by the hop being asked
/// (<see cref="Rank"/>), and the model, shown rows and never passages, picks the row that answers the hop and says
/// what to look up next, or answers, or says it cannot. The result is the path of rows, their paragraphs and the
/// answer.
/// </summary>
internal sealed class NoteSearch(Notepad notepad, IAgentModel model)
{
    /// <summary>Steps after the question is read, at most.</summary>
    public const int MaxSteps = 6;

    /// <summary>Rows shown at a step, at most.</summary>
    public const int Candidates = 40;

    public const string ReadPrompt = """
        You read a question that needs several facts, one after the other. Say what the question gives: each name, place, date or description it states, as the question words it, with its kind (who, where, when or what). Say what it finally asks. Then the first hop: the single fact to find first, as a short question, and the keys to look it up by (names, places or dates the question gives).
        """;

    public const string StepPrompt = """
        You answer a question by connecting facts noted from encyclopedia passages. You are shown the question, the hops answered so far with the row that answered each, the current hop (one fact to find), and rows found by the keys looked up. Each row is: id | who (type) | what | when | where | title of its passage.

        - pick: the id of the one row that answers the current hop, or "" when none does.
        - hop_answer: what that row gives for the hop, or "".
        - stop: "answer" when the hops answered so far answer the whole question; "continue" to look up the next hop; "cannot" only when no lookup could help any more.
        - answer: with stop "answer", the answer in a few words; else "".
        - next_hop: with stop "continue", the next single fact to find, as a short question using what is known now; when no row answered the current hop, the same hop.
        - next_keys: with stop "continue", the names, places or dates to look it up by: most often the answer just found; when no row answered, other names for what the hop is about, not those looked up at earlier steps.
        """;

    public sealed record Step(string Hop, IReadOnlyList<string> Keys, IReadOnlyList<string> Shown, string Pick, string HopAnswer, string Stop);

    public sealed record Found(IReadOnlyList<Step> Steps, IReadOnlyList<NoteRow> Path, string Answer, string Stop, string Asks, IReadOnlyList<string> Gives, int Calls, string? Error);

    internal static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "did", "do", "does", "for", "from", "has", "have", "how", "in", "is",
        "it", "its", "of", "on", "or", "that", "the", "this", "to", "was", "were", "what", "when", "where", "which", "who",
        "whom", "whose", "why", "with",
    };

    internal static HashSet<string> Words(string text) =>
        [.. Notepad.Normal(text).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !Stopwords.Contains(w))];

    /// <summary>
    /// The rows the keys find, best first for the hop: a row whose who a key names before one only holding it, then the
    /// share of the hop's words in the row, then the order noted; rows already on the path left out.
    /// </summary>
    public List<NoteRow> Rank(IReadOnlyList<string> keys, string hop, IReadOnlySet<string> onPath)
    {
        var hopWords = Words(hop);
        var normalKeys = keys.Select(Notepad.Normal).ToHashSet(StringComparer.Ordinal);
        var found = new Dictionary<string, (NoteRow Row, int Order)>(StringComparer.Ordinal);
        foreach (var key in keys)
            foreach (var row in notepad.Find(key))
                found.TryAdd(row.Id, (row, found.Count));
        double Score(NoteRow row)
        {
            var who = notepad.Who(row.WhoId);
            var named = who.Names.Any(n => normalKeys.Contains(Notepad.Normal(n))) ? 1 : 0;
            var words = Words($"{row.Who} {string.Join(' ', row.Aliases)} {row.What} {string.Join(' ', row.Names)} {row.When} {row.WhenIso} {row.Where} {row.WherePlace} {row.Title}");
            var share = hopWords.Count == 0 ? 0 : (double)hopWords.Count(words.Contains) / hopWords.Count;
            return named + share;
        }
        return [.. found.Values.Where(f => !onPath.Contains(f.Row.Id))
            .OrderByDescending(f => Score(f.Row)).ThenBy(f => f.Order).Take(Candidates).Select(f => f.Row)];
    }

    public async Task<Found> SearchAsync(string question, CancellationToken ct)
    {
        var steps = new List<Step>();
        var path = new List<(NoteRow Row, string Hop, string Answer)>();
        var calls = 0;
        try
        {
            calls++;
            var read = await ReadAsync(model, question, ct);
            var gives = read.Gives.Select(g => $"{g.Kind}: {g.Text}").ToList();
            var (asks, hop) = (read.Asks, read.Hop);
            var keys = read.Keys.ToList();
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var s = 0; s < MaxSteps; s++)
            {
                var onPath = path.Select(p => p.Row.Id).ToHashSet(StringComparer.Ordinal);
                var shown = Rank(keys, hop, onPath);
                var message = new StringBuilder();
                message.Append(CultureInfo.InvariantCulture, $"Question: {question}\nIt asks: {asks}\n\nHops answered so far:\n");
                if (path.Count == 0)
                    message.Append("none\n");
                foreach (var (row, h, a) in path)
                    message.Append(CultureInfo.InvariantCulture, $"- {h} -> {a} (row {row.Line(notepad.Who(row.WhoId).Name)})\n");
                message.Append(CultureInfo.InvariantCulture, $"\nCurrent hop: {hop}\nLooked up by: {string.Join("; ", keys)}\n");
                if (tried.Except(keys, StringComparer.OrdinalIgnoreCase).ToList() is { Count: > 0 } before)
                    message.Append(CultureInfo.InvariantCulture, $"Looked up at earlier steps: {string.Join("; ", before)}\n");
                message.Append("\nRows found:\n");
                tried.UnionWith(keys);
                message.Append(shown.Count == 0 ? "none\n" : string.Join('\n', shown.Select(r => r.Line(notepad.Who(r.WhoId).Name))) + "\n");
                calls++;
                var reply = Json(await AskAsync(StepPrompt, message.ToString(), StepSchema, ct));
                var pick = reply?["pick"]?.ToString() ?? "";
                var picked = shown.FirstOrDefault(r => r.Id == pick);
                var stop = reply?["stop"]?.ToString() ?? "cannot";
                steps.Add(new Step(hop, keys, [.. shown.Select(r => r.Id)], picked?.Id ?? "", reply?["hop_answer"]?.ToString() ?? "", stop));
                if (picked is not null)
                    path.Add((picked, hop, reply?["hop_answer"]?.ToString() ?? ""));
                if (stop == "answer")
                    return new Found(steps, [.. path.Select(p => p.Row)], reply?["answer"]?.ToString() ?? "", "answer", asks, gives, calls, null);
                if (stop != "continue")
                    return new Found(steps, [.. path.Select(p => p.Row)], "", "cannot", asks, gives, calls, null);
                hop = reply?["next_hop"]?.ToString() is { Length: > 0 } next ? next : hop;
                List<string> nextKeys = [.. (reply?["next_keys"]?.AsArray() ?? []).Select(k => k?.ToString() ?? "").Where(k => k.Length > 0)];
                keys = nextKeys.Count > 0 ? nextKeys : picked is null ? keys : [.. picked.Names.Prepend(picked.Who)];
            }
            return new Found(steps, [.. path.Select(p => p.Row)], "", "steps", asks, gives, calls, null);
        }
        catch (Exception e) when (e is not OperationCanceledException and not SpendingLimitExceededException)
        {
            return new Found(steps, [.. path.Select(p => p.Row)], "", "error", "", [], calls, $"{e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>A question read into what it gives (kind and text), what it asks, its first hop and the keys to look
    /// that hop up by (the gives' texts when the reply names none).</summary>
    public sealed record Reading(IReadOnlyList<(string Kind, string Text)> Gives, string Asks, string Hop, IReadOnlyList<string> Keys);

    /// <summary>The question read by <see cref="ReadPrompt"/>: one call.</summary>
    public static async Task<Reading> ReadAsync(IAgentModel model, string question, CancellationToken ct)
    {
        var read = Json(await AskAsync(model, ReadPrompt, $"Question: {question}", ReadSchema, ct));
        var gives = (read?["gives"]?.AsArray() ?? []).Select(g => (g?["kind"]?.ToString() ?? "", g?["text"]?.ToString() ?? "")).ToList();
        List<string> keys = [.. (read?["keys"]?.AsArray() ?? []).Select(k => k?.ToString() ?? "").Where(k => k.Length > 0)];
        if (keys.Count == 0)
            keys = [.. gives.Select(g => g.Item2).Where(k => k.Length > 0)];
        return new Reading(gives, read?["asks"]?.ToString() ?? "", read?["hop"]?.ToString() ?? question, keys);
    }

    private Task<string> AskAsync(string prompt, string message, string schema, CancellationToken ct) => AskAsync(model, prompt, message, schema, ct);

    internal static async Task<string> AskAsync(IAgentModel model, string prompt, string message, string schema, CancellationToken ct) =>
        (await model.GenerateAsync(new AgentRequest
        {
            SystemPrompt = prompt,
            Messages = [AgentMessage.User(message)],
            ResponseFormat = new AgentResponseFormat("search", schema),
        }, ct)).Text ?? "";

    internal static JsonNode? Json(string reply)
    {
        var (start, end) = (reply.IndexOf('{', StringComparison.Ordinal), reply.LastIndexOf('}'));
        try
        {
            return start >= 0 && end > start ? JsonNode.Parse(reply[start..(end + 1)]) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly string ReadSchema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["gives"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("who", "where", "when", "what") },
                        ["text"] = new JsonObject { ["type"] = "string" },
                    },
                    ["required"] = new JsonArray("kind", "text"),
                    ["additionalProperties"] = false,
                },
            },
            ["asks"] = new JsonObject { ["type"] = "string" },
            ["hop"] = new JsonObject { ["type"] = "string" },
            ["keys"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        },
        ["required"] = new JsonArray("gives", "asks", "hop", "keys"),
        ["additionalProperties"] = false,
    }.ToJsonString();

    private static readonly string StepSchema = new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["pick"] = new JsonObject { ["type"] = "string" },
            ["hop_answer"] = new JsonObject { ["type"] = "string" },
            ["stop"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("continue", "answer", "cannot") },
            ["answer"] = new JsonObject { ["type"] = "string" },
            ["next_hop"] = new JsonObject { ["type"] = "string" },
            ["next_keys"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
        },
        ["required"] = new JsonArray("pick", "hop_answer", "stop", "answer", "next_hop", "next_keys"),
        ["additionalProperties"] = false,
    }.ToJsonString();
}
