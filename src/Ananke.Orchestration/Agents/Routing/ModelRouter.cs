using System.Runtime.CompilerServices;
using Ananke.Abstractions.Agents;

using Ananke.Orchestration.Agents.Context;
using Ananke.Orchestration.Usage;

namespace Ananke.Orchestration.Agents.Routing;

public sealed class ModelRouter : IModelRouter
{
    private readonly List<ModelRoute> _routes = [];
    private IAgentModel? _fallback;

    public ModelRouter When(Func<AgentRequest, bool> predicate, IAgentModel model)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(model);
        _routes.Add(new(predicate, model));
        return this;
    }

    public ModelRouter Otherwise(IAgentModel fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        _fallback = fallback;
        return this;
    }

    public IAgentModel Select(AgentRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        foreach (var route in _routes)
        {
            if (route.Predicate(request))
                return route.Model;
        }

        return _fallback
            ?? throw new InvalidOperationException(
                "No model route matched the request and no fallback is configured. Call Otherwise() to set a default model.");
    }

    public IAgentModel ToAgentModel() => new RoutedAgentModel(this);

    private sealed record ModelRoute(Func<AgentRequest, bool> Predicate, IAgentModel Model);
}

public sealed class RoutedAgentModel : IStreamingAgentModel, IModelContextResolver
{
    private readonly IModelRouter _router;
    private readonly IModelCostResolver? _costResolver;
    private readonly IModelContextResolver? _contextResolver;

    public RoutedAgentModel(IModelRouter router)
    {
        ArgumentNullException.ThrowIfNull(router);
        _router = router;
        _costResolver = router as IModelCostResolver;
        _contextResolver = router as IModelContextResolver;
    }

    /// <summary>
    /// <c>true</c> when the underlying router implements <see cref="IModelCostResolver"/>
    /// and can supply per-call cost rates. Used by build-time budget validation.
    /// </summary>
    internal bool HasCostResolver => _costResolver is not null;

    public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
    {
        await ObserveContextIfAvailableAsync(request, ct).ConfigureAwait(false);
        var response = await _router.Select(request).GenerateAsync(request, ct).ConfigureAwait(false);
        await ReportCostIfAvailableAsync(request, response, ct).ConfigureAwait(false);
        return response;
    }

    public IAsyncEnumerable<AgentStreamChunk> GenerateStreamAsync(AgentRequest request, CancellationToken ct = default)
    {
        var model = _router.Select(request);
        return model is IStreamingAgentModel streaming
            ? WrapStreamForCost(streaming, request, ct)
            : BufferAsync(model, request, ct);
    }

    private async IAsyncEnumerable<AgentStreamChunk> WrapStreamForCost(
        IStreamingAgentModel model,
        AgentRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await ObserveContextIfAvailableAsync(request, ct).ConfigureAwait(false);

        await foreach (var chunk in model.GenerateStreamAsync(request, ct).ConfigureAwait(false))
        {
            if (chunk.CompletedResponse is not null)
                await ReportCostIfAvailableAsync(request, chunk.CompletedResponse, ct).ConfigureAwait(false);
            yield return chunk;
        }
    }

    private async IAsyncEnumerable<AgentStreamChunk> BufferAsync(
        IAgentModel model,
        AgentRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await ObserveContextIfAvailableAsync(request, ct).ConfigureAwait(false);

        var response = await model.GenerateAsync(request, ct).ConfigureAwait(false);
        await ReportCostIfAvailableAsync(request, response, ct).ConfigureAwait(false);
        if (response.Text is not null)
            yield return new AgentStreamChunk { TextDelta = response.Text };
        yield return new AgentStreamChunk { CompletedResponse = response };
    }

    /// <inheritdoc />
    /// <remarks>
    /// Forwarded from the wrapped router so a caller holding only the <see cref="IAgentModel"/> —
    /// an agent engine, typically — can still learn the window of the model that will be selected.
    /// Without this the real window would be reachable only by whoever built the router.
    /// </remarks>
    public ModelContextWindow ResolveContextWindow(AgentRequest request) =>
        _contextResolver?.ResolveContextWindow(request) ?? ModelContextWindow.Unknown;

    /// <summary>
    /// Reports what this call is about to send, measured against the selected model's real window.
    /// </summary>
    /// <remarks>
    /// The observer check comes first so a run without one never pays for either the estimate or
    /// the extra profile selection — the same shape as <see cref="ReportCostIfAvailableAsync"/>.
    /// Reported <em>before</em> the call: whether the prompt fitted is not answerable afterwards.
    /// </remarks>
    private ValueTask ObserveContextIfAvailableAsync(AgentRequest request, CancellationToken ct)
    {
        if (ContextObserving.Current is null)
            return ValueTask.CompletedTask;

        var window = _contextResolver?.ResolveContextWindow(request) ?? ModelContextWindow.Unknown;

        return ContextObserving.ReportAsync(new ContextObservation
        {
            ModelName = window.ModelName,
            PromptTokens = RequestTokenEstimator.Estimate(request),
            ContextTokens = window.ContextTokens
        }, ct);
    }

    private Task ReportCostIfAvailableAsync(
        AgentRequest request, AgentResponse response, CancellationToken ct)
    {
        // The recorder check stays here rather than being left to ReportCostAsync so a run
        // without one does not pay for ResolveCostRates. A response already charged came from a
        // cost-resolving router nested in this one, which reported the call's cost.
        if (_costResolver is null || response.Usage is null || UsageRecording.Current is null
            || UsageRecording.IsChargedByRouter(response))
            return Task.CompletedTask;

        var rates = _costResolver.ResolveCostRates(request);
        return UsageRecording.ReportCostAsync(rates.EstimateCost(response.Usage), response, ct);
    }
}

public static class AgentRequestExtensions
{
    public static bool HasTools(this AgentRequest request) =>
        request.Tools is { Count: > 0 };

    public static int ToolCount(this AgentRequest request) =>
        request.Tools?.Count ?? 0;

    public static int MessageCount(this AgentRequest request) =>
        request.Messages.Count;

    public static bool HasStructuredOutput(this AgentRequest request) =>
        request.ResponseFormat is not null;

    public static int EstimatedContentLength(this AgentRequest request) =>
        (request.SystemPrompt?.Length ?? 0) +
        request.Messages.Sum(m => m.Content?.Length ?? 0);

    public static bool HasSystemPrompt(this AgentRequest request) =>
        !string.IsNullOrEmpty(request.SystemPrompt);

    /// <summary>
    /// Tags the request with explicit <see cref="ModelCapability"/> requirements.
    /// These are merged with structurally inferred capabilities by
    /// <see cref="TaskRequirements.InferFrom"/>.
    /// </summary>
    public static AgentRequest WithRequiredCapabilities(this AgentRequest request, ModelCapability capabilities)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request with { Metadata = WithMeta(request.Metadata, "required_capabilities", capabilities.ToString()) };
    }

    /// <summary>
    /// Tags the request with a minimum intelligence tier (1–5) for capability-based routing.
    /// </summary>
    public static AgentRequest WithMinIntelligence(this AgentRequest request, int tier)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(tier, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tier, 5);
        return request with { Metadata = WithMeta(request.Metadata, "min_intelligence", tier.ToString()) };
    }

    /// <summary>
    /// Tags the request with a minimum context window requirement for capability-based routing.
    /// </summary>
    public static AgentRequest WithMinContextTokens(this AgentRequest request, int tokens)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(tokens, 1);
        return request with { Metadata = WithMeta(request.Metadata, "min_context_tokens", tokens.ToString()) };
    }

    private static IReadOnlyDictionary<string, string> WithMeta(
        IReadOnlyDictionary<string, string>? existing, string key, string value)
    {
        var dict = existing is not null
            ? new Dictionary<string, string>(existing)
            : [];
        dict[key] = value;
        return dict;
    }
}
