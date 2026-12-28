using System.Text.Json.Nodes;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Anthropic;
using Ananke.Orchestration.OpenAI;

namespace Ananke.Benchmarks.Knowledge;

/// <summary>
/// The model a run asks in one role, read from the environment under the role's prefix: <c>&lt;prefix&gt;_PROVIDER</c>
/// (<see cref="OpenRouter"/>, the default; <see cref="Anthropic"/>; or <see cref="OpenAICompatible"/>, with its
/// endpoint in <c>&lt;prefix&gt;_ENDPOINT</c>), <c>&lt;prefix&gt;_MODEL</c>, <c>&lt;prefix&gt;_REASONING_EFFORT</c> (OpenRouter
/// only). Each provider has its own key: <see cref="OpenRouterKey"/>, <see cref="AnthropicKey"/>, or
/// <c>&lt;prefix&gt;_API_KEY</c> for an OpenAI-compatible endpoint. A key is read when the model is made, never printed
/// or saved.
/// </summary>
internal sealed record ModelRole(string Prefix, string Provider, string Model, Uri? Endpoint, string? Effort)
{
    /// <summary>The answering role's prefix: unset, OpenRouter and <see cref="DefaultModel"/>, as every run before roles.</summary>
    public const string Answering = "KNOWLEDGE";

    /// <summary>The agent role's prefix; unset, as the answering role unset.</summary>
    public const string Agent = "KNOWLEDGE_AGENT";

    public const string OpenRouter = "openrouter";

    public const string Anthropic = "anthropic";

    public const string OpenAICompatible = "openai";

    public const string OpenRouterKey = "OPENROUTER_API_KEY";

    public const string AnthropicKey = "ANTHROPIC_API_KEY";

    public const string DefaultModel = "openai/gpt-6-luna";

    /// <summary>The variable that holds this role's key.</summary>
    public string KeyVariable => Provider switch
    {
        OpenRouter => OpenRouterKey,
        Anthropic => AnthropicKey,
        _ => $"{Prefix}_API_KEY",
    };

    /// <summary>The role under <paramref name="prefix"/>, from the process's environment.</summary>
    public static ModelRole Read(string prefix) => Read(prefix, Environment.GetEnvironmentVariable);

    /// <summary>The role under <paramref name="prefix"/>, from <paramref name="environment"/>.</summary>
    public static ModelRole Read(string prefix, Func<string, string?> environment)
    {
        string? Get(string name) => environment($"{prefix}_{name}") is { Length: > 0 } value ? value.Trim() : null;
        var provider = (Get("PROVIDER") ?? OpenRouter).ToLowerInvariant();
        if (provider is not (OpenRouter or Anthropic or OpenAICompatible))
            throw new ArgumentException($"{prefix}_PROVIDER is {OpenRouter}, {Anthropic} or {OpenAICompatible}, not '{provider}'");
        var model = Get("MODEL") ?? (provider == OpenRouter ? DefaultModel : throw new ArgumentException($"{prefix}_MODEL names the {provider} model; it has no default"));
        Uri? endpoint = null;
        if (provider == OpenAICompatible)
        {
            var named = Get("ENDPOINT") ?? throw new ArgumentException($"{prefix}_ENDPOINT names the endpoint of an {OpenAICompatible} provider");
            endpoint = Uri.TryCreate(named, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https"
                ? uri : throw new ArgumentException($"{prefix}_ENDPOINT is not an http or https address");
        }
        var effort = Get("REASONING_EFFORT");
        if (effort is not null && provider != OpenRouter)
            throw new ArgumentException($"{prefix}_REASONING_EFFORT is sent to OpenRouter only, not to {provider}");
        return new ModelRole(prefix, provider, model, endpoint, effort);
    }

    /// <summary>
    /// This role's model, spending from <paramref name="limit"/>, two minutes and one attempt a call. No temperature,
    /// output limit or provider preference is sent: the model's own defaults, and OpenRouter's own routing.
    /// </summary>
    public IAgentModel Create(SpendingLimit limit) => Create(limit, Environment.GetEnvironmentVariable);

    /// <summary>As above, <paramref name="timeout"/> a call in place of two minutes.</summary>
    public IAgentModel Create(SpendingLimit limit, TimeSpan timeout) => Create(limit, Environment.GetEnvironmentVariable, timeout);

    /// <summary>As above, the key read from <paramref name="environment"/>.</summary>
    public IAgentModel Create(SpendingLimit limit, Func<string, string?> environment, TimeSpan? timeout = null)
    {
        var key = environment(KeyVariable)?.Trim();
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException($"{Prefix}'s model is called through {Provider} with the key in {KeyVariable}, which is not set");
#pragma warning disable ANNKEEXP003
        IAgentModel model = Provider switch
        {
            OpenRouter => OpenAIChatAgentModel.Create(key, Model, new Uri("https://openrouter.ai/api/v1")).WithRequestFields(OpenRouterFields(Effort)),
            // Streamed: the SDK refuses an unstreamed call whose output limit could take longer than ten minutes.
            Anthropic => new StreamedAgentModel(AnthropicAgentModel.Create(key, Model)),
            _ => OpenAIChatAgentModel.Create(key, Model, Endpoint),
        };
#pragma warning restore ANNKEEXP003
        return new ListPriced(model).WithSpendingLimit(limit).WithCallTimeout(timeout ?? TimeSpan.FromMinutes(2), attempts: 1);
    }

    /// <summary>Gives a call whose provider reports no cost its cost at the list rates (<see cref="Qa.ListCost"/>), so the
    /// spending limit counts a long prompt at its own rate.</summary>
    internal sealed class ListPriced(IAgentModel inner) : IAgentModel
    {
        public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            var response = await inner.GenerateAsync(request, ct);
            return response.Usage is { Cost: null } usage ? response with { Usage = usage with { Cost = Qa.ListCost(usage) } } : response;
        }
    }

    // OpenRouter reports each call's cost when asked to.
    private static Dictionary<string, JsonNode> OpenRouterFields(string? effort)
    {
        var fields = new Dictionary<string, JsonNode> { ["usage"] = new JsonObject { ["include"] = true } };
        if (effort is not null)
            fields["reasoning"] = new JsonObject { ["effort"] = effort };
        return fields;
    }

    /// <summary>The endpoint as a run's results name it: its scheme, host, port and path, never a user name, password or
    /// query, which can carry a key.</summary>
    public string? EndpointShown => Endpoint?.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);

    /// <summary>The role as a run's results name it: provider, model, endpoint and effort, never the key.</summary>
    public JsonObject Describe() => new()
    {
        ["provider"] = Provider,
        ["model"] = Model,
        ["endpoint"] = EndpointShown,
        ["reasoning_effort"] = Effort,
    };
}
