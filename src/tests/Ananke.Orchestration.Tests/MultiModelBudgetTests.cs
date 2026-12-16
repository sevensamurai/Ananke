using Ananke.Orchestration.Workflows;
using Ananke.Orchestration.Budget;
using System.Runtime.CompilerServices;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Context;
using Ananke.Orchestration.Agents.Middleware;
using Ananke.Orchestration.Agents.Routing;
using Ananke.Orchestration.Jobs;
using Ananke.Orchestration.Usage;
using Shouldly;

namespace Ananke.Orchestration.Tests;

[TestFixture]
public class MultiModelBudgetTests
{
    // ── ModelCostRates ──────────────────────────────────────────

    [Test]
    public void ModelCostRates_Zero_HasZeroCost()
    {
        var rates = ModelCostRates.Zero;
        var usage = new TokenUsage { InputTokens = 1000, OutputTokens = 500 };
        rates.EstimateCost(usage).ShouldBe(0m);
    }

    [Test]
    public void ModelCostRates_Uniform_SetsEqualRates()
    {
        var rates = ModelCostRates.Uniform(0.10m);
        rates.CostPer1KInputTokens.ShouldBe(0.10m);
        rates.CostPer1KOutputTokens.ShouldBe(0.10m);
    }

    [Test]
    public void ModelCostRates_EstimateCost_SplitRates()
    {
        var rates = new ModelCostRates(0.01m, 0.03m);
        var usage = new TokenUsage { InputTokens = 1000, OutputTokens = 500 };
        // (1000/1000 * 0.01) + (500/1000 * 0.03) = 0.01 + 0.015 = 0.025
        rates.EstimateCost(usage).ShouldBe(0.025m);
    }

    // ── ModelProfile.GetCostRates() ─────────────────────────────

    [Test]
    public void ModelProfile_GetCostRates_SplitRates()
    {
        var profile = new ModelProfile
        {
            Name = Models.OpenAI.Gpt55,
            Model = new FakeModel(),
            CostPer1KInputTokens = 0.002m,
            CostPer1KOutputTokens = 0.008m
        };

        var rates = profile.GetCostRates();
        rates.CostPer1KInputTokens.ShouldBe(0.002m);
        rates.CostPer1KOutputTokens.ShouldBe(0.008m);
    }

    [Test]
    public void ModelProfile_GetCostRates_FallsBackToBlended()
    {
        var profile = new ModelProfile
        {
            Name = Models.OpenAI.Gpt54Mini,
            Model = new FakeModel(),
            CostPer1KTokens = 0.15m
        };

        var rates = profile.GetCostRates();
        rates.CostPer1KInputTokens.ShouldBe(0.15m);
        rates.CostPer1KOutputTokens.ShouldBe(0.15m);
    }

    [Test]
    public void ModelProfile_GetCostRates_BlendedWithCacheRates_KeepsTheCacheRates()
    {
        var profile = new ModelProfile
        {
            Name = Models.Anthropic.Haiku55,
            Model = new FakeModel(),
            CostPer1KTokens = 0.15m,
            CostPer1KCachedInputTokens = 0.015m,
            CostPer1KCacheWriteTokens = 0.1875m
        };

        var rates = profile.GetCostRates();
        rates.CostPer1KInputTokens.ShouldBe(0.15m);
        rates.CostPer1KOutputTokens.ShouldBe(0.15m);
        rates.CostPer1KCachedInputTokens.ShouldBe(0.015m);
        rates.CostPer1KCacheWriteTokens.ShouldBe(0.1875m);
    }

    [Test]
    public void ModelProfile_GetCostRates_LocalModel_ReturnsZero()
    {
        var profile = new ModelProfile
        {
            Name = "llama3.2:3b",
            Model = new FakeModel()
            // All costs default to 0
        };

        var rates = profile.GetCostRates();
        rates.ShouldBe(ModelCostRates.Zero);
    }

    // ── Multi-model budget enforcement ──────────────────────────

    [Test]
    public async Task WithBudget_MultiModel_UsesPerModelCostRates()
    {
        // Expensive model: $0.01/1K input, $0.03/1K output
        var expensiveModel = new CostAwareModel(inputTokens: 1000, outputTokens: 500);
        // Cheap model: $0.001/1K input, $0.003/1K output
        var cheapModel = new CostAwareModel(inputTokens: 1000, outputTokens: 500);

        var router = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "expensive",
                Model = expensiveModel,
                Capabilities = ModelCapability.TextGeneration | ModelCapability.Reasoning | ModelCapability.StructuredOutput,
                IntelligenceTier = 4,
                CostPer1KTokens = 0.03m,
                CostPer1KInputTokens = 0.01m,
                CostPer1KOutputTokens = 0.03m
            })
            .AddModel(new ModelProfile
            {
                Name = "cheap",
                Model = cheapModel,
                Capabilities = ModelCapability.TextGeneration | ModelCapability.StructuredOutput,
                IntelligenceTier = 1,
                CostPer1KTokens = 0.003m,
                CostPer1KInputTokens = 0.001m,
                CostPer1KOutputTokens = 0.003m
            });

        // Both jobs use the same router — routing decides which model to use
        var job1 = AgentJobFactory.Create<MultiState, MultiResponse>("job1", router)
            .WithPrompt(_ => "simple task") // routes to cheap model
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        var job2 = AgentJobFactory.Create<MultiState, MultiResponse>("job2", router)
            .WithPrompt(_ => "simple task") // routes to cheap model
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        // Budget that cheap model stays within but expensive would exceed
        // Cheap per-call: (1000/1000 * 0.001) + (500/1000 * 0.003) = 0.001 + 0.0015 = 0.0025
        // Two cheap calls: 0.005
        var exec = await new Workflow<MultiState>("multi-model")
            .Job("job1", job1)
            .Job("job2", job2)
            .Chain("job1", "job2", Workflow.End)
            .WithBudget(maxCost: 0.01m)
            .RunAsync(new MultiState());

        exec.Status.ShouldBe(ExecutionStatus.Completed);
        exec.EstimatedCost.ShouldBe(0.005m);
        exec.CumulativeUsage.InputTokens.ShouldBe(2000);
    }

    [Test]
    public async Task WithBudget_MultiModel_ExceedsBudget_WithExpensiveModel()
    {
        var expensiveModel = new CostAwareModel(inputTokens: 1000, outputTokens: 500);
        var cheapModel = new CostAwareModel(inputTokens: 1000, outputTokens: 500);

        // Each model gets its own router with its profile
        var cheapRouter = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "cheap",
                Model = cheapModel,
                Capabilities = ModelCapability.TextGeneration | ModelCapability.StructuredOutput,
                IntelligenceTier = 1,
                CostPer1KTokens = 0.003m,
                CostPer1KInputTokens = 0.001m,
                CostPer1KOutputTokens = 0.003m
            });

        var expensiveRouter = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "expensive",
                Model = expensiveModel,
                Capabilities = ModelCapability.TextGeneration | ModelCapability.StructuredOutput,
                IntelligenceTier = 4,
                CostPer1KTokens = 2.0m,
                CostPer1KInputTokens = 1.0m,
                CostPer1KOutputTokens = 3.0m
            });

        var job1 = AgentJobFactory.Create<MultiState, MultiResponse>("job1", cheapRouter)
            .WithPrompt(_ => "simple")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        var job2 = AgentJobFactory.Create<MultiState, MultiResponse>("job2", expensiveRouter)
            .WithPrompt(_ => "complex")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        // Cheap call: (1000/1000 * 0.001) + (500/1000 * 0.003) = 0.0025
        // Expensive call: (1000/1000 * 1.0) + (500/1000 * 3.0) = 2.5
        // Budget: 1.0 → exceeds after expensive job
        var exec = await new Workflow<MultiState>("multi-model-exceed")
            .Job("job1", job1)
            .Job("job2", job2)
            .Chain("job1", "job2", Workflow.End)
            .WithBudget(maxCost: 1.0m)
            .RunAsync(new MultiState());

        exec.Status.ShouldBe(ExecutionStatus.BudgetExceeded);
        exec.EstimatedCost.ShouldBeGreaterThan(1.0m);
    }

    // ── Local (zero-cost) model budget ──────────────────────────

    [Test]
    public async Task WithBudget_LocalModel_ZeroCost_NeverExceedsBudget()
    {
        var localModel = new CostAwareModel(inputTokens: 10000, outputTokens: 5000);

        var router = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "llama3.2:3b",
                Model = localModel,
                Capabilities = ModelCapability.TextGeneration | ModelCapability.StructuredOutput,
                IntelligenceTier = 1,
                // All costs default to 0 — local Ollama model
                MaxContextTokens = 128_000,
                SpeedTier = 5
            });

        var job = AgentJobFactory.Create<MultiState, MultiResponse>("local", router)
            .WithPrompt(_ => "test")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        var exec = await new Workflow<MultiState>("local-budget")
            .Job("local", job)
            .Then("local", Workflow.End)
            .WithBudget(maxCost: 0.001m) // tiny budget
            .RunAsync(new MultiState());

        // Local model is free — should complete despite tiny budget
        exec.Status.ShouldBe(ExecutionStatus.Completed);
        exec.EstimatedCost.ShouldBe(0m);
        exec.CumulativeUsage.InputTokens.ShouldBe(10000);
    }

    // ── Mixed cloud + local model ───────────────────────────────

    [Test]
    public async Task WithBudget_MixedCloudAndLocal_OnlyCloudCountsTowardBudget()
    {
        var cloudModel = new CostAwareModel(inputTokens: 1000, outputTokens: 500);
        var localModel = new CostAwareModel(inputTokens: 5000, outputTokens: 3000);

        var localRouter = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "llama3.2:3b",
                Model = localModel,
                Capabilities = ModelCapability.TextGeneration | ModelCapability.StructuredOutput,
                IntelligenceTier = 1
                // zero cost
            });

        var cloudRouter = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = Models.OpenAI.Gpt54Mini,
                Model = cloudModel,
                Capabilities = ModelCapability.TextGeneration | ModelCapability.StructuredOutput,
                IntelligenceTier = 3,
                CostPer1KTokens = 0.40m,
                CostPer1KInputTokens = 0.0004m,
                CostPer1KOutputTokens = 0.0016m
            });

        var localJob = AgentJobFactory.Create<MultiState, MultiResponse>("local-task", localRouter)
            .WithPrompt(_ => "simple")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        var cloudJob = AgentJobFactory.Create<MultiState, MultiResponse>("cloud-task", cloudRouter)
            .WithPrompt(_ => "complex reasoning task")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        var exec = await new Workflow<MultiState>("mixed-models")
            .Job("local-task", localJob)
            .Job("cloud-task", cloudJob)
            .Chain("local-task", "cloud-task", Workflow.End)
            .WithBudget(maxCost: 1.0m)
            .RunAsync(new MultiState());

        exec.Status.ShouldBe(ExecutionStatus.Completed);
        // Only cloud call contributes to cost
        // Cloud: (1000/1000 * 0.0004) + (500/1000 * 0.0016) = 0.0004 + 0.0008 = 0.0012
        exec.EstimatedCost.ShouldBeGreaterThan(0m);
        // All tokens are tracked regardless of cost
        exec.CumulativeUsage.InputTokens.ShouldBe(6000); // 5000 + 1000
    }

    [Test]
    public async Task WithBudget_RouterCalledOutsideAnAgentJob_KeepsOtherJobsAtFlatRates()
    {
        // A summarizer, keyword extractor or approval gate calls the router directly: the router
        // reports the call's cost, and no agent job reports its tokens.
        var router = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "routed",
                Model = new CostAwareModel(inputTokens: 1000, outputTokens: 500),
                Capabilities = ModelCapability.TextGeneration,
                CostPer1KInputTokens = 0.001m,
                CostPer1KOutputTokens = 0.003m
            }).ToAgentModel();

        var plainJob = AgentJobFactory.Create<MultiState, MultiResponse>("plain",
                new CostAwareModel(inputTokens: 1000, outputTokens: 500))
            .WithPrompt(_ => "test")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        var exec = await new Workflow<MultiState>("router-outside-job")
            .Job("plain", plainJob)
            .Job("direct", async (s, ct) =>
            {
                var response = await router.GenerateAsync(
                    new AgentRequest { Messages = [AgentMessage.User("summarize")] }, ct);
                return s with { Text = response.Text ?? "" };
            })
            .Chain("plain", "direct", Workflow.End)
            .WithBudget(maxCost: 1.0m, costPer1KInputTokens: 0.01m, costPer1KOutputTokens: 0.03m)
            .RunAsync(new MultiState());

        exec.Status.ShouldBe(ExecutionStatus.Completed);
        // Plain job at flat rates: 0.01 + 0.015 = 0.025. Direct call at its rates: 0.001 + 0.0015 = 0.0025.
        exec.EstimatedCost.ShouldBe(0.0275m);
    }

    [Test]
    public async Task WithBudget_JobOnRouterWithFlatRates_PricesTheCallOnce()
    {
        var router = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "routed",
                Model = new CostAwareModel(inputTokens: 1000, outputTokens: 500),
                Capabilities = ModelCapability.TextGeneration | ModelCapability.StructuredOutput,
                CostPer1KInputTokens = 0.001m,
                CostPer1KOutputTokens = 0.003m
            });

        var job = AgentJobFactory.Create<MultiState, MultiResponse>("routed", router)
            .WithPrompt(_ => "test")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        var exec = await new Workflow<MultiState>("router-flat-rates")
            .Job("routed", job)
            .Then("routed", Workflow.End)
            .WithBudget(maxCost: 1.0m, costPer1KInputTokens: 0.01m, costPer1KOutputTokens: 0.03m)
            .RunAsync(new MultiState());

        exec.Status.ShouldBe(ExecutionStatus.Completed);
        // At the router's rates only: 0.001 + 0.0015. Flat rates on top would add 0.025.
        exec.EstimatedCost.ShouldBe(0.0025m);
        exec.CumulativeUsage.InputTokens.ShouldBe(1000);
    }

    [Test]
    public async Task GenerateStreamAsync_ARouterBufferingANonStreamingModel_ReportsTheRoutersCostOnce()
    {
        var request = new AgentRequest { Messages = [AgentMessage.User("test")] };
        var router = PricedRouter(new CostAwareModel(inputTokens: 1000, outputTokens: 500));

        var generated = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(generated))
            await router.GenerateAsync(request);

        var streamed = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(streamed))
            await DrainAsync((IStreamingAgentModel)router, request);

        // 1000 input at 0.001 per 1K plus 500 output at 0.003 per 1K.
        (await generated.ReadAsync()).AccumulatedCost.ShouldBe(0.0025m);
        (await streamed.ReadAsync()).ShouldBe(await generated.ReadAsync());
    }

    [Test]
    public async Task GenerateStreamAsync_ARouterBufferingAReplyWithNoUsage_ReportsNothing()
    {
        var recorder = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(recorder))
            await DrainAsync((IStreamingAgentModel)PricedRouter(new FakeModel()),
                new AgentRequest { Messages = [AgentMessage.User("test")] });

        (await recorder.ReadAsync()).ShouldBe(UsageSnapshot.Empty);
    }

    [Test]
    public async Task GenerateStreamAsync_ARouterWithNoCostResolverBuffering_ReportsNothing()
    {
        var routed = (IStreamingAgentModel)new ModelRouter()
            .Otherwise(new CostAwareModel(inputTokens: 1000, outputTokens: 500))
            .ToAgentModel();

        var recorder = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(recorder))
            await DrainAsync(routed, new AgentRequest { Messages = [AgentMessage.User("test")] });

        (await recorder.ReadAsync()).ShouldBe(UsageSnapshot.Empty);
    }

    [Test]
    public async Task ARouterOverAnotherPricedRouter_ReportsOneCostPerCall()
    {
        var request = new AgentRequest { Messages = [AgentMessage.User("test")] };
        // The outer router's rates are ten times the inner one's: a second report would add 0.025.
        var nested = (IStreamingAgentModel)PricedRouter(PricedRouter(new CostAwareModel(1000, 500)), costScale: 10m);
        var nestedStreaming = (IStreamingAgentModel)PricedRouter(PricedRouter(new StreamingCostAwareModel(1000, 500)), costScale: 10m);

        var generated = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(generated))
            await nested.GenerateAsync(request);

        var streamed = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(streamed))
            await DrainAsync(nestedStreaming, request);

        var buffered = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(buffered))
            await DrainAsync(nested, request);

        // At the inner router's rates: 1000 input at 0.001 per 1K plus 500 output at 0.003 per 1K.
        (await generated.ReadAsync()).AccumulatedCost.ShouldBe(0.0025m);
        (await streamed.ReadAsync()).AccumulatedCost.ShouldBe(0.0025m);
        (await buffered.ReadAsync()).AccumulatedCost.ShouldBe(0.0025m);
    }

    [Test]
    public async Task ARouterOverAnotherRouterWithNoRates_ReportsItsOwnCost()
    {
        var inner = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "unpriced",
                Model = new CostAwareModel(1000, 500),
                Capabilities = ModelCapability.TextGeneration
            }).ToAgentModel();

        var recorder = new InMemoryUsageRecorder();
        using (UsageRecording.BeginScope(recorder))
            await PricedRouter(inner).GenerateAsync(new AgentRequest { Messages = [AgentMessage.User("test")] });

        (await recorder.ReadAsync()).AccumulatedCost.ShouldBe(0.0025m);
    }

    // ── WithBudget(maxCost) overload validation ─────────────────

    [Test]
    public void WithBudget_MaxCostOnly_ZeroThrows()
    {
        var workflow = new Workflow<MultiState>("test");
        Should.Throw<ArgumentOutOfRangeException>(() => workflow.WithBudget(maxCost: 0));
    }

    // ── Backward compat: flat-rate WithBudget still works ───────

    [Test]
    public async Task WithBudget_FlatRate_StillWorks()
    {
        var model = new CostAwareModel(inputTokens: 1000, outputTokens: 500);

        var job = AgentJobFactory.Create<MultiState, MultiResponse>("job", model)
            .WithPrompt(_ => "test")
            .MapResult((s, r) => s with { Text = r.Answer ?? "" })
            .Build();

        // Uses flat-rate BudgetConfig (no router, no model profiles)
        var exec = await new Workflow<MultiState>("flat-rate")
            .Job("job", job)
            .Then("job", Workflow.End)
            .WithBudget(maxCost: 0.02m, costPer1KInputTokens: 0.01m, costPer1KOutputTokens: 0.03m)
            .RunAsync(new MultiState());

        // Cost: (1000/1000 * 0.01) + (500/1000 * 0.03) = 0.01 + 0.015 = 0.025 > 0.02
        exec.Status.ShouldBe(ExecutionStatus.BudgetExceeded);
        exec.EstimatedCost.ShouldBe(0.025m);
    }

    // ── CapabilityModelRouter implements IModelCostResolver ─────

    [Test]
    public void CapabilityModelRouter_ImplementsIModelCostResolver()
    {
        var router = new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "test",
                Model = new FakeModel(),
                Capabilities = ModelCapability.TextGeneration,
                CostPer1KInputTokens = 0.01m,
                CostPer1KOutputTokens = 0.03m
            });

        var costResolver = router as IModelCostResolver;
        costResolver.ShouldNotBeNull();

        var request = new AgentRequest
        {
            Messages = [AgentMessage.User("test")]
        };

        var rates = costResolver!.ResolveCostRates(request);
        rates.CostPer1KInputTokens.ShouldBe(0.01m);
        rates.CostPer1KOutputTokens.ShouldBe(0.03m);
    }

    // ── Helpers ──────────────────────────────────────────────────

    private record MultiState
    {
        public string Text { get; init; } = "";
    }

    private record MultiResponse
    {
        public string? Answer { get; init; }
    }

    private static IAgentModel PricedRouter(IAgentModel model, decimal costScale = 1m) =>
        new CapabilityModelRouter()
            .AddModel(new ModelProfile
            {
                Name = "routed",
                Model = model,
                Capabilities = ModelCapability.TextGeneration,
                CostPer1KInputTokens = 0.001m * costScale,
                CostPer1KOutputTokens = 0.003m * costScale
            }).ToAgentModel();

    private static async Task DrainAsync(IStreamingAgentModel model, AgentRequest request)
    {
        await foreach (var _ in model.GenerateStreamAsync(request))
        {
        }
    }

    private sealed class FakeModel : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentResponse { Text = """{"Answer":"ok"}""" });
    }

    private sealed class StreamingCostAwareModel(int inputTokens, int outputTokens) : IStreamingAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            new CostAwareModel(inputTokens, outputTokens).GenerateAsync(request, ct);

        public async IAsyncEnumerable<AgentStreamChunk> GenerateStreamAsync(
            AgentRequest request, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var response = await GenerateAsync(request, ct);
            yield return new AgentStreamChunk { TextDelta = response.Text };
            yield return new AgentStreamChunk { CompletedResponse = response };
        }
    }

    private sealed class CostAwareModel(int inputTokens, int outputTokens) : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            Task.FromResult(new AgentResponse
            {
                Text = """{"Answer":"result"}""",
                Usage = new TokenUsage
                {
                    InputTokens = inputTokens,
                    OutputTokens = outputTokens
                }
            });
    }
}
