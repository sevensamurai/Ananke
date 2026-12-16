using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;
using System.Text.Json;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Context;
using Ananke.Orchestration.Tests.Fakes;
using Ananke.Orchestration.Tools;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary>
/// A structured job's reply survives the two shapes a provider that is only <em>asked</em> for a
/// schema tends to add — a code fence, or a sentence of preamble — and gets exactly one repair
/// round when the reply is not recoverable that way either. A job told to take its answer from its
/// own text is not asked for the schema at all.
/// </summary>
[TestFixture]
public class StructuredReplyFormattingTests
{
    private sealed record Turn(string Input, string? Output = null);
    private sealed record Answer(string Value);

    /// <summary>An answer whose schema alone is ~5,000 estimated tokens, from its property's description.</summary>
    private sealed record LongAnswer([property: Description(D20000)] string Value);

    private const string D50 = "dddddddddddddddddddddddddddddddddddddddddddddddddd";
    private const string D1000 = D50 + D50 + D50 + D50 + D50 + D50 + D50 + D50 + D50 + D50
        + D50 + D50 + D50 + D50 + D50 + D50 + D50 + D50 + D50 + D50;
    private const string D5000 = D1000 + D1000 + D1000 + D1000 + D1000;
    private const string D20000 = D5000 + D5000 + D5000 + D5000;

    [Test]
    public async Task AgentJob_FencedJsonReply_Parses()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("```json\n{\"Value\":\"blue\"}\n```"));

        var result = await Job(model).ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("blue");
    }

    [Test]
    public async Task AgentJob_JsonAfterPreamble_Parses()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("Sure, here you go: {\"Value\":\"blue\"} — hope that helps!"));

        var result = await Job(model).ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("blue");
    }

    [Test]
    public async Task AgentJob_InvalidJsonThenValid_RepairsOnce()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("not json at all"),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var result = await Job(model).ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("blue");
        model.Requests.Count.ShouldBe(2);
        model.Requests[^1].Messages.ShouldContain(m =>
            m.Role == AgentRole.User && m.Content!.Contains("was not valid JSON"));
    }

    [Test]
    public async Task AgentJob_InvalidJsonTwice_Throws()
    {
        var model = new ScriptedAgentModel(ScriptedAgentModel.Say("not json at all")); // repeats

        await Should.ThrowAsync<JsonException>(() => Job(model).ExecuteAsync(new Turn("colour?")));

        model.Requests.Count.ShouldBe(2); // the original attempt and the one repair round
    }

    [Test]
    public async Task AgentJob_InvalidJsonThenValid_TheRepairIsCompactedLikeTheFirstAttempt()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("not json at all"),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var result = await AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextStrategy(new KeepLast(2))
            .MapResult((s, a) => s with { Output = a.Value })
            .Build()
            .ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("blue");

        // The bad reply and the repair prompt — not the whole history the strategy would withhold.
        var repair = model.Requests[^1].Messages;
        repair.Count.ShouldBe(2);
        repair[^1].Content!.ShouldContain("was not valid JSON");
    }

    [Test]
    public async Task AgentJob_InvalidJsonThenValid_TheContextLimitBindsOnTheRepair()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("not json at all " + string.Join(' ', Enumerable.Range(0, 800).Select(i => $"w{i}"))),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(500)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn("colour?")));

        model.Requests.Count.ShouldBe(1, "the repair would have sent past the limit");
    }

    // Under PreCompaction the coercion, repair and no-tools calls are held to the limit on the raw
    // history, as the tool loop's calls are: ~10,000 estimated tokens here, against a limit of 7,000
    // that what the strategy sends is far under.

    [Test]
    public async Task AgentJob_PreCompaction_CoercionCallOverTheLimitOnTheRawHistory_Throws()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say(Words(8_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", "Looks", () => ToolResult.Ok("blue")))
            .WithContextLimit(7_000, ContextLimitMode.PreCompaction)
            .WithContextStrategy(new SendsOnlyAShortNote())
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn("colour?")));

        ex.Message.ShouldContain("exceeds the configured limit");
        model.Requests.Count.ShouldBe(1, "the coercion call is refused before it is sent");
    }

    [Test]
    public async Task AgentJob_PreCompaction_RepairRoundOverTheLimitOnTheRawHistory_Throws()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("not json " + Words(8_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(7_000, ContextLimitMode.PreCompaction)
            .WithContextStrategy(new SendsOnlyAShortNote())
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn("colour?")));

        ex.Message.ShouldContain("exceeds the configured limit");
        model.Requests.Count.ShouldBe(1, "the repair round is refused before it is sent");
    }

    [Test]
    public async Task AgentJob_PreCompaction_NoToolsCallOverTheLimitOnTheRawHistory_ThrowsWithoutCompacting()
    {
        var model = new ScriptedAgentModel(ScriptedAgentModel.Say("""{"Value":"blue"}"""));
        var strategy = new SendsOnlyAShortNote();

        var job = AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(7_000, ContextLimitMode.PreCompaction)
            .WithContextStrategy(strategy)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => job.ExecuteAsync(new Turn(new string('q', 40_000))));

        ex.Message.ShouldContain("before the model call");
        model.Requests.ShouldBeEmpty();
        strategy.Calls.ShouldBe(0);
    }

    [Test]
    public async Task AgentJob_PostCompaction_NoToolsCallOverTheLimitOnTheRawHistory_SendsWhatTheStrategyBringsUnder()
    {
        var model = new ScriptedAgentModel(ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var result = await AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(7_000)
            .WithContextStrategy(new SendsOnlyAShortNote())
            .MapResult((s, a) => s with { Output = a.Value })
            .Build()
            .ExecuteAsync(new Turn(new string('q', 40_000)));

        result.Output.ShouldBe("blue");
        model.Requests.Single().Messages.Single().Content.ShouldBe("short");
    }

    [Test]
    public async Task AgentJob_CoercionCall_IsMeasuredWithoutTheToolsItDoesNotOffer()
    {
        // ~5,000 estimated tokens of tool schema, sent with every call of the tool loop; the
        // coercion call offers no tools, and its ~3,000 tokens of history fit the limit alone.
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say(Words(2_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var result = await AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", new string('d', 20_000), () => ToolResult.Ok("blue")))
            .WithContextLimit(7_000)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build()
            .ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("blue");
        model.Requests.Count.ShouldBe(2);
        model.Requests[^1].Tools.ShouldBeNull();
    }

    [Test]
    public async Task AgentJob_CoercionCall_IsCompactedWithoutReservingRoomForTools()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("thinking"),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));
        var strategy = new RecordsBudgets();

        await AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", new string('d', 20_000), () => ToolResult.Ok("blue")))
            .WithContextLimit(7_000)
            .WithContextStrategy(strategy)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build()
            .ExecuteAsync(new Turn("colour?"));

        strategy.Budgets.Count.ShouldBe(2);
        strategy.Budgets[0].ReservedTokens.ShouldBeGreaterThan(5_000);
        strategy.Budgets[^1].ReservedTokens.ShouldBe(SchemaTokens(model.Requests[^1]), "room for the schema only");
    }

    // The schema a structured call carries is part of what it sends: ~5,000 estimated tokens of it
    // here, beside ~2,700 of history that fit the limit of 7,000 alone.

    [Test]
    public async Task AgentJob_PreCompaction_CoercionCallWhoseHistoryFitsButNotWithTheSchema_Throws()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say(Words(2_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", "Looks", () => ToolResult.Ok("blue")))
            .WithContextLimit(7_000, ContextLimitMode.PreCompaction)
            .WithContextStrategy(new SendsOnlyAShortNote())
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn("colour?")));

        ex.Message.ShouldContain("exceeds the configured limit");
        model.Requests.Count.ShouldBe(1, "the coercion call is refused before it is sent");
    }

    [Test]
    public async Task AgentJob_PostCompaction_CoercionCallWhoseHistoryFitsButNotWithTheSchema_SendsWhatTheStrategyBringsUnder()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say(Words(2_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));
        var strategy = new RecordsBudgets(keepLast: 1);

        var result = await AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", "Looks", () => ToolResult.Ok("blue")))
            .WithContextLimit(7_000)
            .WithContextStrategy(strategy)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build()
            .ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("blue");
        model.Requests.Count.ShouldBe(2);
        strategy.Budgets[^1].ReservedTokens.ShouldBe(SchemaTokens(model.Requests[^1]), "the strategy leaves room for the schema");
    }

    [Test]
    public async Task AgentJob_PostCompaction_CoercionCallWhoseHistoryFitsButNotWithTheSchema_Throws()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say(Words(2_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", "Looks", () => ToolResult.Ok("blue")))
            .WithContextLimit(7_000)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn("colour?")));

        ex.Message.ShouldContain("exceeds the configured limit");
        model.Requests.Count.ShouldBe(1, "the coercion call is refused before it is sent");
    }

    [Test]
    public async Task AgentJob_PreCompaction_RepairRoundWhoseHistoryFitsButNotWithTheSchema_Throws()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("not json " + Words(2_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(7_000, ContextLimitMode.PreCompaction)
            .WithContextStrategy(new SendsOnlyAShortNote())
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn("colour?")));

        ex.Message.ShouldContain("exceeds the configured limit");
        model.Requests.Count.ShouldBe(1, "the repair round is refused before it is sent");
    }

    [Test]
    public async Task AgentJob_PostCompaction_RepairRoundWhoseHistoryFitsButNotWithTheSchema_Throws()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Say("not json " + Words(2_000)),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(7_000)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn("colour?")));

        ex.Message.ShouldContain("exceeds the configured limit");
        model.Requests.Count.ShouldBe(1, "the repair round is refused before it is sent");
    }

    [Test]
    public async Task AgentJob_PreCompaction_NoToolsCallWhoseHistoryFitsButNotWithTheSchema_ThrowsWithoutCompacting()
    {
        var model = new ScriptedAgentModel(ScriptedAgentModel.Say("""{"Value":"blue"}"""));
        var strategy = new SendsOnlyAShortNote();

        var job = AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(7_000, ContextLimitMode.PreCompaction)
            .WithContextStrategy(strategy)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn(Words(2_000))));

        ex.Message.ShouldContain("before the model call");
        model.Requests.ShouldBeEmpty();
        strategy.Calls.ShouldBe(0);
    }

    [Test]
    public async Task AgentJob_PostCompaction_NoToolsCallWhoseHistoryFitsButNotWithTheSchema_Throws()
    {
        var model = new ScriptedAgentModel(ScriptedAgentModel.Say("""{"Value":"blue"}"""));

        var job = AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithContextLimit(7_000)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => job.ExecuteAsync(new Turn(Words(2_000))));

        ex.Message.ShouldContain("before the model call");
        model.Requests.ShouldBeEmpty();
    }

    [Test]
    public async Task AgentJob_CoercionCallWhosePrunedHistoryFitsWithTheSchema_SkipsTheStrategy()
    {
        // ~5,000 tokens of schema and a pruned history of ~100 under a limit of 6,000: pruning alone
        // brings the coercion call under, so the strategy is not run for it.
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "look", "{}"),
            ScriptedAgentModel.Say("done"),
            ScriptedAgentModel.Say("""{"Value":"blue"}"""));
        var strategy = new RecordsBudgets();

        var result = await AgentJobFactory.Create<Turn, LongAnswer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", "Looks", () => ToolResult.Ok(new string('x', 40_000))))
            .WithToolOutputPolicy(new ToolOutputPolicy
            {
                MaxResultChars = 1_000_000,
                PrunedResultChars = 100,
                KeepRecentResults = 0
            })
            .WithContextLimit(6_000)
            .WithContextStrategy(strategy)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build()
            .ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("blue");
        model.Requests.Count.ShouldBe(3);
        strategy.Budgets.Count.ShouldBe(1, "only the first call, with no tool output to prune, runs the strategy");
    }

    [Test]
    public async Task AgentJob_WithAnswerFromText_TakesTheTurnsLastText_AndMakesNoSecondCall()
    {
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "look", "{}"),
            ScriptedAgentModel.Say("I chose blue."));

        var result = await AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .WithTools(new ToolKit("k").AddTool("look", "Looks", () => ToolResult.Ok("blue")))
            .WithAnswerFromText(text => new Answer(text))
            .MapResult((s, a) => s with { Output = a.Value })
            .Build()
            .ExecuteAsync(new Turn("colour?"));

        result.Output.ShouldBe("I chose blue.");
        model.Requests.Count.ShouldBe(2);
        model.Requests.ShouldAllBe(r => r.ResponseFormat == null);
    }

    /// <summary>A sliding window of the last <paramref name="count"/> messages.</summary>
    private sealed class KeepLast(int count) : IContextStrategy
    {
        public Task<ContextProjection> ApplyAsync(
            IReadOnlyList<AgentMessage> messages,
            string? systemPrompt,
            ContextBudget budget,
            CancellationToken ct = default) =>
            Task.FromResult(new ContextProjection
            {
                Messages = [.. messages.TakeLast(count)],
                ShadowedCount = Math.Max(0, messages.Count - count),
                Reason = ContextShadowReason.Dropped,
                AppliedBudget = budget.Resolve(int.MaxValue)
            });
    }

    /// <summary>
    /// Keeps the budget of each call, and sends what it was given, or only the last
    /// <paramref name="keepLast"/> messages when set.
    /// </summary>
    private sealed class RecordsBudgets(int? keepLast = null) : IContextStrategy
    {
        public List<ContextBudget> Budgets { get; } = [];

        public Task<ContextProjection> ApplyAsync(
            IReadOnlyList<AgentMessage> messages, string? systemPrompt, ContextBudget budget, CancellationToken ct = default)
        {
            Budgets.Add(budget);
            return Task.FromResult(keepLast is { } count
                ? new ContextProjection
                {
                    Messages = [.. messages.TakeLast(count)],
                    ShadowedCount = Math.Max(0, messages.Count - count),
                    Reason = ContextShadowReason.Dropped,
                    AppliedBudget = budget.Resolve(int.MaxValue)
                }
                : ContextProjection.Unchanged(messages, budget.Resolve(int.MaxValue)));
        }
    }

    /// <summary>Sends the model one short user message in place of whatever it was given.</summary>
    private sealed class SendsOnlyAShortNote : IContextStrategy
    {
        public int Calls { get; private set; }

        public Task<ContextProjection> ApplyAsync(
            IReadOnlyList<AgentMessage> messages, string? systemPrompt, ContextBudget budget, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(new ContextProjection
            {
                Messages = [AgentMessage.User("short")],
                ShadowedCount = messages.Count,
                Reason = ContextShadowReason.Dropped,
                AppliedBudget = budget.Resolve(int.MaxValue)
            });
        }
    }

    /// <summary>What the response format <paramref name="request"/> carries costs on its own.</summary>
    private static int SchemaTokens(AgentRequest request) =>
        RequestTokenEstimator.Estimate(new AgentRequest { Messages = [], ResponseFormat = request.ResponseFormat });

    /// <summary>A reply of <paramref name="count"/> distinct words, about six characters each, so it reads as no repeated output.</summary>
    private static string Words(int count) => string.Join(' ', Enumerable.Range(0, count).Select(i => $"w{i}"));

    private static AgentJob<Turn, Answer> Job(ScriptedAgentModel model) =>
        AgentJobFactory.Create<Turn, Answer>("s", model)
            .WithPrompt(s => s.Input)
            .MapResult((s, a) => s with { Output = a.Value })
            .Build();
}
