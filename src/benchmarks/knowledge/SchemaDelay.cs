using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Graph;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Anthropic;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Knowledge.Entities;
using Anthropic;
using Anthropic.Core;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// How long Claude takes to start its reply to entity search's requests, each sent for the first time and repeated, and
/// how many replies name no entity offered. Anthropic compiles a schema it has not seen before the model runs;
/// <see cref="EntitySearch"/> sends the same one at every step, so only a run's first question can wait for that. The
/// requests are the ones entity search itself makes at its first step, over
/// hybrid's top 20 with the paragraphs' recorded tags as their entities; each is sent as <see cref="Arms"/> lists, one
/// call at a time. Anthropic keeps a compiled schema for 24 hours, so a run within a day of another finds it compiled.
/// </summary>
internal static class SchemaDelay
{
    /// <summary>A question's calls, in order: with no schema, with the schema, the same request twice
    /// more, and with no schema again, so a drift within the question shows.</summary>
    public static readonly string[] Arms = ["no_schema", "first", "repeat", "repeat", "no_schema"];

    /// <summary>The same request once more, after every question's <see cref="Arms"/>, minutes later.</summary>
    public const string Later = "later";

    /// <summary>The first step of <see cref="EntitySearch"/> when the model's pick is <paramref name="reply"/>, and the
    /// request it made for it; null when it offers no entity. The question is read into no entity, so only the passages'
    /// are offered.</summary>
    private static async Task<(AgentRequest Pick, EntitySearchStep Step)?> FirstStepAsync(
        IKnowledgeStore store, EntityIndex index, string question, string? reply, CancellationToken ct)
    {
        var recorder = new Recorder(reply);
        var result = await new EntitySearch(store, index, recorder, new EntitySearchOptions { Steps = 1 })
            .SearchAsync(question, Qa.Limit(1m), MusiqueEntitySearch.Search, ct);
        return recorder.Pick is { } pick ? (pick, result.Steps[0]) : null;
    }

    /// <summary>The middle value, the mean of the middle two when there is an even number.</summary>
    private static double Median(IEnumerable<double> values)
    {
        List<double> sorted = [.. values.Order()];
        return (sorted[(sorted.Count - 1) / 2] + sorted[sorted.Count / 2]) / 2;
    }

    public static async Task<JsonObject> RunAsync(string directory, decimal maxCost, int questions, int skip, CancellationToken ct)
    {
        var role = ModelRole.Read(ModelRole.Answering);
        if (role.Provider != ModelRole.Anthropic)
            throw new ArgumentException($"schema-delay times Anthropic's own service: set {ModelRole.Answering}_PROVIDER={ModelRole.Anthropic}");
        var key = Environment.GetEnvironmentVariable(ModelRole.AnthropicKey)?.Trim();
        if (string.IsNullOrEmpty(key))
            throw new InvalidOperationException($"{ModelRole.AnthropicKey} is not set");
        // No retry: one would be timed as part of the delay. Anthropic's own address, whatever ANTHROPIC_BASE_URL names.
        var limit = Qa.Limit(maxCost);
        var opened = new OpenedClock();
        using var http = new HttpClient(opened);
        var model = new AnthropicAgentModel(new AnthropicClient(new ClientOptions { ApiKey = key, BaseUrl = EnvironmentUrl.Production, MaxRetries = 0, HttpClient = http }), role.Model).WithSpendingLimit(limit);

        var loaded = await MusiqueSpike.LoadAsync(directory, [.. MusiqueSpike.RestIds().Skip(skip).Take(questions)], ct);
        await using var bench = loaded.Index;
        var chunks = await ((IListableKnowledgeStore)bench.Store).ListAsync(new KnowledgeFilter(), limit: loaded.Pool.Count + 1, ct: ct);
        var index = new EntityIndex(new InMemoryKnowledgeGraph());
        foreach (var chunk in chunks)
            await index.AddAsync(new TextEntities(chunk.Id,
                [.. loaded.Tags.GetValueOrDefault(Retrieval.Source(chunk), []).Select(t => new Entity(t.Text, t.Kind, t.Text))], []), ct);

        var started = DateTimeOffset.UtcNow;
        var rows = new JsonArray();
        var picks = new List<(string Question, AgentRequest Pick)>();
        string? stopped = null;
        async Task AddAsync(JsonNode row, string arm, string question, AgentRequest request)
        {
            var call = await TimeAsync(model, opened, request, ct);
            call["arm"] = arm;
            if (request.ResponseFormat is not null)
                call["picked"] = (await FirstStepAsync(bench.Store, index, question, (string?)call["reply"], ct))!.Value.Step.Picked;
            row["calls"]!.AsArray().Add(call);
        }
        try
        {
            // Opens the connection, so the first call timed does not.
            await TimeAsync(model, opened, new AgentRequest { Messages = [AgentMessage.User("Reply with the word ready.")] }, ct);
            foreach (var question in loaded.Questions)
            {
                if (await FirstStepAsync(bench.Store, index, question.Text, reply: null, ct) is not var (pick, step))
                    continue;
                var row = new JsonObject { ["id"] = question.Id, ["offered"] = step.Offered.Count, ["schema_chars"] = pick.ResponseFormat!.JsonSchema.Length, ["calls"] = new JsonArray() };
                rows.Add(row);
                picks.Add((question.Text, pick));
                foreach (var arm in Arms)
                    await AddAsync(row, arm, question.Text, arm == "no_schema" ? pick with { ResponseFormat = null } : pick);
                Console.WriteLine($"{question.Id}: {row["offered"]} offered; opened/first text, ms: {string.Join(", ", row["calls"]!.AsArray().Select(c => $"{c!["arm"]} {c["opened_ms"]}/{c["first_text_ms"]}"))}");
            }
            foreach (var (row, (question, pick)) in rows.Zip(picks))
                await AddAsync(row!, Later, question, pick);
        }
        catch (Exception e)
        {
            // The first failure, the spending limit and the deadline included, ends the run; the calls paid for are kept.
            stopped = $"{e.GetType().Name}: {e.Message}";
        }

        var result = role.Describe();
        result["started"] = started.ToString("u", CultureInfo.InvariantCulture);
        result["skipped_questions"] = skip;
        result["untagged_paragraphs"] = loaded.Pool.Count(p => !loaded.Tags.ContainsKey(p.Source));
        result["calls"] = limit.Calls;
        result["spent"] = Math.Round(limit.Spent, 4);
        result["max_cost"] = maxCost;
        result["stopped"] = stopped;
        result["summary"] = Summary(rows);
        result["rows"] = rows;
        return result;
    }

    /// <summary>Each arm's times over the questions, the first call's with the schema less the mean of its two repeats',
    /// question by question, and how many replies held to the schema name no entity offered. A question whose <see cref="Arms"/> were not all timed is left out.</summary>
    private static JsonObject Summary(JsonArray allRows)
    {
        List<JsonNode> rows = [.. allRows.OfType<JsonNode>().Where(r => r["calls"]!.AsArray().Count >= Arms.Length)];
        List<double> Times(JsonNode row, string arm, string time) =>
            [.. row["calls"]!.AsArray().Where(c => (string)c!["arm"]! == arm).Select(c => (double)c![time]!)];
        static JsonObject Spread(IReadOnlyCollection<double> values) => new()
        {
            ["calls"] = values.Count,
            ["median"] = Math.Round(Median(values)),
            ["mean"] = Math.Round(values.Average()),
            ["min"] = Math.Round(values.Min()),
            ["max"] = Math.Round(values.Max()),
        };
        var summary = new JsonObject { ["questions"] = rows.Count };
        if (rows.Count == 0)
            return summary;
        foreach (var arm in Arms.Append(Later).Distinct().Where(arm => rows.Any(r => Times(r, arm, "opened_ms").Count > 0)))
            summary[arm] = new JsonObject
            {
                ["opened_ms"] = Spread([.. rows.SelectMany(r => Times(r, arm, "opened_ms"))]),
                ["first_text_ms"] = Spread([.. rows.SelectMany(r => Times(r, arm, "first_text_ms"))]),
                ["whole_reply_ms"] = Spread([.. rows.SelectMany(r => Times(r, arm, "whole_reply_ms"))]),
            };
        foreach (var time in new[] { "opened_ms", "first_text_ms" })
            summary[$"first_less_repeat_{time}"] = Spread(
                [.. rows.Select(r => Times(r, "first", time).Single() - Times(r, "repeat", time).Average())]);
        List<JsonNode> held = [.. rows.SelectMany(r => r["calls"]!.AsArray()).OfType<JsonNode>().Where(c => c.AsObject().ContainsKey("picked"))];
        summary["schema_replies"] = held.Count;
        summary["naming_no_entity_offered"] = held.Count(c => c["picked"] is null);
        return summary;
    }

    private static async Task<JsonObject> TimeAsync(IStreamingAgentModel model, OpenedClock opened, AgentRequest request, CancellationToken ct)
    {
        var clock = opened.Clock = Stopwatch.StartNew();
        double? first = null;
        AgentResponse? reply = null;
        await foreach (var chunk in model.GenerateStreamAsync(request, ct))
        {
            if (chunk.TextDelta is { Length: > 0 })
                first ??= clock.Elapsed.TotalMilliseconds;
            reply = chunk.CompletedResponse ?? reply;
        }
        var whole = clock.Elapsed.TotalMilliseconds;
        return new JsonObject
        {
            ["opened_ms"] = Math.Round(opened.Opened),
            ["first_text_ms"] = Math.Round(first ?? throw new InvalidDataException("the reply holds no text")),
            ["whole_reply_ms"] = Math.Round(whole),
            ["input_tokens"] = reply?.Usage?.InputTokens,
            ["output_tokens"] = reply?.Usage?.OutputTokens,
            ["reply"] = reply?.Text,
        };
    }

    /// <summary>Notes when a call's response opens (its headers are read). The model's thinking, whose length differs from
    /// call to call, comes after that and before the first text.</summary>
    private sealed class OpenedClock() : DelegatingHandler(new SocketsHttpHandler())
    {
        public Stopwatch Clock { get; set; } = new();

        public double Opened { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);
            Opened = Clock.Elapsed.TotalMilliseconds;
            return response;
        }
    }

    /// <summary>Reads the question into no entity, then keeps the pick's request and answers it with <paramref name="reply"/>.</summary>
    private sealed class Recorder(string? reply) : IAgentModel
    {
        private bool _read;

        public AgentRequest? Pick { get; private set; }

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            if (_read)
            {
                Pick = request;
                return Task.FromResult(new AgentResponse { Text = reply });
            }
            _read = true;
            return Task.FromResult(new AgentResponse { Text = """{"entities":[]}""" });
        }
    }
}
