using System.Threading.Channels;
using Ananke.Abstractions.Channels;
using Ananke.Abstractions.Config;
using Shouldly;

namespace Ananke.Abstractions.Tests.Channels;

[TestFixture]
public class InMemoryChannelReaderTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public sealed record Message(int Id);

    public enum Op { Go }

    /// <summary>Runs <see cref="Call"/> on each message and keeps what it threw.</summary>
    private sealed class CallingWorker : IBackgroundWorker<Message, Op>
    {
        public Func<Task> Call { get; set; } = () => Task.CompletedTask;
        public TaskCompletionSource<Exception?> Thrown { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Handled;

        public async Task HandleAsync(Message? item, Op action, CancellationToken token)
        {
            Interlocked.Increment(ref Handled);
            try
            {
                await Call().WaitAsync(Timeout, token);
                Thrown.TrySetResult(null);
            }
            catch (Exception ex)
            {
                Thrown.TrySetResult(ex);
            }
        }
    }

    private sealed class UntypedWorker : IBackgroundWorker<Message>
    {
        public Task HandleAsync(Message? item, CancellationToken token) => Task.CompletedTask;
    }

    private static IEnumerable<TestCaseData> ConfigureOverloads()
    {
        yield return new TestCaseData(
            (Func<InMemoryChannelReader<Message, Op>, Task>)(async reader => await reader.ConfigureAsync(new ChannelConfig(), new CallingWorker())))
            .SetName("ConfigureAsync_TypedWorker_AfterDispose_ThrowsAndStartsNoProcessor");
        yield return new TestCaseData(
            (Func<InMemoryChannelReader<Message, Op>, Task>)(async reader => await reader.ConfigureAsync(new ChannelConfig(), new UntypedWorker())))
            .SetName("ConfigureAsync_UntypedWorker_AfterDispose_ThrowsAndStartsNoProcessor");
        yield return new TestCaseData(
            (Func<InMemoryChannelReader<Message, Op>, Task>)(async reader => await reader.ConfigureAsync(new ChannelConfig(), new UntypedWorker(), Op.Go)))
            .SetName("ConfigureAsync_UntypedWorkerWithAction_AfterDispose_ThrowsAndStartsNoProcessor");
    }

    [TestCaseSource(nameof(ConfigureOverloads))]
    public async Task ConfigureAsync_AfterDispose_ThrowsAndStartsNoProcessor(
        Func<InMemoryChannelReader<Message, Op>, Task> configure)
    {
        var reader = new InMemoryChannelReader<Message, Op>();
        await reader.ConfigureAsync(new ChannelConfig(), new CallingWorker());
        await reader.DisposeAsync().AsTask().WaitAsync(Timeout);

        await Should.ThrowAsync<ObjectDisposedException>(() => configure(reader));

        // The disposed processor is still the reader's: nothing new was started to deliver into.
        await Should.ThrowAsync<ChannelClosedException>(
            () => reader.DeliverAsync(new Message(1), Op.Go).AsTask());
    }

    /// <summary>Holds the message it is handling until released, whatever the token says.</summary>
    private sealed class StubbornWorker : IBackgroundWorker<Message, Op>
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task HandleAsync(Message? item, Op action, CancellationToken token)
        {
            Started.TrySetResult();
            await Gate.Task;
        }
    }

    [Test]
    public async Task ConfigureAsync_DisposedWhileReplacingProcessor_ThrowsAndStartsNoProcessor()
    {
        var first = new StubbornWorker();
        var reader = new InMemoryChannelReader<Message, Op>();
        await reader.ConfigureAsync(new ChannelConfig(), first);
        await reader.DeliverAsync(new Message(1), Op.Go);
        await first.Started.Task.WaitAsync(Timeout);

        // Both wait for the first processor's loop, held by its worker.
        var configuring = reader.ConfigureAsync(new ChannelConfig(), new CallingWorker());
        var disposing = reader.DisposeAsync().AsTask();
        first.Gate.SetResult();

        await disposing.WaitAsync(Timeout);
        await Should.ThrowAsync<ObjectDisposedException>(() => configuring.WaitAsync(Timeout));
        await Should.ThrowAsync<ChannelClosedException>(
            () => reader.DeliverAsync(new Message(2), Op.Go).AsTask());
    }

    [Test]
    public async Task ConfigureAsync_Twice_ReplacesProcessorAndDisposeStopsIt()
    {
        var first = new CallingWorker();
        var second = new CallingWorker();
        var reader = new InMemoryChannelReader<Message, Op>();
        await reader.ConfigureAsync(new ChannelConfig(), first);
        await reader.ConfigureAsync(new ChannelConfig(), second);

        await reader.DeliverAsync(new Message(1), Op.Go);
        (await second.Thrown.Task.WaitAsync(Timeout)).ShouldBeNull();
        first.Handled.ShouldBe(0);

        await reader.DisposeAsync().AsTask().WaitAsync(Timeout);
        await Should.ThrowAsync<ChannelClosedException>(
            () => reader.DeliverAsync(new Message(2), Op.Go).AsTask());
    }

    [Test]
    public async Task DisposeAsync_FromItsOwnWorker_LeavesReaderForALaterDispose()
    {
        var worker = new CallingWorker();
        var reader = new InMemoryChannelReader<Message, Op>();
        worker.Call = () => reader.DisposeAsync().AsTask();
        await reader.ConfigureAsync(new ChannelConfig(), worker);

        await reader.DeliverAsync(new Message(1), Op.Go);
        (await worker.Thrown.Task.WaitAsync(Timeout)).ShouldBeOfType<InvalidOperationException>();

        worker.Call = () => Task.CompletedTask;
        await reader.DisposeAsync().AsTask().WaitAsync(Timeout);

        await Should.ThrowAsync<ChannelClosedException>(
            () => reader.DeliverAsync(new Message(2), Op.Go).AsTask());
        worker.Handled.ShouldBe(1);
    }

    [Test]
    public async Task DisposeAsync_CalledTwice_ReturnsAndLeavesReaderClosed()
    {
        var worker = new CallingWorker();
        var reader = new InMemoryChannelReader<Message, Op>();
        await reader.ConfigureAsync(new ChannelConfig(), worker);

        await reader.DisposeAsync().AsTask().WaitAsync(Timeout);
        await reader.DisposeAsync().AsTask().WaitAsync(Timeout);

        await Should.ThrowAsync<ChannelClosedException>(
            () => reader.DeliverAsync(new Message(1), Op.Go).AsTask());
    }
}
