using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Routing;
using Ananke.Orchestration.Knowledge;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The QA pass on a sample: the top chunks as context in the dataset's own prompt, one model call per query, scored
/// by the dataset's own rule (any word shared with the gold answer, after the answer's quote is taken out), by the same
/// rule on words with punctuation left out (<c>Yes.</c> matches <c>Yes</c>), and by a strict one (the normalized answer
/// equals the gold one). Every call spends from one <see cref="SpendingLimit"/>, has a
/// time limit and one attempt; a few run at once.
/// </summary>
internal static partial class Qa
{
    private const int Parallel = 4;

    internal const string Prefix =
        "Below is a question followed by some context from different sources. Please answer the question based on the " +
        "context. The answer to the question is a word or entity. If the provided information is insufficient to answer " +
        "the question, respond 'Insufficient Information'. Answer directly without explanation.";

    /// <param name="PerType">Queries asked per question type.</param>
    /// <param name="Top">Search results put in the context.</param>
    /// <param name="Mode">The search mode.</param>
    /// <param name="MaxCost">The run's spending limit, in USD.</param>
    /// <param name="MaxPerSource">At most this many results per article; null for no limit.</param>
    /// <param name="Join">When set, an article's results are joined into one.</param>
    /// <param name="Gold">When set, the context is the query's own evidence sentences, each under its article's title, outlet
    /// and date, with no search: the most any retrieval could hand the model.</param>
    /// <param name="HeldOut">When set, the sample is spread over the queries the tuned sample (<see cref="TunedPerType"/> per
    /// type, the one Ananke's search settings were chosen on) leaves out, so none of them is asked.</param>
    public sealed record Settings(int PerType, int Top, SearchMode Mode, decimal MaxCost, int? MaxPerSource, bool Join, bool Gold = false, bool HeldOut = false);

    /// <summary>Queries per type in the sample the 2026-11-03 search settings were tuned on.</summary>
    public const int TunedPerType = 50;

    public static async Task<JsonObject> RunAsync(BenchIndex index, IReadOnlyList<Query> queries, Settings settings, CancellationToken ct)
    {
        var sample = queries.GroupBy(q => q.Type).OrderBy(g => g.Key, StringComparer.Ordinal)
            .SelectMany(g => Sample([.. g], settings.PerType, settings.HeldOut)).ToList();
        var asked = await AskAllAsync(sample, settings.MaxCost, q => new JsonObject { ["type"] = q.Type },
            (model, query) => AnswerAsync(index, model, query, settings, ct), ct);
        index.Embedder.Save();

        var answered = asked.Answered;
        var byType = new JsonObject();
        foreach (var group in answered.GroupBy(r => (string)r["type"]!).OrderBy(g => g.Key, StringComparer.Ordinal))
            byType[group.Key] = Scores([.. group]);
        var result = Scores(answered);
        result["by_type"] = byType;
        asked.Describe(result);
        return result;
    }

    /// <summary>A run's rows (null for an item never reached) and what it spent.</summary>
    internal sealed record Asked(JsonObject?[] Rows, SpendingLimit Limit, ModelRole Role)
    {
        /// <summary>The rows with an answer.</summary>
        public List<JsonObject> Answered => [.. Rows.OfType<JsonObject>().Where(r => r.ContainsKey("answer"))];

        /// <summary>Adds the model, its provider and endpoint, the calls, the spend and every row to a run's results.</summary>
        public void Describe(JsonObject result)
        {
            result["model"] = Role.Model;
            result["reasoning_effort"] = Role.Effort;
            result["provider"] = Role.Provider;
            result["endpoint"] = Role.EndpointShown;
            result["asked"] = Rows.Length;
            result["failed"] = Rows.Count(r => r is not null && r.ContainsKey("error"));
            result["not_asked"] = Rows.Count(r => r is null || r.ContainsKey("stopped"));
            result["spent"] = Math.Round(Limit.Spent, 4);
            result["calls"] = Limit.Calls;
            result["capped_replies"] = Limit.CappedReplies;
            result["unpriced_calls"] = Limit.UnpricedCalls;
            result["rows"] = new JsonArray([.. Rows.OfType<JsonObject>()]);
        }
    }

    /// <summary>
    /// Asks the model about every item, a few at once, every call spending from one limit of <paramref name="maxCost"/>
    /// USD. <paramref name="identity"/> gives the row kept for an item whose call failed or was never made.
    /// </summary>
    internal static Task<Asked> AskAllAsync<T>(
        IReadOnlyList<T> items, decimal maxCost, Func<T, JsonObject> identity, Func<IAgentModel, T, Task<JsonObject>> answer, CancellationToken ct) =>
        AskAllAsync(items, Limit(maxCost), Parallel, identity, answer, ct);

    /// <summary>A spending limit of <paramref name="maxCost"/> USD; a call whose provider reports no cost (Anthropic, most
    /// OpenAI-compatible endpoints) is priced at the list rates of <see cref="ListCost"/>.</summary>
    internal static SpendingLimit Limit(decimal maxCost) =>
        new(maxCost: maxCost, maxCappedReplies: 5, fallbackRates: FallbackRates);

    /// <summary>0.10 and 0.50 USD per million input and output tokens, the list rates of the default model and of
    /// claude-haiku-5-5 for a prompt of up to <see cref="LongPromptTokens"/>.</summary>
    internal static readonly ModelCostRates FallbackRates = ModelCostRates.PerMillion(0.10m, 0.50m);

    /// <summary>The input tokens past which claude-haiku-5-5 prices a whole call at <see cref="LongPromptRates"/>.</summary>
    internal const int LongPromptTokens = 100_000;

    /// <summary>0.50 and 2.50 USD per million input and output tokens, claude-haiku-5-5's list rates for a longer prompt.</summary>
    internal static readonly ModelCostRates LongPromptRates = ModelCostRates.PerMillion(0.50m, 2.50m);

    /// <summary>A call's cost at the list rates: <see cref="FallbackRates"/>, or <see cref="LongPromptRates"/> for the whole
    /// call when its input is over <see cref="LongPromptTokens"/>.</summary>
    internal static decimal ListCost(TokenUsage usage) =>
        (usage.InputTokens > LongPromptTokens ? LongPromptRates : FallbackRates).EstimateCost(usage);

    /// <summary>As above, spending from <paramref name="limit"/>, which several runs can share, <paramref name="parallel"/>
    /// calls at once.</summary>
    internal static async Task<Asked> AskAllAsync<T>(
        IReadOnlyList<T> items, SpendingLimit limit, int parallel, Func<T, JsonObject> identity, Func<IAgentModel, T, Task<JsonObject>> answer, CancellationToken ct)
    {
        var role = ModelRole.Read(ModelRole.Answering);
        return new(await AskAllAsync(items, role.Create(limit), parallel, identity, answer, ct), limit, role);
    }

    /// <summary>As above, asking <paramref name="model"/>, which refuses calls by its own spending limit; the rows
    /// alone.</summary>
    internal static async Task<JsonObject?[]> AskAllAsync<T>(
        IReadOnlyList<T> items, IAgentModel model, int parallel, Func<T, JsonObject> identity, Func<IAgentModel, T, Task<JsonObject>> answer, CancellationToken ct)
    {
        var rows = new JsonObject?[items.Count];
        var stopped = false;
        using var gate = new SemaphoreSlim(parallel);
        await Task.WhenAll(items.Select(async (item, i) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (Volatile.Read(ref stopped))
                    return;
                rows[i] = await answer(model, item);
            }
            catch (SpendingLimitExceededException e)
            {
                Volatile.Write(ref stopped, true);
                rows[i] = identity(item);
                rows[i]!["stopped"] = e.Message;
            }
            // Any other failure of one call (a timeout, or an error status from OpenRouter, which the OpenAI client
            // throws as its own exception type) is recorded on its row, so the answers already paid for are kept.
            catch (Exception e) when (e is not OperationCanceledException)
            {
                rows[i] = identity(item);
                rows[i]!["error"] = e.GetType().Name;
                rows[i]!["error_message"] = e.Message.Length > 300 ? e.Message[..300] : e.Message;
            }
            finally
            {
                gate.Release();
            }
        }));
        return rows;
    }

    private static async Task<JsonObject> AnswerAsync(BenchIndex index, IAgentModel model, Query query, Settings settings, CancellationToken ct)
    {
        var top = settings.Gold
            ? []
            : await index.Store.SearchAsync(query.Text, new SearchOptions { Mode = settings.Mode, TopK = settings.Top, MaxPerSource = settings.MaxPerSource, JoinPerSource = settings.Join }, ct);
        var context = settings.Gold
            ? string.Join("\n\n--------------\n\n", query.Evidence.Select(e => $"[title: {e.Title} · source: {e.Source} · published_at: {e.Published_at}]\n{e.Fact}"))
            : string.Join("\n\n--------------\n\n", top.Select(c => c.Text));
        var (answer, response) = await AskAsync(model, query.Text, context, ct);
        var evidence = query.Evidence.Select(e => e.Url).ToHashSet(StringComparer.Ordinal);
        var inContext = top.Select(Retrieval.Source).ToHashSet(StringComparer.Ordinal);
        return new JsonObject
        {
            ["type"] = query.Type,
            ["query"] = query.Text,
            ["gold"] = query.Answer,
            ["answer"] = answer,
            ["official"] = Official(answer, query.Answer),
            ["official_words"] = OfficialWords(answer, query.Answer),
            ["strict"] = Strict(answer, query.Answer),
            ["evidence_in_context"] = evidence.Count == 0 || settings.Gold ? null : Math.Round((double)evidence.Count(inContext.Contains) / evidence.Count, 3),
            ["stop"] = response.StopReason.ToString(),
            ["context"] = new JsonArray([.. top.Select(c => (JsonNode)new JsonObject { ["url"] = Retrieval.Source(c), ["score"] = Math.Round(c.Score, 5) })]),
        };
    }

    /// <summary>One question in the dataset's prompt, with its context; the answer as the dataset's extraction reads it.</summary>
    internal static async Task<(string Answer, AgentResponse Response)> AskAsync(IAgentModel model, string question, string context, CancellationToken ct)
    {
        var response = await model.GenerateAsync(new AgentRequest
        {
            Messages = [AgentMessage.User($"{Prefix}\n\nQuestion: {question}\n\nContext:\n\n{context}")],
        }, ct);
        return (Extract(response.Text ?? ""), response);
    }

    /// <summary>A type's sample: spread over all its queries, or held out, over those the tuned sample leaves out.</summary>
    internal static IEnumerable<Query> Sample(IReadOnlyList<Query> queries, int take, bool heldOut) =>
        heldOut ? Spread([.. queries.Except(Spread(queries, TunedPerType))], take) : Spread(queries, take);

    /// <summary>Every <c>n</c>-th of a type's queries, so the sample spreads across the file.</summary>
    private static IEnumerable<Query> Spread(IReadOnlyList<Query> queries, int take)
    {
        var step = Math.Max(1, queries.Count / Math.Max(1, take));
        return Enumerable.Range(0, Math.Min(take, queries.Count)).Select(i => queries[i * step]);
    }

    /// <summary>The dataset's extraction: the text inside <c>The answer to the question is "…"</c>, else all of it.</summary>
    private static string Extract(string text) =>
        AnswerQuote().Match(text) is { Success: true } m ? m.Groups[1].Value : text.Trim();

    /// <summary>The dataset's rule: any word, split on whitespace and lower-cased, in both.</summary>
    internal static bool Official(string answer, string gold) =>
        answer.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Intersect(gold.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Any();

    /// <summary>The dataset's rule on words: letters and digits only, so punctuation never decides a match.</summary>
    internal static bool OfficialWords(string answer, string gold) =>
        Word().Matches(answer.ToLowerInvariant()).Select(m => m.Value)
            .Intersect(Word().Matches(gold.ToLowerInvariant()).Select(m => m.Value)).Any();

    /// <summary>The normalized answer (lower case, no punctuation or articles) equals the normalized gold answer.</summary>
    internal static bool Strict(string answer, string gold) => Normal(answer) == Normal(gold);

    internal static string Normal(string text) =>
        string.Join(' ', Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => w is not ("a" or "an" or "the")));

    internal static JsonObject Scores(IReadOnlyList<JsonObject> rows) => new()
    {
        ["answered"] = rows.Count,
        ["official_accuracy"] = rows.Count == 0 ? 0 : Math.Round(rows.Average(r => (bool)r["official"]! ? 1.0 : 0), 4),
        ["official_words_accuracy"] = rows.Count == 0 ? 0 : Math.Round(rows.Average(r => (bool)r["official_words"]! ? 1.0 : 0), 4),
        ["strict_accuracy"] = rows.Count == 0 ? 0 : Math.Round(rows.Average(r => (bool)r["strict"]! ? 1.0 : 0), 4),
    };

    [GeneratedRegex("The answer to the question is \"(.*?)\"", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex AnswerQuote();

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.None, matchTimeoutMilliseconds: 250)]
    private static partial Regex Word();
}
