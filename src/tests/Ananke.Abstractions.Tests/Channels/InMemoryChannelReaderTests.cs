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
