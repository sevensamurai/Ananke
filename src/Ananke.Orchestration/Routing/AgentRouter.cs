using Ananke.Orchestration.Workflows;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Tools;

using Ananke.Orchestration.Usage;

namespace Ananke.Orchestration.Routing;

/// <summary>
/// An <see cref="IRouter{TState}"/> that delegates routing decisions to an LLM agent.
/// The model receives a description of the current state and the available route options,
/// then returns the name of the next job to execute.
/// Optionally supports tool-calling so the agent can gather information before deciding.
/// </summary>
/// <remarks>
/// Use <see cref="Workflow.DecideWithAgent{TState}"/> to obtain a <see cref="Builder"/>:
/// <code>
/// .Then("analyze", Workflow.DecideWithAgent&lt;MyState&gt;(model)
///     .WithPrompt(s =&gt; $"Current: {s.Summary}")
///     .WithOptions("validate", "enrich", Workflow.End)
///     .Build())
/// </code>
/// </remarks>
public sealed class AgentRouter<TState> : IRouter<TState>
{
    private readonly IAgentModel _model;
    private readonly Func<TState, string> _promptBuilder;
    private readonly IReadOnlyList<string> _options;
    private readonly string? _systemPrompt;
    private readonly IReadOnlyList<AgentTool>? _tools;
    private readonly ToolKit? _toolKit;
    private readonly int _maxToolRounds;
    private readonly int _maxRoutingRetries;

    // A router has no agent name of its own; this is the agent id an unknown tool call is reported under.
    private const string RouterAgentId = "agent-router";

    internal AgentRouter(
        IAgentModel model,
        Func<TState, string> promptBuilder,
        IReadOnlyList<string> options,
        string? systemPrompt,
        ToolKit? toolKit,
        int maxToolRounds,
        int maxRoutingRetries)
    {
        _model = model;
        _promptBuilder = promptBuilder;
        _options = options;
        _systemPrompt = systemPrompt;
        _tools = toolKit?.Tools.Values
            .Select(t => new AgentTool(t.Name, t.Description, t.ParametersJsonSchema))
            .ToList();
        _toolKit = toolKit;
        _maxToolRounds = maxToolRounds;
        _maxRoutingRetries = maxRoutingRetries;
    }

    public async Task<string> RouteAsync(TState state, CancellationToken ct)
    {
        var optionsList = string.Join(", ", _options);
        var system = _systemPrompt ?? $"""
            You are a workflow routing agent. Based on the current state, decide the next step.
            Available options: {optionsList}
            Respond with ONLY the name of the next step. No explanation, no formatting.
            """;

        var messages = new List<AgentMessage> { AgentMessage.User(_promptBuilder(state)) };

        var request = new AgentRequest
        {
            SystemPrompt = system,
            Messages = messages,
            Tools = _tools
        };

        var response = await _model.GenerateAsync(request, ct);
        await UsageRecording.ReportAsync(response, ct);

        var round = 0;
        while (response.RequiresAction && _toolKit is not null)
        {
            messages.Add(AgentMessage.Assistant(response.Text ?? string.Empty, response.ToolCalls));

            // Set when the tool rounds end: the round limit is reached, or a tool returned an
            // error that will not succeed on retry. The model is then asked for its choice once
            // more, with no tools offered.
            string? stop = null;
            if (++round > _maxToolRounds)
            {
                foreach (var call in response.ToolCalls!)
                    messages.Add(AgentMessage.ToolResult(call.Id, "Not executed: the tool-call limit was reached."));
                stop = "You have reached the tool-call limit. Do not call tools.";
            }
            else
            {
                var hasNonRetryable = false;
                foreach (var call in response.ToolCalls!)
                {
                    var (toolResult, _, _) = await ToolDispatch.DispatchAsync(
                        call, _toolKit.Tools, _toolKit.HallucinationObserver, _toolKit.Name, RouterAgentId,
                        episodeId: string.Empty, TimeProvider.System, ct);
                    if (toolResult.IsError && !toolResult.IsRetryable)
                        hasNonRetryable = true;
                    messages.Add(AgentMessage.ToolResult(call.Id, toolResult.Value));
                }

                if (hasNonRetryable)
                    stop = "One or more tools returned a permanent error that will not succeed on retry. Do not call tools.";
            }

            if (stop is not null)
            {
                messages.Add(AgentMessage.User(
                    $"{stop} Using the information you already have, respond with exactly one of: {optionsList}. No explanation."));
                request = request with { Messages = messages, Tools = null };
                response = await _model.GenerateAsync(request, ct);
                await UsageRecording.ReportAsync(response, ct);
                break;
            }

            request = request with { Messages = messages };
            response = await _model.GenerateAsync(request, ct);
            await UsageRecording.ReportAsync(response, ct);
        }

        var choice = response.Text?.Trim() ?? string.Empty;
        var matched = TryMatchOption(choice);
        if (matched is not null)
            return matched;

        // Retry: ask the model again up to _maxRoutingRetries additional times. The retries offer
        // no tools: a tool call here is not run, and would only spend the retry.
        for (var retry = 0; retry < _maxRoutingRetries; retry++)
        {
            messages.Add(AgentMessage.User(
                $"'{choice}' is not a valid option. You must respond with exactly one of: {optionsList}. No explanation."));
            request = request with { Messages = messages, Tools = null };
            response = await _model.GenerateAsync(request, ct);
            await UsageRecording.ReportAsync(response, ct);
            choice = response.Text?.Trim() ?? string.Empty;
            matched = TryMatchOption(choice);
            if (matched is not null)
                return matched;
        }

        throw new AgentRoutingException(choice, _options);
    }

    private string? TryMatchOption(string choice)
    {
        // 1. Exact match
        foreach (var option in _options)
            if (string.Equals(option, choice, StringComparison.OrdinalIgnoreCase))
                return option;

        // 2. Prefix match — model may echo the option followed by punctuation/explanation
        foreach (var option in _options)
            if (choice.StartsWith(option, StringComparison.OrdinalIgnoreCase))
                return option;

        return null;
    }

    /// <summary>Fluent builder for <see cref="AgentRouter{TState}"/>.</summary>
    public sealed class Builder
    {
        private readonly IAgentModel _model;
        private readonly List<string> _options = [];
        private Func<TState, string>? _promptBuilder;
        private string? _systemPrompt;
        private ToolKit? _toolKit;
        private int _maxToolRounds = 3;
        private int _maxRoutingRetries = 2;

        public Builder(IAgentModel model)
        {
            ArgumentNullException.ThrowIfNull(model);
            _model = model;
        }

        /// <summary>Defines how to describe the current state to the model.</summary>
        public Builder WithPrompt(Func<TState, string> promptBuilder)
        {
            _promptBuilder = promptBuilder;
            return this;
        }

        /// <summary>Overrides the default system prompt used by the router.</summary>
        public Builder WithSystemPrompt(string systemPrompt)
        {
            _systemPrompt = systemPrompt;
            return this;
        }

        /// <summary>Adds available routing options (job names or <see cref="Workflow.End"/>).</summary>
        public Builder WithOptions(params string[] options)
        {
            _options.AddRange(options);
            return this;
        }

        /// <summary>Provides tools the agent can call before making its routing decision.</summary>
        public Builder WithTools(ToolKit toolKit)
        {
            _toolKit = toolKit;
            return this;
        }

        /// <summary>Maximum number of tool-calling rounds before forcing a decision. Default is 3.</summary>
        public Builder WithMaxToolRounds(int max)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
            _maxToolRounds = max;
            return this;
        }

        /// <summary>
        /// Maximum number of additional LLM calls when the model returns an unrecognized
        /// option. After <c>MaxRoutingRetries + 1</c> total attempts,
        /// <see cref="AgentRoutingException"/> is thrown. Default is 2. When the tool rounds end on a
        /// non-retryable tool result or the round limit, the call that asks for the choice without
        /// tools is one more attempt before these.
        /// </summary>
        public Builder WithMaxRoutingRetries(int max)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(max);
            _maxRoutingRetries = max;
            return this;
        }

        public AgentRouter<TState> Build()
        {
            ArgumentNullException.ThrowIfNull(_promptBuilder, "Prompt builder is required. Call WithPrompt().");

            if (_options.Count == 0)
                throw new InvalidOperationException("At least one routing option is required. Call WithOptions().");

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var opt in _options)
            {
                if (!seen.Add(opt))
                    throw new InvalidOperationException(
                        $"Duplicate routing option '{opt}'. Each option name must be unique (case-insensitive).");
            }

            return new AgentRouter<TState>(
                _model, _promptBuilder, _options, _systemPrompt,
                _toolKit, _maxToolRounds, _maxRoutingRetries);
        }
    }
}
