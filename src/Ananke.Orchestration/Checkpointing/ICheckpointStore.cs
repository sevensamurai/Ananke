namespace Ananke.Orchestration.Checkpointing;

/// <summary>
/// Persistent storage for workflow checkpoints, enabling pause-and-resume semantics.
/// </summary>
/// <remarks>
/// <para>
/// Built-in implementations:
/// <list type="bullet">
///   <item><see cref="InMemoryCheckpointStore"/> — tests and single-process scenarios (state lost on restart)</item>
///   <item><see cref="FileCheckpointStore"/> — one JSON file per execution, so a paused run outlives
///   its process. What a workflow is waiting to be told lives in workflow state, so a run that pauses
///   for a person needs this or something like it to survive the wait</item>
///   <item><see cref="KeyValueCheckpointStore"/> — one JSON string per execution in an
///   <c>IKeyValueDataAdapter</c>, expiring with <see cref="Checkpoint{TState}.ExpiresAt"/>; over Redis
///   (<c>AddRedis</c> in <c>Ananke.Redis</c>), for several processes</item>
/// </list>
/// </para>
/// <para>
/// <b>Other stores:</b> implement this interface over SQL or any store that several processes can
/// reach. Key format suggestion: <c>checkpoint:{executionId}</c>. Serialization:
/// <see cref="System.Text.Json.JsonSerializer"/>.
/// </para>
/// </remarks>
public interface ICheckpointStore
{
    /// <summary>Persists or overwrites the checkpoint for the given execution.</summary>
    Task SaveAsync<TState>(Checkpoint<TState> checkpoint, CancellationToken ct = default);

    /// <summary>
    /// Loads the checkpoint for <paramref name="executionId"/>, or <see langword="null"/> if it does
    /// not exist or has expired.
    /// </summary>
    Task<Checkpoint<TState>?> LoadAsync<TState>(string executionId, CancellationToken ct = default);

    /// <summary>Deletes the checkpoint for <paramref name="executionId"/> if it exists.</summary>
    Task DeleteAsync(string executionId, CancellationToken ct = default);

    /// <summary>
    /// Returns <see langword="true"/> if a non-expired checkpoint is stored for <paramref name="executionId"/>. It
    /// answers that a checkpoint is stored, not that it loads: <see cref="LoadAsync{TState}"/> can still fail for one
    /// whose state no longer reads as the type it is asked for, by giving <see langword="null"/>
    /// (<see cref="KeyValueCheckpointStore"/>) or by throwing (<see cref="InMemoryCheckpointStore"/>,
    /// <see cref="FileCheckpointStore"/>).
    /// </summary>
    Task<bool> ExistsAsync(string executionId, CancellationToken ct = default);

    /// <summary>Removes all checkpoints whose <see cref="Checkpoint{TState}.ExpiresAt"/> is in the past.</summary>
    Task CleanupExpiredAsync(CancellationToken ct = default);
}
