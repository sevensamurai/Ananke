using Ananke.Abstractions.Config;

namespace Ananke.Abstractions.Channels;

/// <summary>
/// In-memory <see cref="IChannelReader{M, A}"/> for testing and single-process demos.
/// Pair with <see cref="InMemoryChannelWriter{A}"/> — the writer enqueues directly into
/// the reader's processing pipeline without any network transport.
/// </summary>
/// <typeparam name="M">Message type.</typeparam>
/// <typeparam name="A">Action/transition enum type.</typeparam>
public sealed class InMemoryChannelReader<M, A> : IChannelReader<M, A>
    where M : class
    where A : Enum
{
    private BackgroundProcessor<M, A>? _processor;
    // An int so concurrent disposals claim it atomically; only the first one disposes.
    private int _disposed;

    /// <summary>
    /// Directly enqueue a message with its action into the processing pipeline.
    /// Called by <see cref="InMemoryChannelWriter{A}"/> when linked.
    /// </summary>
    internal ValueTask DeliverAsync(M message, A action)
    {
        if (_processor is null)
            throw new InvalidOperationException("Reader not configured. Call ConfigureAsync first.");
        return _processor.EnqueueAsync(message, action);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    public Task<bool> ConfigureAsync(ChannelConfig config, IBackgroundWorker<M> consumer, A action, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        // Wrap the untyped worker to match the typed-action signature
        var bridge = new BridgeWorker<M, A>(consumer);
        return ConfigureAsync(config, bridge, token);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    public Task<bool> ConfigureAsync(ChannelConfig config, IBackgroundWorker<M> consumer, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var bridge = new BridgeWorker<M, A>(consumer);
        return ConfigureAsync(config, bridge, token);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The reader has been disposed.</exception>
    public async Task<bool> ConfigureAsync(ChannelConfig config, IBackgroundWorker<M, A> consumer, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(consumer);
        // Once disposed, a new processor would be one that nothing disposes.
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        if (_processor is not null)
            await _processor.DisposeAsync().ConfigureAwait(false);

        var processor = new BackgroundProcessor<M, A>(consumer);
        // Held before the disposed flag is read again, so a DisposeAsync that ran while the old
        // processor stopped either disposes this one or is seen here.
        Interlocked.Exchange(ref _processor, processor);
        if (Volatile.Read(ref _disposed) == 1)
        {
            await processor.DisposeAsync().ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(true, this);
        }

        processor.Start(token);

        return true;
    }

    /// <inheritdoc />
    public Task ClearAsync(CancellationToken ct = default)
    {
        if (_processor is not null)
            return _processor.DisposeAsync().AsTask();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    /// Called from the consumer while the loop runs: the reader stays undisposed, so a later call disposes it.
    /// </exception>
    public async ValueTask DisposeAsync()
    {
        // Refused before the reader is claimed, so a concurrent call from outside the loop is never
        // the one that returns without disposing.
        if (Volatile.Read(ref _disposed) == 0)
            _processor?.ThrowIfDisposeOnLoop();
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

        if (_processor is not null)
            await _processor.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Adapts an <see cref="IBackgroundWorker{T}"/> to <see cref="IBackgroundWorker{T, A}"/>
    /// by discarding the action parameter.
    /// </summary>
    private sealed class BridgeWorker<T, TAction>(IBackgroundWorker<T> inner)
        : IBackgroundWorker<T, TAction>
        where TAction : Enum
    {
        public Task HandleAsync(T? item, TAction action, CancellationToken token)
            => inner.HandleAsync(item, token);
    }
}
