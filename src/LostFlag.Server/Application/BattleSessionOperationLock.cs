using System.Collections.Concurrent;

namespace LostFlag.Server.Application;

/// <summary>
/// Serializes battle start/finish state transitions for one game session.
/// The compatibility runtime is a single server process, so this small gate
/// keeps ordinary and story-exhibition stores from creating competing active
/// attempts for the same session.
/// </summary>
internal sealed class BattleSessionOperationLock
{
    private readonly ConcurrentDictionary<BattleSessionKey, SemaphoreSlim> gates = new();

    public async Task<T> RunAsync<T>(
        long userId,
        string sessionId,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentNullException.ThrowIfNull(operation);

        var gate = gates.GetOrAdd(new BattleSessionKey(userId, sessionId), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await operation(cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private sealed record BattleSessionKey(long UserId, string SessionId);
}
