using Ananke.Abstractions.Agents;
using Ananke.Orchestration.Budget;
using Ananke.Orchestration.Usage;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Ananke.Orchestration.Tests;

/// <summary>
/// the shipped default for period budgets. The point is survival across
/// process restarts — without persistence a crash-loop re-spends the same budget indefinitely.
/// </summary>
[TestFixture]
public class FileUsageRecorderTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "ananke-budget-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private static UsageRecord Tokens(int input, int output, decimal? cost = null) =>
        new(new TokenUsage { InputTokens = input, OutputTokens = output }, cost);

    private FileUsageRecorder Recorder(FakeTimeProvider clock, string id = "acme-api", int anchor = 1) =>
        new(new BudgetId(id), _dir, clock, anchor);

    private static FakeTimeProvider ClockAt(int y, int m, int d) =>
        new(new DateTimeOffset(y, m, d, 12, 0, 0, TimeSpan.Zero));

    [Test]
    public async Task Records_Accumulate()
    {
        var clock = ClockAt(2026, 8, 10);
        using var recorder = Recorder(clock);

        await recorder.RecordUsageAsync(Tokens(100, 20, cost: 0.5m));
        await recorder.RecordUsageAsync(Tokens(50, 10, cost: 0.25m));

        var snapshot = await recorder.ReadAsync();
        snapshot.Usage.InputTokens.ShouldBe(150);
        snapshot.Usage.OutputTokens.ShouldBe(30);
        snapshot.AccumulatedCost.ShouldBe(0.75m);
        snapshot.HasModelBasedCost.ShouldBeTrue();
    }

    /// <summary>The whole reason this class exists.</summary>
    [Test]
    public async Task Totals_SurviveANewRecorderInstance()
    {
        var clock = ClockAt(2026, 8, 10);

        using (var first = Recorder(clock))
            await first.RecordUsageAsync(Tokens(100, 0, cost: 1m));

        // A new instance stands in for a restarted process.
        using var second = Recorder(clock);
        var snapshot = await second.ReadAsync();

        snapshot.Usage.InputTokens.ShouldBe(100);
        snapshot.AccumulatedCost.ShouldBe(1m,
            "a crash-loop must not get a fresh budget each time it restarts");
    }

    [Test]
    public async Task CacheAndReasoningTokens_SurviveANewRecorderInstance()
    {
        var clock = ClockAt(2026, 8, 10);
        var usage = new TokenUsage
        {
            InputTokens = 100,
            OutputTokens = 40,
            ReasoningTokens = 30,
            CachedInputTokens = 60,
            CacheWriteTokens = 20
        };

        using (var first = Recorder(clock))
        {
            await first.RecordUsageAsync(new UsageRecord(usage));
            await first.RecordUsageAsync(new UsageRecord(usage, ModelCost: 0.5m));
        }

        using var second = Recorder(clock);
        var snapshot = await second.ReadAsync();

        snapshot.Usage.ShouldBe(new TokenUsage
        {
            InputTokens = 200,
            OutputTokens = 80,
            ReasoningTokens = 60,
            CachedInputTokens = 120,
            CacheWriteTokens = 40
        });
        snapshot.UncostedUsage.ShouldBe(usage, "only the call with no per-call cost is priced at flat rates");
    }

    [Test]
    public async Task CountsNoProviderReported_ReadBackAsNull()
    {
        using var recorder = Recorder(ClockAt(2026, 8, 10));
        await recorder.RecordUsageAsync(Tokens(100, 20));

        var snapshot = await recorder.ReadAsync();

        snapshot.Usage.CachedInputTokens.ShouldBeNull();
        snapshot.Usage.CacheWriteTokens.ShouldBeNull();
        snapshot.Usage.ReasoningTokens.ShouldBeNull();
    }

    [Test]
    public async Task ReadAsync_InputTotalPastIntMax_PeriodCostDoesNotFallAsCachedReadsArrive()
    {
        using var recorder = Recorder(ClockAt(2026, 8, 10));
        var budget = new BudgetConfig
        {
            MaxCost = 1m,
            CostPer1KInputTokens = 0.01m,
            CostPer1KOutputTokens = 0.03m,
            CostPer1KCachedInputTokens = 0.001m
        };
        await File.WriteAllTextAsync(recorder.CurrentPath(), System.Text.Json.JsonSerializer.Serialize(
            new FileUsageRecorder.PeriodTotals
            {
                BudgetId = "acme-api",
                PeriodFile = Path.GetFileName(recorder.CurrentPath()),
                InputTokens = int.MaxValue + 1_000_000L,
                UncostedInputTokens = int.MaxValue + 1_000_000L,
                CachedInputTokens = 1_000_000,
                UncostedCachedInputTokens = 1_000_000
            }));
        var before = budget.EstimateCost((await recorder.ReadAsync()).UncostedUsage);

        await recorder.RecordUsageAsync(new UsageRecord(new TokenUsage { InputTokens = 500_000, CachedInputTokens = 500_000 }));
        var after = budget.EstimateCost((await recorder.ReadAsync()).UncostedUsage);

        after.ShouldBeGreaterThanOrEqualTo(before);
    }

    [Test]
    public async Task NewPeriod_StartsAtZero_WithNoResetCall()
    {
        var clock = ClockAt(2026, 8, 20);
        using var recorder = Recorder(clock);
        await recorder.RecordUsageAsync(Tokens(100, 0, cost: 5m));

        (await recorder.ReadAsync()).AccumulatedCost.ShouldBe(5m);

        // Roll into September. Nothing is scheduled; the key simply changes.
        clock.SetUtcNow(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));

        var fresh = await recorder.ReadAsync();
        fresh.AccumulatedCost.ShouldBe(0m);
        fresh.Usage.TotalTokens.ShouldBe(0);
    }

    [Test]
    public async Task PreviousPeriod_IsStillOnDisk_AfterRollover()
    {
        var clock = ClockAt(2026, 8, 20);
        using var recorder = Recorder(clock);
        await recorder.RecordUsageAsync(Tokens(100, 0, cost: 5m));
        var augustFile = recorder.CurrentPath();

        clock.SetUtcNow(new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));

        recorder.CurrentPath().ShouldNotBe(augustFile);
        File.Exists(augustFile).ShouldBeTrue("rollover changes the key; it does not delete history");
    }

    [Test]
    public async Task DistinctBudgetIds_DoNotShareATotal()
    {
        var clock = ClockAt(2026, 8, 10);
        using var a = Recorder(clock, "team-a");
        using var b = Recorder(clock, "team-b");

        await a.RecordUsageAsync(Tokens(100, 0, cost: 1m));

        (await b.ReadAsync()).AccumulatedCost.ShouldBe(0m);
        (await a.ReadAsync()).AccumulatedCost.ShouldBe(1m);
    }

    /// <summary>
    /// A BudgetId is a storage key and may contain separators; the file name is derived from a
    /// hash rather than the key, so a key like "../escape" cannot write outside the directory.
    /// </summary>
    [Test]
    public async Task KeysContainingPathCharacters_StayInsideTheDirectory()
    {
        var clock = ClockAt(2026, 8, 10);
        using var recorder = Recorder(clock, "../../escape:me/now");

        await recorder.RecordUsageAsync(Tokens(10, 0, cost: 1m));

        var written = Path.GetFullPath(recorder.CurrentPath());
        written.ShouldStartWith(Path.GetFullPath(_dir));
        Directory.GetFiles(_dir).ShouldHaveSingleItem();
        (await recorder.ReadAsync()).AccumulatedCost.ShouldBe(1m);
    }

    [Test]
    public async Task DifferentKeysThatSanitiseAlike_StillDoNotCollide()
    {
        var clock = ClockAt(2026, 8, 10);
        using var a = Recorder(clock, "acme/api");
        using var b = Recorder(clock, "acme:api");

        await a.RecordUsageAsync(Tokens(10, 0, cost: 1m));

        (await b.ReadAsync()).AccumulatedCost.ShouldBe(0m,
            "the hash disambiguates keys that a naive sanitiser would flatten together");
    }

    [Test]
    public async Task Reset_ClearsOnlyTheCurrentPeriod()
    {
        var clock = ClockAt(2026, 8, 10);
        using var recorder = Recorder(clock);
        await recorder.RecordUsageAsync(Tokens(100, 0, cost: 5m));

        await recorder.ResetAsync();

        (await recorder.ReadAsync()).AccumulatedCost.ShouldBe(0m);
    }

    [Test]
    public async Task ConcurrentRecords_LoseNoUpdates()
    {
        var clock = ClockAt(2026, 8, 10);
        using var recorder = Recorder(clock);

        const int writers = 8, perWriter = 25;
        using var gate = new ManualResetEventSlim(false);

        var tasks = Enumerable.Range(0, writers).Select(_ => Task.Run(async () =>
        {
            gate.Wait();
            for (var i = 0; i < perWriter; i++)
                await recorder.RecordUsageAsync(Tokens(1, 1, cost: 0.01m));
        })).ToArray();

        gate.Set();
        await Task.WhenAll(tasks);

        var snapshot = await recorder.ReadAsync();
        snapshot.Usage.InputTokens.ShouldBe(writers * perWriter);
        snapshot.AccumulatedCost.ShouldBe(writers * perWriter * 0.01m);
    }

    [Test]
    public async Task AnchorDay_IsHonoured()
    {
        // Anchor 15: on 10 August the live period is the one that began 15 July.
        var clock = ClockAt(2026, 8, 10);
        using var recorder = Recorder(clock, anchor: 15);

        recorder.CurrentPath().ShouldEndWith("_2026-07-15.json");

        await recorder.RecordUsageAsync(Tokens(10, 0, cost: 1m));
        clock.SetUtcNow(new DateTimeOffset(2026, 8, 15, 0, 0, 0, TimeSpan.Zero));

        (await recorder.ReadAsync()).AccumulatedCost.ShouldBe(0m, "15 August starts a new period");
    }

    [Test]
    public async Task RecordUsage_PricedTokens_StayOutOfTheUncostedTotal()
    {
        using var recorder = Recorder(ClockAt(2026, 8, 10));
        var call = new TokenUsage { InputTokens = 10, OutputTokens = 5 };

        await recorder.RecordUsageAsync(new UsageRecord(TokenUsage.Zero, 0.25m));
        await recorder.RecordUsageAsync(new UsageRecord(call, Priced: true));

        var snapshot = await recorder.ReadAsync();
        snapshot.Usage.ShouldBe(call);
        snapshot.UncostedUsage.ShouldBe(TokenUsage.Zero);
        snapshot.AccumulatedCost.ShouldBe(0.25m);
    }

    /// <summary>
    /// Once the period's input total passes int.MaxValue the cache counts are left out of a read. A run whose
    /// baseline still had them must not get a negative cache count: with a cache-write rate above the input rate
    /// that priced the run below its input tokens, and past MaxCost without Exceeded.
    /// </summary>
    [Test]
    public async Task RunCost_AfterCacheCountsSaturate_IsNotBelowTheInputRate()
    {
        using var recorder = Recorder(ClockAt(2026, 8, 10));
        await recorder.RecordUsageAsync(new UsageRecord(
            new TokenUsage { InputTokens = 1_000_000_000, CachedInputTokens = 500_000_000, CacheWriteTokens = 500_000_000 }));
        var baseline = await recorder.ReadAsync();
        await recorder.RecordUsageAsync(Tokens(2_000_000_000, 0));

        var budget = BudgetConfig.FromPerMillion(maxCost: 100m, inputPerMillion: 1m, outputPerMillion: 0m) with
        {
            CostPer1KCachedInputTokens = 0.0001m,
            CostPer1KCacheWriteTokens = 0.01m
        };
        var verdict = await new BudgetGate(recorder, baseline, budget).EvaluateAsync(CancellationToken.None);

        var inputs = int.MaxValue - 1_000_000_000;
        verdict.RunTotals.Usage.InputTokens.ShouldBe(inputs);
        verdict.RunCost.ShouldBeGreaterThanOrEqualTo(inputs / 1_000_000m);
        verdict.State.ShouldBe(BudgetState.Exceeded);
    }
}
