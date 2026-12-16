using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents.Routing;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary>
/// A request that sets a reasoning effort is routed only to a model that accepts the setting.
/// </summary>
[TestFixture]
public class ReasoningEffortRoutingTests
{
    [Test]
    public void InferFrom_WithReasoningEffort_RequiresReasoningEffort()
    {
        var requirements = TaskRequirements.InferFrom(Request(ReasoningEffort.Low));

        requirements.RequiredCapabilities.HasFlag(ModelCapability.ReasoningEffort).ShouldBeTrue();
    }

    [Test]
    public void InferFrom_WithoutReasoningEffort_DoesNotRequireIt()
    {
        var requirements = TaskRequirements.InferFrom(Request(effort: null));

        requirements.RequiredCapabilities.ShouldBe(ModelCapability.TextGeneration);
    }

    [Test]
    public void Router_WithEffort_PicksTheModelThatAcceptsIt_OverACheaperOne()
    {
        var router = new CapabilityModelRouter(RoutingStrategy.CheapestFit)
            .AddModel(Profile("cheap-no-effort", ModelCapability.TextGeneration, cost: 0.001m))
            .AddModel(Profile("takes-effort", ModelCapability.TextGeneration | ModelCapability.ReasoningEffort, cost: 0.01m));

        router.ResolveContextWindow(Request(ReasoningEffort.High)).ModelName.ShouldBe("takes-effort");
        router.ResolveContextWindow(Request(effort: null)).ModelName.ShouldBe("cheap-no-effort");
    }

    [Test]
    public void Router_WithEffort_AndNoModelThatAcceptsIt_FailsNamingTheCapability()
    {
        var router = new CapabilityModelRouter(RoutingStrategy.CheapestFit)
            .AddModel(Profile("no-effort", ModelCapability.TextGeneration, cost: 0.001m));

        var ex = Should.Throw<InvalidOperationException>(() => router.Select(Request(ReasoningEffort.Medium)));

        ex.Message.ShouldContain(nameof(ModelCapability.ReasoningEffort));
    }

    [TestCase("claude-haiku-4-5", false)]
    [TestCase("claude-haiku-5-5", true)]
    [TestCase("claude-opus-5-5", true)]
    [TestCase("gpt-4.1", false)]
    [TestCase("gpt-4o-mini", false)]
    [TestCase("o3", true)]
    [TestCase("gpt-6.2-astra", true)]
    [TestCase("gemini-2.5-pro", false)]
    [TestCase("gemini-4-hydrogen", true)]
    [TestCase("llama-3.3-70b", false)]
    public void Catalog_SetsReasoningEffort_OnlyWhereTheProviderAcceptsIt(string name, bool accepts)
    {
        var template = ModelCatalog.TryGet(name).ShouldNotBeNull();

        template.Capabilities.HasFlag(ModelCapability.ReasoningEffort).ShouldBe(accepts);
    }

    private static AgentRequest Request(ReasoningEffort? effort) =>
        new() { Messages = [AgentMessage.User("hi")], ReasoningEffort = effort };

    private static ModelProfile Profile(string name, ModelCapability capabilities, decimal cost) =>
        new() { Name = name, Model = new FakeModel(), Capabilities = capabilities, CostPer1KTokens = cost };

    private sealed class FakeModel : IAgentModel
    {
        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }
}
