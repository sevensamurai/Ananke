using Ananke.Abstractions.Agents;
using Ananke.Abstractions.Memory;
using Ananke.Abstractions.Tools;
using Ananke.Abstractions.Trajectory;
using Ananke.Orchestration.Agents.Context;
using Ananke.Orchestration.Agents.Middleware;
using Ananke.Orchestration.Agents.Routing;
using Ananke.Orchestration.Jobs;
using Ananke.Orchestration.Tools;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ananke.Orchestration.Agents;

/// <summary>
/// An agent job that returns the model's plain-text response without JSON structured output.
/// Use <see cref="AgentJobFactory"/> to create an instance
/// via a fluent builder.
/// </summary>
/// <remarks>
/// This is the simplified counterpart to <see cref="AgentJob{TState, TResponse}"/>:
/// no <c>TResponse</c> type parameter, no JSON schema enforcement, no deserialization.
/// Ideal for summarisation, classification, chat, and other tasks where the model
/// output is consumed as a string.
/// </remarks>
/// <typeparam name="TState">The workflow state type.</typeparam>
public sealed class TextAgentJob<TState> : IJob<TState>, IProfileAwareJob
{
    private readonly AgentJobEngine<TState, string> _engine;

    private TextAgentJob(AgentJobEngine<TState, string> engine) => _engine = engine;

    /// <inheritdoc />
    public string Name => _engine.Name;

    bool IProfileAwareJob.HasProfileAwareModel => _engine.HasProfileAwareModel;

    /// <inheritdoc />
    public Task<TState> ExecuteAsync(TState state, CancellationToken ct = default) =>
        _engine.ExecuteAsync(state, ct);

    /// <summary>Fluent builder for <see cref="TextAgentJob{TState}"/>.</summary>
    public sealed class Builder
    {
        private readonly string _name;
        private readonly IAgentModel _model;
        private string? _systemPrompt;
        private Func<TState, string>? _promptBuilder;
        private Func<TState, string, TState>? _mapResult;
        private Action<TState, string>? _onResponse;
        private ToolKit? _toolKit;
        private int _maxToolRounds = AgentJobFactory.DefaultMaxToolRounds;
        private int? _maxRepeatedToolRounds;
        private double? _temperature;
        private ReasoningEffort? _reasoningEffort;
        private int _maxRetryAttempts = 3;
        private TimeSpan _retryBaseDelay = TimeSpan.FromSeconds(1);
        private Func<Exception, bool>? _shouldRetry;
        private int? _maxContextTokens;
        private ContextLimitMode _contextLimitMode = ContextLimitMode.PostCompaction;
        private IConversationMemory? _memory;
        private Func<TState, string>? _sessionIdBuilder;
        private IContextStrategy? _contextStrategy;
        private ToolOutputPolicy? _toolOutputPolicy;
        private AgentContract? _contract;
        private ILoggerFactory? _loggerFactory;
        private ITrajectoryObserver? _trajectoryObserver;
        private TimeProvider _timeProvider = TimeProvider.System;

        internal Builder(string name, IAgentModel model)
        {
            _name = name;
            _model = model;
        }

        internal Builder(string name, IModelRouter router)
        {
            _name = name;
            _model = new RoutedAgentModel(router);
        }

        /// <summary>Sets the system prompt sent with every LLM call.</summary>
        public Builder WithSystemPrompt(string systemPrompt)
        {
            _systemPrompt = systemPrompt;
            return this;
        }

        /// <summary>Builds the user prompt from the current workflow state.</summary>
        public Builder WithPrompt(Func<TState, string> promptBuilder)
        {
            _promptBuilder = promptBuilder;
            return this;
        }

        /// <summary>Registers a <see cref="ToolKit"/> for the agent's tool-calling loop.</summary>
        public Builder WithTools(ToolKit toolKit)
        {
            _toolKit = toolKit;
            return this;
        }

        /// <summary>Sets the maximum number of tool-calling rounds before forcing a final answer.</summary>
        public Builder WithMaxToolRounds(int max)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
            _maxToolRounds = max;
            return this;
        }

        /// <summary>
        /// Throws <see cref="RepeatedOutputException"/>, which ends the run, once this many rounds in a
        /// row only repeated calls already made in this turn: the same tool, the same arguments, the
        /// same answer. A repeated call is answered with a note that it was answered before, not with
        /// the answer again.
        /// </summary>
        public Builder WithMaxRepeatedToolRounds(int max)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(max, 1);
            _maxRepeatedToolRounds = max;
            return this;
        }

        /// <summary>
        /// Sets the sampling temperature for this job. Leave unset to let the provider apply its
        /// own default.
        /// </summary>
        /// <remarks>
        /// <b>Not accepted by every model.</b> Anthropic deprecated temperature for models after
        /// Claude Opus 4.6 — they accept only <c>1.0</c> and reject anything else with a 400. The
        /// value is passed through rather than clamped, so the provider's refusal is visible.
        /// </remarks>
        /// <param name="temperature">Sampling temperature; provider ranges differ.</param>
        public Builder WithTemperature(double temperature)
        {
            _temperature = temperature;
            return this;
        }

        /// <summary>
        /// Sets how hard the model reasons on every request this job makes
        /// (<see cref="AgentRequest.ReasoningEffort"/>). Leave unset to let the provider apply its own default.
        /// </summary>
        /// <remarks>
        /// A level the model does not accept is refused by its provider, not changed to one it does. OpenAI's GPT-5.6
        /// line rejects function tools together with <c>reasoning_effort</c> on the chat completions route, so such a
        /// job with tools is refused there.
        /// </remarks>
        public Builder WithReasoningEffort(ReasoningEffort effort)
        {
            _reasoningEffort = effort;
            return this;
        }

        /// <summary>
        /// Configures retry behaviour for transient LLM failures.
        /// </summary>
        /// <param name="maxAttempts">Maximum number of call attempts (including the first). Default 3.</param>
        /// <param name="baseDelay">Initial delay between retries (exponential backoff). Default 1 second.</param>
        /// <param name="shouldRetry">
        /// Predicate deciding whether an exception is worth retrying. Defaults to
        /// <see cref="ResilientAgentModel.IsRateLimitException"/> or a <see cref="TimeoutException"/>.
        /// A non-retryable exception is rethrown immediately — no backoff, no attempt burned.
        /// <see cref="GuardrailException"/> is never retried regardless of this predicate.
        /// </param>
        public Builder WithRetry(int maxAttempts = 3, TimeSpan? baseDelay = null, Func<Exception, bool>? shouldRetry = null)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
            _maxRetryAttempts = maxAttempts;
            _retryBaseDelay = baseDelay ?? TimeSpan.FromSeconds(1);
            _shouldRetry = shouldRetry;
            return this;
        }

        /// <summary>
        /// Sets a token budget for the context window of every model call the job makes: each call of
        /// the tool loop, and the single call of a job with no tools.
        /// </summary>
        /// <param name="maxTokens">Estimated-token ceiling. Exceeding it throws.</param>
        /// <param name="mode">
        /// Whether the ceiling is measured before or after <see cref="WithContextStrategy"/>
        /// compaction. Defaults to <see cref="ContextLimitMode.PostCompaction"/> — the limit
        /// applies to what is actually sent. The mode only makes a difference alongside a context strategy.
        /// </param>
        public Builder WithContextLimit(
            int maxTokens,
            ContextLimitMode mode = ContextLimitMode.PostCompaction)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(maxTokens, 1);
            _maxContextTokens = maxTokens;
            _contextLimitMode = mode;
            return this;
        }

        /// <summary>Enables conversation memory for multi-turn interactions.</summary>
        public Builder WithMemory(IConversationMemory memory, Func<TState, string> sessionId)
        {
            ArgumentNullException.ThrowIfNull(memory);
            ArgumentNullException.ThrowIfNull(sessionId);
            _memory = memory;
            _sessionIdBuilder = sessionId;
            return this;
        }

        /// <summary>Registers a <see cref="ITrajectoryObserver"/> to receive a snapshot after each run.</summary>
        public Builder WithTrajectoryObserver(ITrajectoryObserver observer)
        {
            ArgumentNullException.ThrowIfNull(observer);
            _trajectoryObserver = observer;
            return this;
        }

        /// <summary>
        /// Sets the clock that stamps this job's trajectory snapshots and unknown-tool reports, times
        /// each tool call, and reads a provider's stated retry moment. Defaults to
        /// <see cref="TimeProvider.System"/>.
        /// </summary>
        public Builder WithTimeProvider(TimeProvider timeProvider)
        {
            ArgumentNullException.ThrowIfNull(timeProvider);
            _timeProvider = timeProvider;
            return this;
        }

        /// <summary>Sets a logger factory for structured logging.</summary>
        public Builder WithLogger(ILoggerFactory loggerFactory)
        {
            ArgumentNullException.ThrowIfNull(loggerFactory);
            _loggerFactory = loggerFactory;
            return this;
        }

        /// <summary>Sets the context strategy applied before each LLM call.</summary>
        public Builder WithContextStrategy(IContextStrategy strategy)
        {
            ArgumentNullException.ThrowIfNull(strategy);
            _contextStrategy = strategy;
            return this;
        }

        /// <summary>
        /// Bounds tool results so one oversized return cannot fill the window.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Opt-in. Without it a tool result is carried into every subsequent request whole, however
        /// large it is — there is no cap anywhere else.
        /// </para>
        /// <para>
        /// The cap on <em>arriving</em> results applies on its own. Pruning of results already in
        /// the transcript runs as part of compaction, so it needs <see cref="WithContextStrategy"/>
        /// as well; without one there is no assembly step for it to run before.
        /// </para>
        /// </remarks>
        public Builder WithToolOutputPolicy(ToolOutputPolicy policy)
        {
            ArgumentNullException.ThrowIfNull(policy);
            policy.Validate();
            _toolOutputPolicy = policy;
            return this;
        }

        /// <summary>
        /// Sets the contract this job is working under: its goal, what counts as done, and the
        /// constraints that hold throughout.
        /// </summary>
        /// <remarks>
        /// <para>
        /// A contract is carried by <b>every</b> request the job makes, so a constraint stated once
        /// is still in force long after compaction has evicted the turn that stated it. Both shipped
        /// context strategies preserve content <em>positionally</em> — the last N messages — so a
        /// goal stated at turn one is dropped by a sliding window and paraphrased by a summarizing
        /// one. Nothing else here can pin content across compaction.
        /// </para>
        /// <para>
        /// Distinct from <see cref="WithSystemPrompt"/> on purpose: the system prompt is who the
        /// agent is, the contract is what this work item is for, and they usually have different
        /// authors.
        /// </para>
        /// </remarks>
        public Builder WithContract(AgentContract contract)
        {
            ArgumentNullException.ThrowIfNull(contract);
            contract.Validate();
            _contract = contract;
            return this;
        }

        /// <summary>Registers a side-effect callback invoked with the LLM's text response.</summary>
        public Builder OnResponse(Action<TState, string> handler)
        {
            _onResponse = handler;
            return this;
        }

        /// <summary>
        /// Maps the model's text response back into the workflow state.
        /// The <paramref name="mapper"/> receives the current state and the LLM text.
        /// </summary>
        public Builder MapResult(Func<TState, string, TState> mapper)
        {
            _mapResult = mapper;
            return this;
        }

        /// <summary>Builds the <see cref="TextAgentJob{TState}"/>.</summary>
        /// <exception cref="ArgumentNullException">
        /// Thrown if <see cref="WithPrompt"/> or <see cref="MapResult"/> was not called.
        /// </exception>
        public TextAgentJob<TState> Build()
        {
            ArgumentNullException.ThrowIfNull(_promptBuilder,
                "Prompt builder is required. Call WithPrompt().");
            ArgumentNullException.ThrowIfNull(_mapResult,
                "Result mapper is required. Call MapResult().");

            IReadOnlyList<AgentTool>? tools = null;
            IReadOnlyDictionary<string, ToolDefinition>? toolExecutors = null;
            IHallucinationObserver? hallucinationObserver = null;
            string? kitName = null;

            if (_toolKit is not null)
            {
                tools = _toolKit.Tools.Values.Select(t =>
                    new AgentTool(t.Name, t.Description, t.ParametersJsonSchema)).ToList();
                toolExecutors = _toolKit.Tools;
                hallucinationObserver = _toolKit.HallucinationObserver;
                kitName = _toolKit.Name;
            }

            ILogger logger = _loggerFactory?.CreateLogger($"Ananke.Orchestration.TextAgentJob.{_name}")
                ?? NullLogger.Instance;

            var engine = new AgentJobEngine<TState, string>(
                _name, _model, _promptBuilder, _mapResult, _systemPrompt,
                tools, toolExecutors, _onResponse, _maxToolRounds, _maxRetryAttempts, _retryBaseDelay,
                _shouldRetry ?? AgentJobEngine<TState, string>.DefaultShouldRetry,
                _maxContextTokens, _contextLimitMode, _memory, _sessionIdBuilder, _contextStrategy, logger,
                hallucinationObserver, _trajectoryObserver, kitName,
                responseFormat: null,
                extractResult: text => text,
                finalCallSpanSuffix: "plain",
                coercionPrompt: null,
                temperature: _temperature,
                toolOutputPolicy: _toolOutputPolicy,
                contract: _contract,
                timeProvider: _timeProvider,
                maxRepeatedToolRounds: _maxRepeatedToolRounds,
                reasoningEffort: _reasoningEffort);

            return new TextAgentJob<TState>(engine);
        }
    }
}
