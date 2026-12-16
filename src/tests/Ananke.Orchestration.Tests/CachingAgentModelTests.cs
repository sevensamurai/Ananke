using System.Runtime.CompilerServices;
using System.Net;
using System.Text;
using Ananke.A2A.Client;
using Ananke.Abstractions.Distributed;
using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Agents;
using Ananke.Orchestration.Agents.Context;
using Ananke.Orchestration.Agents.Middleware;
using Ananke.Orchestration.Agents.Routing;
using Ananke.Orchestration.Anthropic;
using Ananke.TestHelpers.ProviderStubs;
using Anthropic;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Ananke.Orchestration.Tests;

[TestFixture]
public class CachingAgentModelTests
{
    private InMemoryDistributedLock _cache = null!;
    private CountingModel _inner = null!;

    [SetUp]
    public void SetUp()
    {
        _cache = new InMemoryDistributedLock();
        _inner = new CountingModel("hello world");
    }

    [TearDown]
    public ValueTask TearDown() => _cache.DisposeAsync();

    // ── Cache miss → hit ─────────────────────────────────────────

    [Test]
    public async Task GenerateAsync_CacheMiss_CallsInnerAndCaches()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));

        var response = await caching.GenerateAsync(MakeRequest("What?"));

        response.Text.ShouldBe("hello world");
        _inner.GenerateCallCount.ShouldBe(1);
    }

    [Test]
    public async Task GenerateAsync_CacheMiss_WritesEntryWithTtlAsExpiry()
    {
        var recording = new RecordingCache();
        var caching = new CachingAgentModel(_inner, recording, TimeSpan.FromMinutes(5));

        await caching.GenerateAsync(MakeRequest("What?"));

        recording.Expiries.ShouldBe([TimeSpan.FromMinutes(5)]);
    }

    [Test]
    public async Task GenerateAsync_CacheHit_ReturnsFromCacheWithoutCallingInner()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("What?");

        await caching.GenerateAsync(request); // warm cache
        var response = await caching.GenerateAsync(request); // cache hit

        response.Text.ShouldBe("hello world");
        _inner.GenerateCallCount.ShouldBe(1); // only called once
    }

    [Test]
    public async Task GenerateAsync_DifferentRequests_SeparateCacheEntries()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));

        await caching.GenerateAsync(MakeRequest("Request A"));
        await caching.GenerateAsync(MakeRequest("Request B"));

        _inner.GenerateCallCount.ShouldBe(2); // different keys
    }

    [Test]
    public async Task GenerateAsync_DifferentMaxOutputTokens_SeparateCacheEntries()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));

        await caching.GenerateAsync(MakeRequest("Same") with { MaxOutputTokens = 10 });
        await caching.GenerateAsync(MakeRequest("Same") with { MaxOutputTokens = 1000 });
        await caching.GenerateAsync(MakeRequest("Same") with { MaxOutputTokens = 1000 }); // hit
        await caching.GenerateAsync(MakeRequest("Same")); // none: its own entry
        await caching.GenerateAsync(MakeRequest("Same")); // hit

        _inner.GenerateCallCount.ShouldBe(3);
    }

    [Test]
    public async Task GenerateStreamAsync_DifferentMaxOutputTokens_SeparateCacheEntries()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));

        await CollectTextDeltas(caching.GenerateStreamAsync(MakeRequest("Same") with { MaxOutputTokens = 10 }));
        await CollectTextDeltas(caching.GenerateStreamAsync(MakeRequest("Same") with { MaxOutputTokens = 1000 }));
        await CollectTextDeltas(caching.GenerateStreamAsync(MakeRequest("Same") with { MaxOutputTokens = 1000 })); // hit

        _inner.StreamCallCount.ShouldBe(2);
    }

    [Test]
    public async Task GenerateAsync_DifferentTemperature_SeparateCacheEntries()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));

        await caching.GenerateAsync(MakeRequest("Same") with { Temperature = 0 });
        await caching.GenerateAsync(MakeRequest("Same") with { Temperature = 1 });
        await caching.GenerateAsync(MakeRequest("Same") with { Temperature = 1 }); // hit
        await caching.GenerateAsync(MakeRequest("Same")); // none: its own entry
        await caching.GenerateAsync(MakeRequest("Same")); // hit

        _inner.GenerateCallCount.ShouldBe(3);
    }

    [Test]
    public async Task GenerateStreamAsync_DifferentTemperature_SeparateCacheEntries()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));

        await CollectTextDeltas(caching.GenerateStreamAsync(MakeRequest("Same") with { Temperature = 0 }));
        await CollectTextDeltas(caching.GenerateStreamAsync(MakeRequest("Same") with { Temperature = 1 }));
        await CollectTextDeltas(caching.GenerateStreamAsync(MakeRequest("Same") with { Temperature = 1 })); // hit

        _inner.StreamCallCount.ShouldBe(2);
    }

    // ── Usage: a cache hit reports zero ─────────────────────────

    private static readonly TokenUsage ProviderUsage = new() { InputTokens = 120, OutputTokens = 30, Cost = 0.25m };

    [Test]
    public async Task GenerateAsync_CacheHit_ReportsZeroUsageWhereTheFirstCallReportedTheProvidersUsage()
    {
        var inner = new CountingModel("hello world", usage: ProviderUsage);
        var caching = new CachingAgentModel(inner, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("What?");

        var first = await caching.GenerateAsync(request);
        var hit = await caching.GenerateAsync(request);

        first.Usage.ShouldBe(ProviderUsage);
        hit.Text.ShouldBe("hello world");
        hit.Usage.ShouldNotBeNull();
        hit.Usage.TotalTokens.ShouldBe(0);
        hit.Usage.Cost.ShouldBe(0m);
    }

    [Test]
    public async Task GenerateStreamAsync_CacheHit_ReportsZeroUsageWhereTheFirstCallReportedTheProvidersUsage()
    {
        var inner = new CountingModel("hello world", usage: ProviderUsage);
        var caching = new CachingAgentModel(inner, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Stream this");

        var first = await CollectCompleted(caching.GenerateStreamAsync(request));
        var hit = await CollectCompleted(caching.GenerateStreamAsync(request));

        first.Usage.ShouldBe(ProviderUsage);
        hit.Text.ShouldBe("hello world");
        hit.Usage.ShouldNotBeNull();
        hit.Usage.TotalTokens.ShouldBe(0);
        hit.Usage.Cost.ShouldBe(0m);
        inner.StreamCallCount.ShouldBe(1);
    }

#pragma warning disable ANNKEEXP004 // SpendingLimit is experimental
    [Test]
    public async Task GenerateAsync_TwoIdenticalCallsUnderASpendingLimit_ChargedOnce()
    {
        var inner = new CountingModel("hello world", usage: ProviderUsage);
        var limit = new SpendingLimit(maxCost: 1m);
        var model = new CachingAgentModel(inner, _cache, TimeSpan.FromMinutes(5)).WithSpendingLimit(limit);
        var request = MakeRequest("What?");

        await model.GenerateAsync(request);
        limit.Spent.ShouldBe(0.25m);
        limit.Tokens.ShouldBe(150);

        await model.GenerateAsync(request);
        limit.Spent.ShouldBe(0.25m);
        limit.Tokens.ShouldBe(150);
        limit.UnpricedCalls.ShouldBe(0);
        inner.GenerateCallCount.ShouldBe(1);
    }
#pragma warning restore ANNKEEXP004

    // ── Tool-call responses not cached ───────────────────────────

    [Test]
    public async Task GenerateAsync_ToolCallResponse_NotCached()
    {
        var toolModel = new CountingModel("text", withToolCalls: true);
        var caching = new CachingAgentModel(toolModel, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Use a tool");

        await caching.GenerateAsync(request);
        await caching.GenerateAsync(request);

        toolModel.GenerateCallCount.ShouldBe(2); // not cached
    }

    // ── Only a reply that ended normally is cached (D1) ──────────

    [TestCase(AgentStopReason.MaxTokens)]
    [TestCase(AgentStopReason.ContentFilter)]
    [TestCase(AgentStopReason.Refusal)]
    [TestCase(AgentStopReason.Unknown)]
    public async Task GenerateAsync_ReplyThatDidNotEndNormally_NotCached(AgentStopReason stopReason)
    {
        var inner = new CountingModel("cut", stopReason: stopReason);
        var caching = new CachingAgentModel(inner, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("What?");

        (await caching.GenerateAsync(request)).StopReason.ShouldBe(stopReason);
        await caching.GenerateAsync(request);

        inner.GenerateCallCount.ShouldBe(2);
    }

    [TestCase(AgentStopReason.MaxTokens)]
    [TestCase(AgentStopReason.ContentFilter)]
    [TestCase(AgentStopReason.Refusal)]
    [TestCase(AgentStopReason.Unknown)]
    public async Task GenerateStreamAsync_ReplyThatDidNotEndNormally_NotCached(AgentStopReason stopReason)
    {
        var inner = new CountingModel("cut", stopReason: stopReason);
        var caching = new CachingAgentModel(inner, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Stream this");

        (await CollectCompleted(caching.GenerateStreamAsync(request))).StopReason.ShouldBe(stopReason);
        await CollectCompleted(caching.GenerateStreamAsync(request));

        inner.StreamCallCount.ShouldBe(2);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Generate_StoredReplyThatDidNotEndNormally_IsAMiss(bool streamed)
    {
        // A cut-off reply already in the store, as another writer of the same key may have left it.
        var stored = $$"""{ "Response": { "Text": "cut", "StopReason": {{(int)AgentStopReason.MaxTokens}} }, "ExpiresAt": "{{DateTimeOffset.MaxValue:O}}" }""";
        var caching = new CachingAgentModel(
            _inner, new ThrowingCache(failReads: false, failWrites: false, storedValue: stored), TimeSpan.FromMinutes(5));
        var request = MakeRequest("What?");

        var response = streamed
            ? await CollectCompleted(caching.GenerateStreamAsync(request))
            : await caching.GenerateAsync(request);

        response.Text.ShouldBe("hello world");
        (_inner.GenerateCallCount + _inner.StreamCallCount).ShouldBe(1);
    }

    [TestCase(false, "failed")]
    [TestCase(true, "failed")]
    [TestCase(false, "input-required")]
    [TestCase(true, "input-required")]
    public async Task Generate_A2ATaskThatFailedOrAwaitsInput_ReportsUnknownAndNotCached(bool streamed, string state)
    {
        var handler = new A2ATaskInState(state);
        var caching = new CachingAgentModel(new A2AAgentModel(new A2AAgentModelOptions
        {
            AgentUrl = new Uri("http://fake-a2a-agent/"),
            HttpClient = new HttpClient(handler) { BaseAddress = new Uri("http://fake-a2a-agent/") }
        }), _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Do it");

        for (var i = 0; i < 2; i++)
        {
            var response = streamed
                ? await CollectCompleted(caching.GenerateStreamAsync(request))
                : await caching.GenerateAsync(request);
            response.Text.ShouldBe("it broke");
            response.StopReason.ShouldBe(AgentStopReason.Unknown);
        }

        handler.Calls.ShouldBe(2);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Generate_ReplyEndedOnAStopSequence_Cached(bool streamed)
    {
        var handler = new AnthropicStubHandler { StopsAtSequence = true };
        var caching = new CachingAgentModel(new AnthropicAgentModel(new AnthropicClient(new global::Anthropic.Core.ClientOptions
        {
            ApiKey = "stub-key",
            HttpClient = new HttpClient(handler)
        }), Models.Anthropic.Sonnet5), _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Say it");

        for (var i = 0; i < 2; i++)
        {
            var response = streamed
                ? await CollectCompleted(caching.GenerateStreamAsync(request))
                : await caching.GenerateAsync(request);
            response.StopReason.ShouldBe(AgentStopReason.EndTurn);
        }

        handler.Calls.ShouldBe(1);
    }

    // ── Streaming: cache miss → hit ──────────────────────────────

    [Test]
    public async Task GenerateStreamAsync_CacheMiss_StreamsFromInnerAndCaches()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Stream this");

        var chunks = await CollectTextDeltas(caching.GenerateStreamAsync(request));
        chunks.ShouldBe(["hello", " world"]);

        _inner.StreamCallCount.ShouldBe(1);
    }

    [Test]
    public async Task GenerateStreamAsync_CacheHit_EmitsCachedResponseAsSingleChunk()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Stream this");

        await CollectTextDeltas(caching.GenerateStreamAsync(request)); // warm
        var chunks = await CollectTextDeltas(caching.GenerateStreamAsync(request)); // hit

        // Cached response emitted as a single text delta
        chunks.ShouldBe(["hello world"]);
        _inner.StreamCallCount.ShouldBe(1);
    }

    // ── Streaming: wrapped in .Streamed() ────────────────────────

    [Test]
    public async Task GenerateAsync_WrappedInStreamed_TwoIdenticalRequestsCallTheProviderOnce()
    {
        var model = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5)).Streamed();
        var request = MakeRequest("Stream this");

        var first = await model.GenerateAsync(request);
        var second = await model.GenerateAsync(request);

        first.Text.ShouldBe("hello world");
        second.Text.ShouldBe("hello world");
        _inner.StreamCallCount.ShouldBe(1);
    }

    [Test]
    public async Task GenerateStreamAsync_ToolCallResponse_NotCached()
    {
        var toolModel = new CountingModel("text", withToolCalls: true);
        var caching = new CachingAgentModel(toolModel, _cache, TimeSpan.FromMinutes(5));
        var request = MakeRequest("Use a tool");

        (await CollectCompleted(caching.GenerateStreamAsync(request))).RequiresAction.ShouldBeTrue();
        await CollectCompleted(caching.GenerateStreamAsync(request));

        toolModel.StreamCallCount.ShouldBe(2);
    }

    [Test]
    public async Task GenerateStreamAsync_AbandonedBeforeCompletedChunk_CachesNothing()
    {
        var recording = new RecordingCache();
        var caching = new CachingAgentModel(_inner, recording, TimeSpan.FromMinutes(5));

        await foreach (var chunk in caching.GenerateStreamAsync(MakeRequest("Stream this")))
        {
            chunk.TextDelta.ShouldBe("hello");
            break;
        }

        recording.Expiries.ShouldBeEmpty();
    }

#pragma warning disable ANNKEEXP004 // SpendingLimit is experimental
    [Test]
    public async Task GenerateAsync_CancelledDuringTheCacheWrite_ReturnsTheReplyAndIsChargedOnce()
    {
        var inner = new CountingModel("hello world", usage: ProviderUsage);
        using var cts = new CancellationTokenSource();
        var cancelling = new RecordingCache(cancelOnWrite: cts);
        var limit = new SpendingLimit(maxCost: 1m);
        var model = new CachingAgentModel(inner, cancelling, TimeSpan.FromMinutes(5)).WithSpendingLimit(limit);

        var response = await model.GenerateAsync(MakeRequest("What?"), cts.Token);

        response.Text.ShouldBe("hello world");
        response.Usage.ShouldBe(ProviderUsage);
        limit.Spent.ShouldBe(0.25m);
        limit.Tokens.ShouldBe(150);
        inner.GenerateCallCount.ShouldBe(1);
        cancelling.Expiries.ShouldBeEmpty();
    }

    [Test]
    public async Task GenerateAsync_CacheWriteFailsAsTheCallIsCancelled_ReturnsTheReplyAndIsCharged()
    {
        var inner = new CountingModel("hello world", usage: ProviderUsage);
        using var cts = new CancellationTokenSource();
        var failing = new ThrowingCache(failReads: false, failWrites: true, cancelOnWrite: cts);
        var limit = new SpendingLimit(maxCost: 1m);
        var model = new CachingAgentModel(inner, failing, TimeSpan.FromMinutes(5)).WithSpendingLimit(limit);

        var response = await model.GenerateAsync(MakeRequest("What?"), cts.Token);

        response.Text.ShouldBe("hello world");
        limit.Spent.ShouldBe(0.25m);
    }

    [Test]
    public async Task GenerateStreamAsync_CacheWriteFailsAsTheCallIsCancelled_HandsTheReplyOn()
    {
        var inner = new CountingModel("hello world", usage: ProviderUsage);
        using var cts = new CancellationTokenSource();
        var failing = new ThrowingCache(failReads: false, failWrites: true, cancelOnWrite: cts);
        var caching = new CachingAgentModel(inner, failing, TimeSpan.FromMinutes(5));

        AgentResponse? completed = null;
        await foreach (var chunk in caching.GenerateStreamAsync(MakeRequest("Stream this"), cts.Token))
            completed = chunk.CompletedResponse ?? completed;

        completed.ShouldNotBeNull().Text.ShouldBe("hello world");
    }
#pragma warning restore ANNKEEXP004

#pragma warning disable ANNKEEXP004 // SpendingLimit is experimental
    [Test]
    public async Task GenerateStreamAsync_CancelledBeforeTheCompletedChunk_HandsItOnAndIsCharged()
    {
        var inner = new CountingModel("hello world", usage: ProviderUsage);
        var recording = new RecordingCache();
        var limit = new SpendingLimit(maxCost: 1m);
        var model = new CachingAgentModel(inner, recording, TimeSpan.FromMinutes(5)).WithSpendingLimit(limit);
        using var cts = new CancellationTokenSource();

        AgentResponse? completed = null;
        await foreach (var chunk in model.GenerateStreamAsync(MakeRequest("Stream this"), cts.Token))
        {
            await cts.CancelAsync(); // the provider has answered by the time the reply is cached
            completed = chunk.CompletedResponse ?? completed;
        }

        completed.ShouldNotBeNull().Text.ShouldBe("hello world");
        limit.Spent.ShouldBe(0.25m);
        recording.Expiries.ShouldBeEmpty();
    }
#pragma warning restore ANNKEEXP004

    // ── System prompt affects cache key ──────────────────────────

    [Test]
    public async Task GenerateAsync_DifferentSystemPrompt_SeparateCacheEntries()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5));
        var r1 = new AgentRequest
        {
            SystemPrompt = "You are helpful.",
            Messages = [AgentMessage.User("hi")]
        };
        var r2 = new AgentRequest
        {
            SystemPrompt = "You are terse.",
            Messages = [AgentMessage.User("hi")]
        };

        await caching.GenerateAsync(r1);
        await caching.GenerateAsync(r2);

        _inner.GenerateCallCount.ShouldBe(2);
    }

    // ── A ttl too large for DateTimeOffset (D3) ──────────────────

    [Test]
    public async Task GenerateAsync_MaxValueTtl_ReturnsReplyAndServesItAgain()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.MaxValue);
        var request = MakeRequest("What?");

        (await caching.GenerateAsync(request)).Text.ShouldBe("hello world");
        (await caching.GenerateAsync(request)).Text.ShouldBe("hello world");

        _inner.GenerateCallCount.ShouldBe(1);
    }

    [Test]
    public async Task GenerateStreamAsync_MaxValueTtl_ReturnsReplyAndServesItAgain()
    {
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.MaxValue);
        var request = MakeRequest("Stream this");

        (await CollectCompleted(caching.GenerateStreamAsync(request))).Text.ShouldBe("hello world");
        (await CollectCompleted(caching.GenerateStreamAsync(request))).Text.ShouldBe("hello world");

        _inner.StreamCallCount.ShouldBe(1);
    }

    [Test]
    public async Task GenerateAsync_MaxValueTtl_WritesEntryExpiringAtDateTimeOffsetMaxValue()
    {
        var recording = new RecordingCache();
        var caching = new CachingAgentModel(_inner, recording, TimeSpan.MaxValue);

        await caching.GenerateAsync(MakeRequest("What?"));

        using var entry = System.Text.Json.JsonDocument.Parse(recording.Values.ShouldHaveSingleItem());
        entry.RootElement.GetProperty("ExpiresAt").GetDateTimeOffset().ShouldBe(DateTimeOffset.MaxValue);
    }

    // ── TimeProvider injection (no ambient clocks) ────

    [Test]
    public async Task GenerateAsync_InjectedClockAdvancedPastTtl_TreatsEntryAsExpired()
    {
        var clock = new FakeTimeProvider();
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5), timeProvider: clock);
        var request = MakeRequest("What?");

        await caching.GenerateAsync(request); // warm cache
        clock.Advance(TimeSpan.FromMinutes(6)); // past TTL — no real wait

        await caching.GenerateAsync(request);

        _inner.GenerateCallCount.ShouldBe(2); // second call was a miss, not served from cache
    }

    [Test]
    public async Task GenerateAsync_InjectedClockWithinTtl_StillServesFromCache()
    {
        var clock = new FakeTimeProvider();
        var caching = new CachingAgentModel(_inner, _cache, TimeSpan.FromMinutes(5), timeProvider: clock);
        var request = MakeRequest("What?");

        await caching.GenerateAsync(request); // warm cache
        clock.Advance(TimeSpan.FromMinutes(4)); // still within TTL

        await caching.GenerateAsync(request);

        _inner.GenerateCallCount.ShouldBe(1); // second call was a hit
    }

    // ── Cache scope prevents cross-model contamination (F-1) ─────

    [Test]
    public async Task GenerateAsync_TwoModelsSharedCache_DoNotCrossContaminate()
    {
        var haiku = new CountingModel("haiku answer");
        var opus = new CountingModel("opus answer");

        var haikuWrapper = new CachingAgentModel(haiku, _cache, TimeSpan.FromMinutes(5), cacheScope: "haiku");
        var opusWrapper = new CachingAgentModel(opus, _cache, TimeSpan.FromMinutes(5), cacheScope: "opus");

        var request = MakeRequest("Same prompt to both");

        var haikuResponse = await haikuWrapper.GenerateAsync(request);
        var opusResponse = await opusWrapper.GenerateAsync(request);

        haikuResponse.Text.ShouldBe("haiku answer");
        opusResponse.Text.ShouldBe("opus answer");
        haiku.GenerateCallCount.ShouldBe(1);
        opus.GenerateCallCount.ShouldBe(1);
    }

    [Test]
    public async Task GenerateAsync_SameInnerTypeNoExplicitScope_SharesCacheAcrossInstances()
    {
        // Documents the default-scope limitation called out in the XML doc: inner.GetType().FullName
        // cannot distinguish two instances of the same provider class configured with different
        // models — callers in that situation must pass an explicit cacheScope (see the test above).
        var first = new CountingModel("first answer");
        var second = new CountingModel("second answer");

        var firstWrapper = new CachingAgentModel(first, _cache, TimeSpan.FromMinutes(5));
        var secondWrapper = new CachingAgentModel(second, _cache, TimeSpan.FromMinutes(5));

        var request = MakeRequest("Same prompt, same wrapped type, no explicit scope");

        var firstResponse = await firstWrapper.GenerateAsync(request);
        var secondResponse = await secondWrapper.GenerateAsync(request);

        secondResponse.Text.ShouldBe(firstResponse.Text); // served from firstWrapper's cache entry
        second.GenerateCallCount.ShouldBe(0); // never actually called — collision confirmed
    }

    // ── Cache unavailable: a miss, with a warning ────────────────

    [Test]
    public async Task GenerateAsync_CacheReadThrows_AnswersFromInnerAndLogsWarning()
    {
        var logger = new CollectingLogger();
        var cache = new ThrowingCache(failReads: true, failWrites: false);
        var caching = new CachingAgentModel(_inner, cache, TimeSpan.FromMinutes(5), logger: logger);

        var response = await caching.GenerateAsync(MakeRequest("What?"));

        response.Text.ShouldBe("hello world");
        _inner.GenerateCallCount.ShouldBe(1);
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
    }

    [Test]
    public async Task GenerateAsync_CacheWriteThrows_AnswersAndLogsWarning()
    {
        var logger = new CollectingLogger();
        var cache = new ThrowingCache(failReads: false, failWrites: true);
        var caching = new CachingAgentModel(_inner, cache, TimeSpan.FromMinutes(5), logger: logger);

        var response = await caching.GenerateAsync(MakeRequest("What?"));

        response.Text.ShouldBe("hello world");
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Exception is InvalidOperationException);
    }

    [Test]
    public async Task GenerateStreamAsync_CacheDown_StreamsFromInnerAndLogsWarnings()
    {
        var logger = new CollectingLogger();
        var cache = new ThrowingCache(failReads: true, failWrites: true);
        var caching = new CachingAgentModel(_inner, cache, TimeSpan.FromMinutes(5), logger: logger);

        var chunks = await CollectTextDeltas(caching.GenerateStreamAsync(MakeRequest("Stream this")));

        chunks.ShouldBe(["hello", " world"]);
        logger.Entries.Count(e => e.Level == LogLevel.Warning).ShouldBe(2);
    }

    [Test]
    public async Task GenerateAsync_CachedValueNotJson_TreatedAsMiss()
    {
        var logger = new CollectingLogger();
        var cache = new ThrowingCache(failReads: false, failWrites: false, storedValue: "not json");
        var caching = new CachingAgentModel(_inner, cache, TimeSpan.FromMinutes(5), logger: logger);

        var response = await caching.GenerateAsync(MakeRequest("What?"));

        response.Text.ShouldBe("hello world");
        _inner.GenerateCallCount.ShouldBe(1);
        logger.Entries.ShouldContain(e => e.Level == LogLevel.Warning);
    }

    [Test]
    public async Task GenerateAsync_Cancelled_ThrowsInsteadOfMiss()
    {
        var cache = new ThrowingCache(failReads: false, failWrites: false);
        var caching = new CachingAgentModel(_inner, cache, TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => caching.GenerateAsync(MakeRequest("What?"), cts.Token));
        _inner.GenerateCallCount.ShouldBe(0);
    }

    // ── Validation ───────────────────────────────────────────────

    [Test]
    public void Constructor_ZeroTtl_Throws()
    {
        Should.Throw<ArgumentOutOfRangeException>(() =>
            new CachingAgentModel(_inner, _cache, TimeSpan.Zero));
    }

    [Test]
    public void Constructor_NullInner_Throws()
    {
        Should.Throw<ArgumentNullException>(() =>
            new CachingAgentModel(null!, _cache, TimeSpan.FromMinutes(1)));
    }

    // ── Helpers ──────────────────────────────────────────────────

    private static AgentRequest MakeRequest(string text) => new()
    {
        Messages = [AgentMessage.User(text)]
    };

    private static async Task<List<string>> CollectTextDeltas(IAsyncEnumerable<AgentStreamChunk> stream)
    {
        var deltas = new List<string>();
        await foreach (var chunk in stream)
        {
            if (chunk.TextDelta is not null)
                deltas.Add(chunk.TextDelta);
        }
        return deltas;
    }

    private static async Task<AgentResponse> CollectCompleted(IAsyncEnumerable<AgentStreamChunk> stream)
    {
        AgentResponse? completed = null;
        await foreach (var chunk in stream)
            completed = chunk.CompletedResponse ?? completed;
        return completed.ShouldNotBeNull();
    }

    /// <summary>
    /// Cache whose reads or writes throw, as a store that cannot be reached does; otherwise every
    /// read returns <c>storedValue</c> and writes are dropped. Given <paramref name="cancelOnWrite"/>, a write
    /// cancels it first, as when the caller's token is cancelled while the store fails.
    /// </summary>
    private sealed class ThrowingCache(
        bool failReads, bool failWrites, string? storedValue = null, CancellationTokenSource? cancelOnWrite = null)
        : IKeyValueDataAdapter
    {
        private static Exception Down() => new InvalidOperationException("cache unreachable");

        public Task<string?> GetValueAsync(string key, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return failReads ? Task.FromException<string?>(Down()) : Task.FromResult(storedValue);
        }

        public Task<T?> GetValueAsync<T>(string key, CancellationToken ct = default) =>
            failReads ? Task.FromException<T?>(Down()) : Task.FromResult<T?>(default);

        public Task SetValueAsync(string key, string value, TimeSpan? expiry, CancellationToken ct = default)
        {
            cancelOnWrite?.Cancel();
            return failWrites ? Task.FromException(Down()) : Task.CompletedTask;
        }

        public Task SetValueAsync<T>(string key, T value, TimeSpan? expiry, CancellationToken ct = default) =>
            SetValueAsync(key, "", expiry, ct);

        public Task<bool> RemoveAsync(string key, CancellationToken ct = default) =>
            failWrites ? Task.FromException<bool>(Down()) : Task.FromResult(false);

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default) =>
            failReads ? Task.FromException<bool>(Down()) : Task.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Cache that records the expiry of each write. Given <paramref name="cancelOnWrite"/>, a write cancels it
    /// and throws, as a cache does when the caller's token is cancelled mid-write.
    /// </summary>
    private sealed class RecordingCache(CancellationTokenSource? cancelOnWrite = null) : IKeyValueDataAdapter
    {
        public List<TimeSpan?> Expiries { get; } = [];

        public List<string> Values { get; } = [];

        public Task<string?> GetValueAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);

        public Task<T?> GetValueAsync<T>(string key, CancellationToken ct = default) => Task.FromResult<T?>(default);

        public Task SetValueAsync(string key, string value, TimeSpan? expiry, CancellationToken ct = default)
        {
            cancelOnWrite?.Cancel();
            ct.ThrowIfCancellationRequested();
            Expiries.Add(expiry);
            Values.Add(value);
            return Task.CompletedTask;
        }

        public Task SetValueAsync<T>(string key, T value, TimeSpan? expiry, CancellationToken ct = default) =>
            SetValueAsync(key, "", expiry, ct);

        public Task<bool> RemoveAsync(string key, CancellationToken ct = default) => Task.FromResult(false);

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default) => Task.FromResult(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CollectingLogger : ILogger
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
    }

    /// <summary>
    /// An A2A agent whose task ends in the given state (<c>failed</c>, <c>input-required</c>): a task in
    /// that state, or a stream ending on that status. Counts the calls that reach it.
    /// </summary>
    private sealed class A2ATaskInState(string state) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            var streaming = body.Contains("message/stream", StringComparison.Ordinal);

            const string message = """{ "kind": "message", "role": "agent", "messageId": "m-1", "parts": [{ "kind": "text", "text": "it broke" }] }""";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = streaming
                    ? new StringContent(
                        "data: " + """{ "jsonrpc": "2.0", "id": 1, "result": { "kind": "status-update", "taskId": "t-1", "contextId": "c-1", "final": true, "status": { "state": """
                        + $"\"{state}\", \"message\": " + message + " } } }\n\n",
                        Encoding.UTF8, "text/event-stream")
                    : new StringContent(
                        """{ "jsonrpc": "2.0", "id": 1, "result": { "kind": "task", "id": "t-1", "contextId": "c-1", "status": { "state": """
                        + $"\"{state}\", \"message\": " + message + " } } }",
                        Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>
    /// Fake model that counts invocations and returns a fixed response.
    /// </summary>
    private sealed class CountingModel(
        string text,
        bool withToolCalls = false,
        TokenUsage? usage = null,
        AgentStopReason stopReason = AgentStopReason.EndTurn) : IStreamingAgentModel
    {
        public int GenerateCallCount { get; private set; }
        public int StreamCallCount { get; private set; }

        public Task<AgentResponse> GenerateAsync(AgentRequest request, CancellationToken ct = default)
        {
            GenerateCallCount++;
            return Task.FromResult(new AgentResponse
            {
                Text = text,
                ToolCalls = withToolCalls
                    ? [new AgentToolCall("tc1", "doStuff", "{}")]
                    : null,
                Usage = usage,
                StopReason = stopReason
            });
        }

        public async IAsyncEnumerable<AgentStreamChunk> GenerateStreamAsync(
            AgentRequest request,
            [EnumeratorCancellation] CancellationToken ct = default)
        {
            StreamCallCount++;
            var parts = text.Split(' ');
            var full = new System.Text.StringBuilder();

            for (var i = 0; i < parts.Length; i++)
            {
                var delta = i == 0 ? parts[i] : $" {parts[i]}";
                full.Append(delta);
                await Task.Yield();
                yield return new AgentStreamChunk { TextDelta = delta };
            }

            yield return new AgentStreamChunk
            {
                CompletedResponse = new AgentResponse
                {
                    Text = full.ToString(),
                    ToolCalls = withToolCalls
                        ? [new AgentToolCall("tc1", "doStuff", "{}")]
                        : null,
                    Usage = usage,
                    StopReason = stopReason
                }
            };
        }
    }
}
