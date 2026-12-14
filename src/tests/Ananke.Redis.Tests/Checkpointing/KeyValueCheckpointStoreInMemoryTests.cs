using Ananke.Abstractions.Distributed;
using Ananke.Orchestration.Checkpointing;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Ananke.Redis.Tests.Checkpointing;

/// <summary>
/// The <see cref="KeyValueCheckpointStore"/> contract over <see cref="InMemoryDistributedLock"/>, with a clock of its
/// own.
/// </summary>
[TestFixture]
public sealed class KeyValueCheckpointStoreInMemoryTests : KeyValueCheckpointStoreContractTests
{
    private readonly FakeTimeProvider _adapterClock = new(DateTimeOffset.UtcNow);
    private InMemoryDistributedLock? _adapter;

    protected override IKeyValueDataAdapter Adapter => _adapter ??= new InMemoryDistributedLock(_adapterClock);

    [OneTimeTearDown]
    public async Task DisposeAsync()
    {
        if (_adapter is not null)
            await _adapter.DisposeAsync();
    }

    [Test]
    public async Task HasExpiryAsync_KeyWithExpiry_LeavesTheAdaptersClockWhereItWas()
    {
        var before = _adapterClock.GetUtcNow();
        await Adapter.SetValueAsync("test:clock", "value", TimeSpan.FromMinutes(5));

        (await HasExpiryAsync("test:clock")).ShouldBeTrue();

        _adapterClock.GetUtcNow().ShouldBe(before);
    }

    /// <summary>
    /// Looks a century on: a key with an expiry is gone then, one without is still there. The adapter's clock is put
    /// back afterwards, so later writes take their expiry from the time the fixture started with; a key with an
    /// expiry is removed by the look.
    /// </summary>
    protected override async Task<bool> HasExpiryAsync(string key)
    {
        if (!await Adapter.ExistsAsync(key))
            return false;
        var now = _adapterClock.GetUtcNow();
        _adapterClock.AdjustTime(now.AddDays(36_500));
        try
        {
            return !await Adapter.ExistsAsync(key);
        }
        finally
        {
            _adapterClock.AdjustTime(now);
        }
    }
}
