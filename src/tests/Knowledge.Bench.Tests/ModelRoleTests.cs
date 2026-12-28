using Ananke.Benchmarks.Knowledge;
using Ananke.Orchestration.Agents;
using Shouldly;

namespace Knowledge.Bench.Tests;

public class ModelRoleTests
{
    private static Func<string, string?> Environment(params (string Name, string Value)[] set)
    {
        var values = set.ToDictionary(s => s.Name, s => s.Value, StringComparer.Ordinal);
        return name => values.GetValueOrDefault(name);
    }

    private static SpendingLimit Limit() => Qa.Limit(1m);

    [Test]
    public void Read_NothingSet_IsTodaysOpenRouterModel()
    {
        foreach (var prefix in new[] { ModelRole.Answering, ModelRole.Agent })
        {
            var role = ModelRole.Read(prefix, Environment());

            role.Provider.ShouldBe(ModelRole.OpenRouter);
            role.Model.ShouldBe("openai/gpt-6-luna");
            role.Endpoint.ShouldBeNull();
            role.Effort.ShouldBeNull();
            role.KeyVariable.ShouldBe("OPENROUTER_API_KEY");
        }
    }

    [Test]
    public void Read_KnowledgeModelSet_NamesTheAnsweringModelAsBefore()
    {
        var env = Environment(("KNOWLEDGE_MODEL", "openai/gpt-6-sol"), ("KNOWLEDGE_REASONING_EFFORT", "low"));

        var answering = ModelRole.Read(ModelRole.Answering, env);

        answering.Model.ShouldBe("openai/gpt-6-sol");
        answering.Effort.ShouldBe("low");
        ModelRole.Read(ModelRole.Agent, env).Model.ShouldBe("openai/gpt-6-luna");
    }

    [Test]
    public void Read_TwoRolesOnDifferentProviders_EachHasItsOwnModelAndKey()
    {
        var env = Environment(
            ("KNOWLEDGE_AGENT_PROVIDER", "anthropic"), ("KNOWLEDGE_AGENT_MODEL", "claude-haiku-5-5"),
            ("OPENROUTER_API_KEY", "or-key"), ("ANTHROPIC_API_KEY", "an-key"));

        var answering = ModelRole.Read(ModelRole.Answering, env);
        var agent = ModelRole.Read(ModelRole.Agent, env);

        answering.Provider.ShouldBe(ModelRole.OpenRouter);
        answering.KeyVariable.ShouldBe("OPENROUTER_API_KEY");
        agent.Provider.ShouldBe(ModelRole.Anthropic);
        agent.Model.ShouldBe("claude-haiku-5-5");
        agent.KeyVariable.ShouldBe("ANTHROPIC_API_KEY");
        answering.Create(Limit(), env).ShouldNotBeNull();
        agent.Create(Limit(), env).ShouldNotBeNull();
    }

    [Test]
    public void Read_OpenAICompatibleEndpoint_TakesItsEndpointAndItsOwnKey()
    {
        var env = Environment(
            ("KNOWLEDGE_AGENT_PROVIDER", "openai"), ("KNOWLEDGE_AGENT_MODEL", "qwen3:8b"),
            ("KNOWLEDGE_AGENT_ENDPOINT", "http://localhost:11434/v1"), ("KNOWLEDGE_AGENT_API_KEY", "local"));

        var agent = ModelRole.Read(ModelRole.Agent, env);

        agent.Endpoint.ShouldBe(new Uri("http://localhost:11434/v1"));
        agent.KeyVariable.ShouldBe("KNOWLEDGE_AGENT_API_KEY");
        agent.Create(Limit(), env).ShouldNotBeNull();
        agent.Describe().ToJsonString().ShouldNotContain("local\"");
    }

    [Test]
    public void Describe_EndpointWithCredentialsOrQuery_NamesOnlyItsServerAndPath()
    {
        var env = Environment(
            ("KNOWLEDGE_AGENT_PROVIDER", "openai"), ("KNOWLEDGE_AGENT_MODEL", "qwen3:8b"),
            ("KNOWLEDGE_AGENT_ENDPOINT", "https://user:pass-secret@proxy.example:8443/v1?api-key=query-secret"));

        var shown = ModelRole.Read(ModelRole.Agent, env).Describe().ToJsonString();

        shown.ShouldContain("https://proxy.example:8443/v1");
        shown.ShouldNotContain("pass-secret");
        shown.ShouldNotContain("query-secret");
    }

    [Test]
    public void Create_KeyNotSet_FailsNamingTheVariableAndNoKey()
    {
        var env = Environment(("KNOWLEDGE_AGENT_PROVIDER", "anthropic"), ("KNOWLEDGE_AGENT_MODEL", "claude-haiku-5-5"), ("OPENROUTER_API_KEY", "or-secret"));

        var error = Should.Throw<InvalidOperationException>(() => ModelRole.Read(ModelRole.Agent, env).Create(Limit(), env));

        error.Message.ShouldContain("ANTHROPIC_API_KEY");
        error.Message.ShouldNotContain("or-secret");
    }

    [TestCase("KNOWLEDGE_AGENT_PROVIDER", "bedrock")]
    [TestCase("KNOWLEDGE_AGENT_PROVIDER", "anthropic")]
    [TestCase("KNOWLEDGE_AGENT_PROVIDER", "openai")]
    public void Read_ProviderUnknownOrIncomplete_Throws(string name, string value) =>
        Should.Throw<ArgumentException>(() => ModelRole.Read(ModelRole.Agent, Environment((name, value))));

    [Test]
    public void Read_EffortForAnthropic_Throws() =>
        Should.Throw<ArgumentException>(() => ModelRole.Read(ModelRole.Agent, Environment(
            ("KNOWLEDGE_AGENT_PROVIDER", "anthropic"), ("KNOWLEDGE_AGENT_MODEL", "claude-haiku-5-5"), ("KNOWLEDGE_AGENT_REASONING_EFFORT", "low"))));
}
