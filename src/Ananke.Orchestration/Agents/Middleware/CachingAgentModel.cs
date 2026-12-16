using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ananke.Abstractions.Distributed;

using Ananke.Abstractions.Agents;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ananke.Orchestration.Agents.Middleware;

/// <summary>
/// Decorator that caches non-streaming <see cref="AgentResponse"/> results via
/// <see cref="IKeyValueDataAdapter"/>. Streaming calls delegate to the inner model
/// and cache the completed response before handing it on; a stream abandoned or cancelled before its
/// completed response caches nothing.
/// </summary>
/// <remarks>
/// <para>
/// Only a reply that ended normally is cached: <see cref="AgentResponse.StopReason"/> is
/// <see cref="AgentStopReason.EndTurn"/> (which a stop sequence also reports) and it asks for no tool. A reply cut
/// off (<see cref="AgentStopReason.MaxTokens"/>), stopped by a <see cref="AgentStopReason.ContentFilter"/>, a
/// <see cref="AgentStopReason.Refusal"/>, one whose stop reason is <see cref="AgentStopReason.Unknown"/> (an A2A
/// task that failed, a provider that said nothing) or one that calls tools is returned but never stored, on
/// <see cref="GenerateAsync"/> and <see cref="GenerateStreamAsync"/> alike: it is not the answer to serve again,
/// and a tool call's results depend on state that may change between calls.
/// </para>
/// <para>
/// The cache key is a SHA256 hash of the semantically-relevant parts of the request:
/// <c>SystemPrompt</c>, <c>Messages</c>, <c>Tools</c>, <c>ResponseFormat</c>, <c>Temperature</c>,
/// <c>MaxOutputTokens</c>, <c>ReasoningEffort</c>, the request's own fields,
/// and the model's <c>cacheScope</c>. <c>Metadata</c> and <c>StoreCompletions</c> are excluded because
/// they do not affect model output.
/// </para>
/// <para>
/// A response served from the cache reports zero usage, no tokens and a cost of zero, since no provider was called;
/// what is stored keeps the usage the provider reported on the first call.
/// </para>
/// <para>
/// A cache that throws on read or write never fails the call: the read counts as a miss, the
/// response is returned without being stored, and each failure is logged as a warning.
/// </para>
/// <para>
/// <b>Instances wrapping different models must use distinct <c>cacheScope</c> values</b>
/// when they share one <see cref="IKeyValueDataAdapter"/> (the normal case with a single Redis) —
/// otherwise identical prompts sent to different models collide on the same cache key and each
/// silently serves the other's cached response. The default (<c>inner.GetType().FullName</c>)
/// covers the different-provider case (an OpenAI-backed wrapper and an Anthropic-backed wrapper
/// never collide) but does <b>not</b> cover two instances of the <i>same</i> provider class
/// configured with different model names (e.g. a Haiku-backed classifier and an Opus-backed
/// writer both using <c>AnthropicAgentModel</c>) — callers in that situation must pass an
/// explicit <c>cacheScope</c>, typically the model name itself.
/// </para>
/// </remarks>
public sealed class CachingAgentModel : IStreamingAgentModel
{
    private readonly IStreamingAgentModel _inner;
    private readonly IKeyValueDataAdapter _cache;
    private readonly TimeSpan _ttl;
    private readonly string _keyPrefix;
    private readonly string _cacheScope;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;

    /// <summary>
    /// Creates a caching wrapper around an existing streaming agent model.
    /// </summary>
    /// <param name="inner">The model to delegate to on cache misses.</param>
    /// <param name="cache">Key-value store used for caching (e.g. <c>RedisDataAdapter</c>).</param>
    /// <param name="ttl">How long cached responses remain valid. Expired entries are treated as misses.</param>
    /// <param name="keyPrefix">Optional prefix for cache keys. Defaults to <c>"ananke:llm-cache"</c>.</param>
    /// <param name="cacheScope">
    /// Identity mixed into the cache key so wrappers around different models don't collide.
    /// Defaults to <c>inner.GetType().FullName</c> — sufficient when each wrapped provider class
    /// is used for exactly one model, but callers wrapping the same provider class with different
    /// model names (see remarks) must pass a distinct value, typically the model name.
    /// </param>
    /// <param name="timeProvider">
    /// Clock used for cache expiry. Defaults to <see cref="TimeProvider.System"/>; inject a fake
    /// in tests to assert TTL behavior without sleeping.
    /// </param>
    /// <param name="logger">
    /// Receives a warning each time the cache cannot be read or written; the call then goes on as
    /// a cache miss.
    /// </param>
    public CachingAgentModel(
        IStreamingAgentModel inner,
        IKeyValueDataAdapter cache,
        TimeSpan ttl,
        string keyPrefix = "ananke:llm-cache",
        string? cacheScope = null,
        TimeProvider? timeProvider = null,
        ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(ttl, TimeSpan.Zero);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyPrefix);

        _inner = inner;
        _cache = cache;
        _ttl = ttl;
        _keyPrefix = keyPrefix;
        _cacheScope = cacheScope ?? inner.GetType().FullName!;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public async Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
    {
        var cacheKey = BuildCacheKey(request);
        var cached = await TryGetCachedAsync(cacheKey, ct).ConfigureAwait(false);
        if (cached is not null)
            return cached;

        var response = await _inner.GenerateAsync(request, ct).ConfigureAwait(false);

        // Cancelled during the write, the reply is still returned uncached: the provider has answered and
        // charged for it, and a model wrapping this one counts the call from the reply.
        if (IsComplete(response))
        {
            try { await CacheResponseAsync(cacheKey, response, ct).ConfigureAwait(false); }
            catch (Exception) when (ct.IsCancellationRequested) { }
        }

        return response;
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<AgentStreamChunk> GenerateStreamAsync(
        AgentRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var cacheKey = BuildCacheKey(request);
        var cached = await TryGetCachedAsync(cacheKey, ct).ConfigureAwait(false);
        if (cached is not null)
        {
            if (cached.Text is not null)
                yield return new AgentStreamChunk { TextDelta = cached.Text };

            yield return new AgentStreamChunk { CompletedResponse = cached };
            yield break;
        }

        await foreach (var chunk in _inner.GenerateStreamAsync(request, ct).ConfigureAwait(false))
        {
            // Stored before the completed chunk is handed on: a caller may stop reading once it has it.
            // Cancelled by then, the reply is handed on uncached: the provider has answered and charged
            // for it, and a model wrapping this one counts the call from that chunk.
            if (chunk.CompletedResponse is { } completed && IsComplete(completed))
            {
                try { await CacheResponseAsync(cacheKey, completed, ct).ConfigureAwait(false); }
                catch (Exception) when (ct.IsCancellationRequested) { }
            }

            yield return chunk;
        }
    }

    /// <summary>
    /// A reply that ended normally and asks for no tool: the only kind served again. A stop sequence reads as
    /// <see cref="AgentStopReason.EndTurn"/>.
    /// </summary>
    private static bool IsComplete(AgentResponse response) =>
        response is { RequiresAction: false, StopReason: AgentStopReason.EndTurn };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private string BuildCacheKey(AgentRequest request)
    {
        var hashInput = JsonSerializer.Serialize(new
        {
            _cacheScope,
            request.SystemPrompt,
            request.Messages,
            request.Tools,
            request.ResponseFormat,
            request.Temperature,
            request.MaxOutputTokens,
            request.ReasoningEffort,
#pragma warning disable ANNKEEXP003 // a request's own fields are experimental
            RequestFields = request.RequestFields?
                .OrderBy(field => field.Key, StringComparer.Ordinal)
                .Select(field => $"{field.Key}={field.Value.ToJsonString()}")
#pragma warning restore ANNKEEXP003
        }, JsonOptions);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(hashInput));
        return $"{_keyPrefix}:{Convert.ToHexStringLower(hash)}";
    }

    /// <summary>
    /// Returns the cached response with zero usage, or <c>null</c> on a miss. A cache that cannot be read, or an
    /// entry that cannot be deserialized, is logged as a warning and counts as a miss.
    /// </summary>
    private async Task<AgentResponse?> TryGetCachedAsync(string cacheKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        CacheEntry? entry;
        try
        {
            var json = await _cache.GetValueAsync(cacheKey, ct).ConfigureAwait(false);
            if (json is null)
                return null;

            entry = JsonSerializer.Deserialize<CacheEntry>(json, JsonOptions);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Model response cache read failed for {CacheKey}; treating it as a miss", cacheKey);
            return null;
        }

        // An entry whose reply did not end normally is never served, whoever stored it: dropped like an expired one.
        if (entry is null || _timeProvider.GetUtcNow() >= entry.ExpiresAt || !IsComplete(entry.Response))
        {
            try { await _cache.RemoveAsync(cacheKey, ct).ConfigureAwait(false); }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Model response cache could not remove expired {CacheKey}", cacheKey);
            }
            return null;
        }

        return entry.Response with { Usage = CacheHitUsage };
    }

    /// <summary>The usage a cache hit reports: nothing was sent to a provider, so nothing was spent.</summary>
    private static readonly TokenUsage CacheHitUsage = new() { Cost = 0m };

    /// <summary>
    /// Stores the response. A cache that cannot be written is logged as a warning; the response
    /// is still returned to the caller.
    /// </summary>
    private async Task CacheResponseAsync(string cacheKey, AgentResponse response, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // A ttl that ends past DateTimeOffset.MaxValue (TimeSpan.MaxValue) keeps the entry until then, as
        // InMemoryDistributedLock does, rather than overflowing.
        var now = _timeProvider.GetUtcNow();
        var entry = new CacheEntry
        {
            Response = response,
            ExpiresAt = _ttl >= DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + _ttl
        };

        try
        {
            var json = JsonSerializer.Serialize(entry, JsonOptions);
            await _cache.SetValueAsync(cacheKey, json, _ttl, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Model response cache write failed for {CacheKey}", cacheKey);
        }
    }

    private sealed record CacheEntry
    {
        public required AgentResponse Response { get; init; }
        public required DateTimeOffset ExpiresAt { get; init; }
    }
}
