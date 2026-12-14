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
/// Responses where <see cref="AgentResponse.RequiresAction"/> is <c>true</c> (tool-call
/// responses) are never cached because the tool results depend on external state that
/// may change between calls.
/// </para>
/// <para>
/// The cache key is a SHA256 hash of the semantically-relevant parts of the request:
/// <c>SystemPrompt</c>, <c>Messages</c>, <c>Tools</c>, <c>ResponseFormat</c>, <c>MaxOutputTokens</c>,
/// <c>ReasoningEffort</c>, the request's own fields,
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

        if (!response.RequiresAction)
            await CacheResponseAsync(cacheKey, response, ct).ConfigureAwait(false);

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
            if (chunk.CompletedResponse is { RequiresAction: false } completed)
            {
                try { await CacheResponseAsync(cacheKey, completed, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            }

            yield return chunk;
        }
    }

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

        if (entry is null || _timeProvider.GetUtcNow() >= entry.ExpiresAt)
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

        var entry = new CacheEntry
        {
            Response = response,
            ExpiresAt = _timeProvider.GetUtcNow().Add(_ttl)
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
