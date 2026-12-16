using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Tools;
using Ananke.Orchestration.Agents.Middleware;
using Ananke.Orchestration.Routing;
using Ananke.Orchestration.Tests.Fakes;
using Ananke.Orchestration.Tools;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Ananke.Orchestration.Tests.Routing;

[TestFixture]
public class AgentRouterTests
{
    // ── Whitespace normalisation ──────────────────────────────────────────────

    [Test]
    public async Task RouteAsync_WhitespacePaddedResponse_NormalisedAndMatched()
    {
        // Model returns "  JobA\n" — should be trimmed and matched case-insensitively.
        var model = SimulatedModel.Fixed("  JobA\n");
        var router = BuildRouter(model, "JobA", "JobB");

        var result = await router.RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobA");
    }

    [Test]
    public async Task RouteAsync_CaseInsensitiveResponse_Matched()
    {
        var model = SimulatedModel.Fixed("joba");
        var router = BuildRouter(model, "JobA", "JobB");

        var result = await router.RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobA");
    }

    // ── Retry on hallucination ────────────────────────────────────────────────

    [Test]
    public async Task RouteAsync_HallucinatedFirstThenValid_RetriesAndSucceeds()
    {
        // First call returns a hallucination; second call returns a valid option.
        var model = SimulatedModel.Sequence(
            new AgentResponse { Text = "Summarize" },   // hallucination
            new AgentResponse { Text = "JobB" });        // valid on retry

        var router = BuildRouter(model, maxRoutingRetries: 2, "JobA", "JobB");

        var result = await router.RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobB");
    }

    [Test]
    public async Task RouteAsync_AlwaysHallucinated_ThrowsAgentRoutingException()
    {
        // All calls return a hallucinated value — exhaust MaxRoutingRetries + 1 attempts.
        var model = SimulatedModel.Fixed("DoSomethingElse");
        var router = BuildRouter(model, maxRoutingRetries: 2, "JobA", "JobB");

        var ex = await Should.ThrowAsync<AgentRoutingException>(
            () => router.RouteAsync("state", CancellationToken.None));

        ex.UnexpectedValue.ShouldBe("DoSomethingElse");
        ex.AvailableOptions.ShouldContain("JobA");
        ex.AvailableOptions.ShouldContain("JobB");
    }

    // ── AgentRoutingException message ─────────────────────────────────────────

    [Test]
    public async Task AgentRoutingException_Message_IncludesValueAndOptions()
    {
        var model = SimulatedModel.Fixed("Hallucination");
        var router = BuildRouter(model, maxRoutingRetries: 0, "Alpha", "Beta");

        var ex = await Should.ThrowAsync<AgentRoutingException>(
            () => router.RouteAsync("state", CancellationToken.None));

        ex.Message.ShouldContain("Hallucination");
        ex.Message.ShouldContain("Alpha");
        ex.Message.ShouldContain("Beta");
    }

    // ── MaxRoutingRetries = 0: no retries ─────────────────────────────────────

    [Test]
    public async Task RouteAsync_MaxRetriesZero_ThrowsImmediately()
    {
        var model = SimulatedModel.Fixed("invalid");
        var router = BuildRouter(model, maxRoutingRetries: 0, "JobA", "JobB");

        await Should.ThrowAsync<AgentRoutingException>(
            () => router.RouteAsync("state", CancellationToken.None));

        // Only 1 total call (no retries)
        model.CallCount.ShouldBe(1);
    }

    [Test]
    public async Task RouteAsync_MaxRetriesTwo_MakesUpToThreeCalls()
    {
        var model = SimulatedModel.Fixed("invalid");
        var router = BuildRouter(model, maxRoutingRetries: 2, "JobA", "JobB");

        await Should.ThrowAsync<AgentRoutingException>(
            () => router.RouteAsync("state", CancellationToken.None));

        // 1 initial + 2 retries = 3 total calls
        model.CallCount.ShouldBe(3);
    }

    // ── Tool calls ────────────────────────────────────────────────────────────

    [Test]
    public async Task RouteAsync_AToolThatThrows_IsAnsweredToTheModelAndTheRouteItNamesIsReturned()
    {
        var kit = new ToolKit("k").AddTool("lookup", "lookup", ToolResult () => throw new InvalidOperationException("boom"));
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "lookup", "{}"),
            ScriptedAgentModel.Say("JobB"));

        var result = await BuildToolRouter(model, kit).RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobB");
        model.Requests.Count.ShouldBe(2);
        model.Requests[1].Messages.Single(m => m.ToolCallId == "c1").Content
            .ShouldNotBeNull().ShouldContain("Tool 'lookup' failed: boom");
    }

    [Test]
    public async Task RouteAsync_ACallToAToolTheKitDoesNotHave_IsReportedToTheKitsObserverOnce()
    {
        var observer = new RecordingObserver();
        var kit = new ToolKit("k").AddTool("lookup", "lookup", () => ToolResult.Ok("found"))
            .WithHallucinationObserver(observer);
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "no_such_tool", "{}"),
            ScriptedAgentModel.Say("JobA"));

        var result = await BuildToolRouter(model, kit).RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobA");
        model.Requests.Count.ShouldBe(2);
        var reported = observer.Events.ShouldHaveSingleItem();
        reported.RequestedToolName.ShouldBe("no_such_tool");
        reported.RequestedKitName.ShouldBe("k");
        model.Requests[1].Messages.Single(m => m.ToolCallId == "c1").Content
            .ShouldBe("Unknown tool 'no_such_tool': this tool is not registered. Do not call it again.");
    }

    [Test]
    public async Task RouteAsync_ACallToAToolTheKitDoesNotHave_IsNotDispatchedAgain()
    {
        var observer = new RecordingObserver();
        var kit = new ToolKit("k").AddTool("lookup", "lookup", () => ToolResult.Ok("found"))
            .WithHallucinationObserver(observer);
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "no_such_tool", "{}"),
            ScriptedAgentModel.Call("c2", "no_such_tool", "{}"),
            ScriptedAgentModel.Say("JobA"));

        var result = await BuildToolRouter(model, kit).RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobA");
        observer.Events.ShouldHaveSingleItem();
        model.Requests[1].Tools.ShouldBeNull();
        model.Requests.SelectMany(r => r.Messages).ShouldNotContain(m => m.ToolCallId == "c2");
    }

    [Test]
    public async Task RouteAsync_AToolThatIsCancelled_LeavesAsOperationCanceledException()
    {
        var kit = new ToolKit("k").AddTool("lookup", "lookup", ToolResult () => throw new OperationCanceledException());
        var model = new ScriptedAgentModel(ScriptedAgentModel.Call("c1", "lookup", "{}"));

        await Should.ThrowAsync<OperationCanceledException>(
            () => BuildToolRouter(model, kit).RouteAsync("state", CancellationToken.None));
    }

    [Test]
    public async Task RouteAsync_AToolThatTripsAGuardrail_LeavesAsGuardrailException()
    {
        var kit = new ToolKit("k").AddTool("lookup", "lookup",
            ToolResult () => throw new GuardrailException("rule", new AgentResponse { Text = "blocked" }));
        var model = new ScriptedAgentModel(ScriptedAgentModel.Call("c1", "lookup", "{}"));

        var ex = await Should.ThrowAsync<GuardrailException>(
            () => BuildToolRouter(model, kit).RouteAsync("state", CancellationToken.None));

        ex.RuleName.ShouldBe("rule");
    }

    [Test]
    public async Task RouteAsync_AToolReturnsAFatalResult_NoFurtherToolRoundAndTheChoiceIsAskedWithoutTools()
    {
        var calls = 0;
        var kit = new ToolKit("k").AddTool("lookup", "lookup", () =>
        {
            calls++;
            return ToolResult.Fatal("gone");
        });
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "lookup", "{}"),
            ScriptedAgentModel.Say("JobB"));

        var result = await BuildToolRouter(model, kit).RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobB");
        calls.ShouldBe(1);
        model.Requests.Count.ShouldBe(2);
        model.Requests[0].Tools.ShouldNotBeNull().ShouldNotBeEmpty();
        model.Requests[^1].Tools.ShouldBeNull();
        model.Requests[^1].Messages[^1].Content.ShouldNotBeNull().ShouldContain("JobA, JobB");
    }

    [Test]
    public async Task RouteAsync_AModelThatKeepsCallingToolsPastTheRoundLimit_IsAskedWithoutToolsAndItsAnswerIsMatched()
    {
        var calls = 0;
        var kit = new ToolKit("k").AddTool("lookup", "lookup", () =>
        {
            calls++;
            return ToolResult.Ok("found");
        });
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "lookup", "{}"),
            ScriptedAgentModel.Call("c2", "lookup", "{}"),
            ScriptedAgentModel.Call("c3", "lookup", "{}"),
            ScriptedAgentModel.Call("c4", "lookup", "{}"),
            ScriptedAgentModel.Say("JobA"));

        var router = new AgentRouter<string>.Builder(model)
            .WithPrompt(s => s)
            .WithOptions("JobA", "JobB")
            .WithTools(kit)
            .WithMaxToolRounds(1)
            .WithMaxRoutingRetries(2)
            .Build();

        var result = await router.RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobA");
        calls.ShouldBe(1);
        model.Requests.Count.ShouldBe(5);
        model.Requests.Skip(2).ShouldAllBe(r => r.Tools == null);
        // The call made at the limit is answered, not left open, before the choice is asked for.
        // The requests share one message list, so the order within it is what was sent.
        var sent = model.Requests[2].Messages;
        var stub = sent.Single(m => m.ToolCallId == "c2");
        stub.Content.ShouldNotBeNull().ShouldContain("Not executed");
        var ask = sent.First(m => m.Content?.Contains("tool-call limit", StringComparison.Ordinal) == true
            && m.ToolCallId is null);
        sent.ToList().IndexOf(stub).ShouldBeLessThan(sent.ToList().IndexOf(ask));
    }

    // ── Logging ──

    [Test]
    public async Task RouteAsync_AToolThatThrows_IsLoggedThroughTheRoutersLogger()
    {
        var kit = new ToolKit("k").AddTool("lookup", "lookup",
            (Func<ToolResult>)(() => throw new InvalidOperationException("backend down")));
        var model = new ScriptedAgentModel(
            ScriptedAgentModel.Call("c1", "lookup", "{}"),
            ScriptedAgentModel.Say("JobA"));
        var logger = new CollectingLogger();
        var router = new AgentRouter<string>.Builder(model)
            .WithPrompt(s => s)
            .WithOptions("JobA", "JobB")
            .WithTools(kit)
            .WithLogger(new SingleLoggerFactory(logger))
            .Build();

        var result = await router.RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobA");
        var entry = logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Message.ShouldContain("lookup");
        entry.Exception.ShouldBeOfType<InvalidOperationException>();
    }

    // ── Turns sent on a retry ─────────────────────────────────────────────────

    [Test]
    public async Task RouteAsync_InvalidChoices_EachRetrySendsTheModelsReplyBeforeTheRetryMessage()
    {
        var model = new SnapshotModel(
            new AgentResponse { Text = "Summarize" },
            new AgentResponse(),
            new AgentResponse { Text = "JobB" });
        var router = new AgentRouter<string>.Builder(model)
            .WithPrompt(s => s)
            .WithOptions("JobA", "JobB")
            .WithMaxRoutingRetries(2)
            .Build();

        var result = await router.RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobB");
        model.Sent.Count.ShouldBe(3);
        ShouldEndWithReplyThenRetry(model.Sent[1], "Summarize", "Summarize");
        ShouldEndWithReplyThenRetry(model.Sent[2], AgentRouter<string>.EmptyReplyPlaceholder, "");
    }

    [Test]
    public async Task RouteAsync_InvalidChoiceAfterTheAskWithoutTools_TheRetrySendsTheModelsReplyBeforeTheRetryMessage()
    {
        var kit = new ToolKit("k").AddTool("lookup", "lookup", () => ToolResult.Ok("found"));
        var model = new SnapshotModel(
            ScriptedAgentModel.Call("c1", "lookup", "{}"),
            ScriptedAgentModel.Call("c2", "lookup", "{}"),
            ScriptedAgentModel.Say("Summarize"),
            ScriptedAgentModel.Say("JobA"));
        var router = new AgentRouter<string>.Builder(model)
            .WithPrompt(s => s)
            .WithOptions("JobA", "JobB")
            .WithTools(kit)
            .WithMaxToolRounds(1)
            .WithMaxRoutingRetries(2)
            .Build();

        var result = await router.RouteAsync("state", CancellationToken.None);

        result.ShouldBe("JobA");
        model.Sent.Count.ShouldBe(4);
        model.Sent[2][^1].Content.ShouldNotBeNull().ShouldContain("tool-call limit");
        ShouldEndWithReplyThenRetry(model.Sent[3], "Summarize", "Summarize");
    }

    private static void ShouldEndWithReplyThenRetry(IReadOnlyList<AgentMessage> sent, string reply, string choice)
    {
        sent[^2].Role.ShouldBe(AgentRole.Assistant);
        sent[^2].Content.ShouldBe(reply);
        sent[^1].Role.ShouldBe(AgentRole.User);
        sent[^1].Content.ShouldNotBeNull().ShouldContain($"'{choice}' is not a valid option");
        for (var i = 1; i < sent.Count; i++)
            (sent[i - 1].Role == AgentRole.User && sent[i].Role == AgentRole.User)
                .ShouldBeFalse($"messages {i - 1} and {i} are both user messages");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static AgentRouter<string> BuildToolRouter(IAgentModel model, ToolKit kit) =>
        new AgentRouter<string>.Builder(model)
            .WithPrompt(s => s)
            .WithOptions("JobA", "JobB")
            .WithTools(kit)
            .Build();

    private static AgentRouter<string> BuildRouter(
        SimulatedModel model,
        params string[] options) =>
        BuildRouter(model, maxRoutingRetries: 2, options);

    private static AgentRouter<string> BuildRouter(
        SimulatedModel model,
        int maxRoutingRetries,
        params string[] options) =>
        new AgentRouter<string>.Builder(model)
            .WithPrompt(s => s)
            .WithOptions(options)
            .WithMaxRoutingRetries(maxRoutingRetries)
            .Build();

    // ── Test double ───────────────────────────────────────────────────────────

    private sealed class SimulatedModel : IAgentModel
    {
        private readonly Queue<AgentResponse> _responses;
        private int _callCount;

        private SimulatedModel(IEnumerable<AgentResponse> responses) =>
            _responses = new Queue<AgentResponse>(responses);

        public static SimulatedModel Fixed(string text) =>
            new([new AgentResponse { Text = text }]);

        public static SimulatedModel Sequence(params AgentResponse[] responses) =>
            new(responses);

        public int CallCount => _callCount;

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _callCount);
            return Task.FromResult(_responses.Count > 1 ? _responses.Dequeue() : _responses.Peek());
        }
    }

    // Records a copy of the messages each request sent: the router adds to one list between calls.
    private sealed class SnapshotModel(params AgentResponse[] responses) : IAgentModel
    {
        private int _next;
        public List<IReadOnlyList<AgentMessage>> Sent { get; } = [];

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            Sent.Add([.. request.Messages]);
            return Task.FromResult(responses[Math.Min(_next++, responses.Length - 1)]);
        }
    }

    private sealed class CollectingLogger : ILogger
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }

    private sealed class SingleLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public void AddProvider(ILoggerProvider provider) { }
        public ILogger CreateLogger(string categoryName) => logger;
        public void Dispose() { }
    }

    private sealed class RecordingObserver : IHallucinationObserver
    {
        public List<HallucinatedToolCallEvent> Events { get; } = [];

        public ValueTask ReportAsync(HallucinatedToolCallEvent @event, CancellationToken ct = default)
        {
            Events.Add(@event);
            return ValueTask.CompletedTask;
        }
    }
}
