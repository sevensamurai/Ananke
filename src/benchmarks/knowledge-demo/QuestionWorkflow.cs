using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Knowledge;
using Ananke.Orchestration.Workflows;

namespace Ananke.Benchmarks.Knowledge.Demo;

/// <summary>How a candidate name is picked: <see cref="TopRarest"/> or <see cref="Rarest"/>.</summary>
internal enum PickRule
{
    /// <summary>From the best-ranked found paragraph that has one, the candidate the question does not already contain
    /// that the fewest paragraphs carry.</summary>
    TopRarest,

    /// <summary>The candidate the fewest paragraphs carry.</summary>
    Rarest,
}

/// <summary>The settings a question is answered with, changed between questions.</summary>
internal sealed record DemoSettings(PickRule Rule = PickRule.TopRarest, int Picks = 3, int PerStep = 6, bool Answers = true, bool Stepping = false, bool ShowPrompt = false);

/// <summary>A paragraph of the pool: its source id, title and text.</summary>
internal sealed record PoolParagraph(string Source, string Title, string Text);

/// <summary>A paragraph found by a job: the paragraph, the job that found it and its score there.</summary>
internal sealed record Found(PoolParagraph Paragraph, string Job, double Score);

/// <summary>A name tagged on a found paragraph, not followed yet, carried by at least one paragraph not found yet.</summary>
internal sealed record Candidate(string Name, string Kind, int Carriers, int NotFound, int From, bool InQuestion);

/// <summary>The answering model's reply, held to a JSON schema.</summary>
internal sealed record SourcedAnswer(
    [property: Description("The answer alone, a word or entity, or 'Insufficient Information' when the sources do not give it.")]
    string Answer,
    [property: Description("The sentence or words of one source that give the answer, copied exactly.")]
    string Quote,
    [property: Description("The title of the source the quote is copied from.")]
    string Title);

/// <summary>One job's part of a question's trace: what it printed and the same as JSON.</summary>
internal sealed record TraceStep(string Job, List<string> Lines, JsonObject Data)
{
    public double Seconds { get; set; }
}

/// <summary>A question's state as it goes through the jobs.</summary>
internal sealed class DemoState(string question, DemoSettings settings, IReadOnlySet<string>? supporting = null)
{
    public string Question { get; } = question;

    /// <summary>For a question of the spike's 40, its supporting paragraphs' source ids; empty for a typed question.</summary>
    public IReadOnlySet<string> Supporting { get; } = supporting ?? new HashSet<string>();

    public DemoSettings Settings { get; } = settings;

    /// <summary>Every paragraph found so far, in the order found.</summary>
    public List<Found> Found { get; } = [];

    /// <summary>The names followed so far, in order.</summary>
    public List<string> Followed { get; } = [];

    /// <summary>The name the last pick chose; null when it found no candidate.</summary>
    public string? Picked { get; set; }

    public List<PoolParagraph> Sources { get; } = [];

    public SourcedAnswer? Reply { get; set; }

    /// <summary>The check's result: the answer, or null for not found.</summary>
    public string? Result { get; set; }

    public string? NotFoundReason { get; set; }

    public List<TraceStep> Trace { get; } = [];

    public bool Contains(string source) => Found.Any(f => f.Paragraph.Source == source);
}

/// <summary>
/// A question answered by a fixed workflow, each step a named job of one <see cref="Workflow{TState}"/>: search (hybrid,
/// with the question), then pick and follow (a name tagged on what was found, and the paragraphs that carry it) up to
/// <see cref="DemoSettings.Picks"/> times or until no candidate is left, sources, and with answers on, answer (one call
/// held to a JSON schema) and check (the quote in the named source and the answer in the quote). No model chooses what
/// to search or which name to follow.
/// </summary>
internal sealed class QuestionWorkflow(
    IKnowledgeStore store,
    IReadOnlyDictionary<string, PoolParagraph> pool,
    IReadOnlyDictionary<string, List<MusiqueTags.Tag>> tags,
    IAgentModel? model)
{
    /// <summary>A search asks the store for at least this many results and keeps the first <see cref="DemoSettings.PerStep"/>,
    /// so the same query gives the same paragraphs whatever the number kept.</summary>
    public const int Asked = 20;

    private const int Shown = 110;

    private const int PassedOver = 5;

    private const string SystemPrompt =
        "You answer a question from the numbered sources given, and from nothing else: never use what you know otherwise. " +
        "The answer is a word or entity. Copy, exactly, the words of one source that give it as the quote, and name that " +
        "source's title. If the sources do not give the answer, answer 'Insufficient Information' with an empty quote and title.";

    /// <summary>Each tag's text and the paragraphs that carry it.</summary>
    private readonly Dictionary<string, HashSet<string>> _carriers = Carriers(tags);

    /// <summary>The jobs, in the order they can run.</summary>
    public static readonly string[] Jobs = ["search", "pick", "follow", "sources", "answer", "check"];

    /// <summary>Each tag's text and the paragraphs that carry it, whatever its kind.</summary>
    internal static Dictionary<string, HashSet<string>> Carriers(IReadOnlyDictionary<string, List<MusiqueTags.Tag>> tags)
    {
        var carriers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (source, list) in tags)
        {
            foreach (var tag in list)
            {
                if (!carriers.TryGetValue(tag.Text, out var at))
                    carriers[tag.Text] = at = new HashSet<string>(StringComparer.Ordinal);
                at.Add(source);
            }
        }
        return carriers;
    }

    /// <summary>
    /// The workflow for one question; <paramref name="onStep"/> runs after each job with the job's trace step, and is
    /// where a step is printed and, when stepping, waited on.
    /// </summary>
    public Workflow<DemoState> Build(Func<TraceStep, Task> onStep)
    {
        var workflow = new Workflow<DemoState>("knowledge-demo")
            .Job("search", SearchAsync)
            .Job("pick", (s, _) => Task.FromResult(Pick(s)))
            .Job("follow", FollowAsync)
            .Job("sources", (s, _) => Task.FromResult(Sources(s)))
            .Job("answer", AnswerAsync)
            .Job("check", (s, _) => Task.FromResult(Check(s)))
            .Then("search", Workflow.Decide<DemoState>(s => s.Settings.Picks > 0 ? "pick" : "sources"))
            .Then("pick", Workflow.Decide<DemoState>(s => s.Picked is null ? "sources" : "follow"))
            .Then("follow", Workflow.Decide<DemoState>(s => s.Followed.Count >= s.Settings.Picks ? "sources" : "pick"))
            .Then("sources", Workflow.Decide<DemoState>(s => s.Settings.Answers && model is not null ? "answer" : Workflow.End))
            .Then("answer", "check")
            .Then("check", Workflow.End);
        foreach (var job in Jobs)
        {
            var clock = new Stopwatch();
            workflow.OnEnter(job, _ =>
            {
                clock.Restart();
                return Task.CompletedTask;
            });
            workflow.OnExit(job, s =>
            {
                var step = s.Trace[^1];
                step.Seconds = clock.Elapsed.TotalSeconds;
                step.Data["seconds"] = Math.Round(step.Seconds, 3);
                return onStep(step);
            });
        }
        return workflow;
    }

    private async Task<DemoState> SearchAsync(DemoState s, CancellationToken ct)
    {
        var found = await SearchAsync(s.Question, null, s.Settings.PerStep, ct);
        var step = Step(s, "search", new JsonObject { ["query"] = s.Question });
        step.Lines.Add($"query: {s.Question}");
        Add(s, step, "search", found);
        return s;
    }

    private DemoState Pick(DemoState s)
    {
        var candidates = Candidates(s.Question, [.. s.Found.Select(f => f.Paragraph.Source)], s.Followed, tags, _carriers);
        var (picked, order, why) = Choose(candidates, s.Settings.Rule);
        s.Picked = picked?.Name;
        var step = Step(s, "pick", new JsonObject
        {
            ["rule"] = Rule(s.Settings.Rule),
            ["candidates"] = new JsonArray([.. candidates.Select(c => (JsonNode)Describe(s, c))]),
            ["picked"] = picked?.Name,
            ["why"] = why,
            ["passed_over"] = new JsonArray([.. order.Skip(1).Take(PassedOver).Select(c => (JsonNode)c.Name)]),
        });
        step.Lines.Add($"rule {Rule(s.Settings.Rule)}; {candidates.Count} candidates (paragraphs carrying each, paragraph it came from):");
        foreach (var group in candidates.GroupBy(c => c.From))
        {
            var from = s.Found[group.Key].Paragraph;
            step.Lines.Add($"  from {group.Key + 1}. {from.Title}: " + string.Join(", ",
                group.OrderBy(c => c.Carriers).ThenBy(c => c.Name, StringComparer.Ordinal)
                    .Select(c => $"{c.Name} ({c.Carriers}{(c.InQuestion ? ", in the question" : "")})")));
        }
        step.Lines.Add(picked is null ? $"picked: none, {why}" : $"picked: {picked.Name}, {why}");
        if (order.Count > 1)
            step.Lines.Add("passed over: " + string.Join(", ", order.Skip(1).Take(PassedOver).Select(c => $"{c.Name} ({c.Carriers})")));
        return s;
    }

    private async Task<DemoState> FollowAsync(DemoState s, CancellationToken ct)
    {
        var name = s.Picked!;
        s.Followed.Add(name);
        var carriers = _carriers[name].Where(c => !s.Contains(c)).OrderBy(c => c, StringComparer.Ordinal).ToList();
        var query = $"{s.Question} {name}";
        var found = await SearchAsync(query, carriers, s.Settings.PerStep, ct);
        var step = Step(s, "follow", new JsonObject { ["name"] = name, ["query"] = query, ["carriers_not_found"] = carriers.Count });
        step.Lines.Add($"follow {name}: paragraphs that carry it, not found yet: {carriers.Count}; ordered by: {query}");
        Add(s, step, "follow", found);
        return s;
    }

    private static DemoState Sources(DemoState s)
    {
        s.Sources.AddRange(s.Found.Select(f => f.Paragraph));
        var step = Step(s, "sources", new JsonObject
        {
            ["sources"] = new JsonArray([.. s.Sources.Select(p => (JsonNode)new JsonObject { ["source"] = p.Source, ["title"] = p.Title })]),
        });
        step.Lines.Add($"{s.Sources.Count} sources, in the order found:");
        step.Lines.AddRange(s.Sources.Select((p, i) => $"  {i + 1}. {p.Title}"));
        return s;
    }

    private async Task<DemoState> AnswerAsync(DemoState s, CancellationToken ct)
    {
        var prompt = Prompt(s.Question, s.Sources);
        var spent = new SpendingLimit(maxTokens: long.MaxValue, fallbackRates: Qa.FallbackRates);
        var step = Step(s, "answer", new JsonObject());
        if (s.Settings.ShowPrompt)
        {
            step.Lines.Add("system: " + SystemPrompt);
            step.Lines.AddRange(prompt.Split('\n'));
        }
        step.Data["prompt"] = prompt;
        try
        {
            var job = AgentJobFactory.Create<SourcedAnswer, SourcedAnswer>("knowledge-demo-answer", model!.WithSpendingLimit(spent))
                .WithSystemPrompt(SystemPrompt)
                .WithPrompt(_ => prompt)
                .MapResult((_, reply) => reply)
                .Build();
            s.Reply = await job.ExecuteAsync(new SourcedAnswer("", "", ""), ct);
            step.Lines.Add($"answer: {s.Reply.Answer}");
            step.Lines.Add($"quote: {s.Reply.Quote}");
            step.Lines.Add($"title: {s.Reply.Title}");
            step.Data["reply"] = new JsonObject { ["answer"] = s.Reply.Answer, ["quote"] = s.Reply.Quote, ["title"] = s.Reply.Title };
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            step.Lines.Add($"the call failed: {e.Message}");
            step.Data["error"] = e.Message;
        }
        step.Lines.Add($"tokens {spent.Tokens}, cost ${spent.Spent.ToString("0.000000", CultureInfo.InvariantCulture)}");
        step.Data["tokens"] = spent.Tokens;
        step.Data["cost"] = Math.Round(spent.Spent, 6);
        return s;
    }

    private static DemoState Check(DemoState s)
    {
        var reason = s.Reply is null ? "the answering call failed" : Failed(s.Reply, s.Sources);
        s.Result = reason is null ? s.Reply!.Answer : null;
        s.NotFoundReason = reason;
        var step = Step(s, "check", new JsonObject { ["passed"] = reason is null, ["result"] = s.Result, ["failed"] = reason });
        step.Lines.Add(reason is null ? $"pass: {s.Result}" : $"not found: {reason}");
        return s;
    }

    /// <summary>
    /// Why a reply is not an answer, or null when it is: an answer of <c>Insufficient Information</c>, no source of the
    /// title it names, a quote in no source of that title, or an answer not in its quote. Text is compared lower-cased,
    /// without punctuation or articles, with its words in order.
    /// </summary>
    internal static string? Failed(SourcedAnswer reply, IReadOnlyList<PoolParagraph> sources)
    {
        if (Musique.Insufficient(reply.Answer) || string.IsNullOrWhiteSpace(reply.Answer))
            return "the model found no answer in the sources";
        var titled = sources.Where(p => string.Equals(p.Title.Trim(), reply.Title.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (titled.Count == 0)
            return $"no source is titled '{reply.Title}'";
        var quote = Qa.Normal(reply.Quote);
        if (quote.Length == 0)
            return "the quote is empty";
        if (!titled.Any(p => Holds(p.Text, quote)))
            return $"the quote is not in the source titled '{reply.Title}'";
        return Holds(reply.Quote, Qa.Normal(reply.Answer)) ? null : "the answer is not in the quote";
    }

    private static bool Holds(string text, string normalWords) =>
        $" {Qa.Normal(text)} ".Contains($" {normalWords} ", StringComparison.Ordinal);

    /// <summary>
    /// The candidates, by the order their paragraphs were found: each name (not a date) tagged on a found paragraph,
    /// not followed yet, carried by at least one paragraph not found yet, once, from the first found paragraph that
    /// carries it. A name is in the question when its words are, whole and in order, compared as <see cref="Failed"/> does.
    /// </summary>
    internal static List<Candidate> Candidates(
        string question, IReadOnlyList<string> found, IReadOnlyCollection<string> followed,
        IReadOnlyDictionary<string, List<MusiqueTags.Tag>> tags, IReadOnlyDictionary<string, HashSet<string>> carriers)
    {
        var foundSet = found.ToHashSet(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var candidates = new List<Candidate>();
        for (var i = 0; i < found.Count; i++)
        {
            foreach (var tag in tags.GetValueOrDefault(found[i]) ?? [])
            {
                if (tag.Kind == "date" || followed.Contains(tag.Text) || !seen.Add(tag.Text))
                    continue;
                var holders = carriers[tag.Text];
                var notFound = holders.Count(h => !foundSet.Contains(h));
                if (notFound > 0)
                    candidates.Add(new Candidate(tag.Text, tag.Kind, holders.Count, notFound, i, Holds(question, Qa.Normal(tag.Text))));
            }
        }
        return candidates;
    }

    /// <summary>The candidate picked by <paramref name="rule"/>, those it could pick in its order (the picked one
    /// first), and why. Ties go to the name first in ordinal order.</summary>
    internal static (Candidate? Picked, List<Candidate> Order, string Why) Choose(IReadOnlyList<Candidate> candidates, PickRule rule)
    {
        if (rule == PickRule.Rarest)
        {
            var order = candidates.OrderBy(c => c.Carriers).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();
            return order.Count == 0
                ? (null, order, "no candidate is left")
                : (order[0], order, $"carried by {order[0].Carriers} paragraphs, the fewest of all candidates");
        }
        var eligible = candidates.Where(c => !c.InQuestion).OrderBy(c => c.From).ThenBy(c => c.Carriers).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();
        if (eligible.Count == 0)
            return (null, eligible, candidates.Count == 0 ? "no candidate is left" : "every candidate is in the question already");
        var first = eligible[0];
        return (first, eligible, $"from found paragraph {first.From + 1}, the best-ranked with a name the question does not hold; carried by {first.Carriers} paragraphs, the fewest there");
    }

    /// <summary>The user's message to the answering model: the question and each source under its title.</summary>
    internal static string Prompt(string question, IReadOnlyList<PoolParagraph> sources)
    {
        var text = new StringBuilder($"Question: {question}\n\nSources:\n");
        for (var i = 0; i < sources.Count; i++)
            text.Append(CultureInfo.InvariantCulture, $"\n[{i + 1}] Title: {sources[i].Title}\n{sources[i].Text}\n");
        return text.ToString();
    }

    internal static string Rule(PickRule rule) => rule == PickRule.TopRarest ? "top-rarest" : "rarest";

    private async Task<List<(PoolParagraph Paragraph, double Score)>> SearchAsync(string query, IReadOnlyList<string>? among, int keep, CancellationToken ct)
    {
        if (among is { Count: 0 })
            return [];
        var options = new SearchOptions { Mode = SearchMode.Hybrid, TopK = Math.Max(Asked, keep), MaxPerSource = 1 };
        if (among is not null)
        {
            var filter = new KnowledgeFilter();
            filter.AnyOf["source"] = among;
            options = options with { Filter = filter };
        }
        var chunks = await store.SearchAsync(query, options, ct);
        return [.. chunks.Take(keep).Select(c => (pool[Retrieval.Source(c)], (double)c.Score))];
    }

    private static TraceStep Step(DemoState s, string job, JsonObject data)
    {
        var step = new TraceStep(job, [], data);
        data["job"] = job;
        s.Trace.Add(step);
        return step;
    }

    private static void Add(DemoState s, TraceStep step, string job, List<(PoolParagraph Paragraph, double Score)> found)
    {
        var rows = new JsonArray();
        for (var i = 0; i < found.Count; i++)
        {
            var (paragraph, score) = found[i];
            s.Found.Add(new Found(paragraph, job, score));
            var start = paragraph.Text.Length <= Shown ? paragraph.Text : paragraph.Text[..Shown] + "…";
            var supporting = s.Supporting.Contains(paragraph.Source);
            step.Lines.Add($"  {(supporting ? "*" : " ")}{i + 1,2}. {score.ToString("0.0000", CultureInfo.InvariantCulture)}  {paragraph.Title}: {start}");
            rows.Add(new JsonObject { ["rank"] = i + 1, ["score"] = Math.Round(score, 5), ["source"] = paragraph.Source, ["title"] = paragraph.Title, ["supporting"] = supporting });
        }
        if (found.Count == 0)
            step.Lines.Add("  nothing found");
        step.Data["found"] = rows;
    }

    private static JsonObject Describe(DemoState s, Candidate c) => new()
    {
        ["name"] = c.Name,
        ["kind"] = c.Kind,
        ["carriers"] = c.Carriers,
        ["not_found"] = c.NotFound,
        ["from"] = s.Found[c.From].Paragraph.Source,
        ["in_question"] = c.InQuestion,
    };
}
