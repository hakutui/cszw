namespace LostFlag.Server.Storage;

/// <summary>
/// Keeps an in-memory authenticated mutation and session rotation in one
/// critical section. The PostgreSQL provider gets the same guarantee from a
/// locked player row inside its database transaction.
/// </summary>
internal interface IInMemoryPlayerSessionGate
{
    Task<TResult> ExecuteAuthorizedAsync<TResult>(
        long userId,
        string accessToken,
        string sessionId,
        string deviceUuid,
        Func<PlayerRecord, TResult> onAuthorized,
        Func<TResult> onUnauthorized,
        CancellationToken cancellationToken);
}

/// <summary>
/// Extends the authenticated in-memory gate for mutations that must replace a
/// player snapshot only after their related in-memory transaction has been
/// prepared successfully. Keeping this separate preserves the read-only gate
/// used by existing callers.
/// </summary>
internal interface IInMemoryPlayerMutationSessionGate : IInMemoryPlayerSessionGate
{
    Task<TResult> ExecuteAuthorizedPlayerMutationAsync<TResult>(
        long userId,
        string accessToken,
        string sessionId,
        string deviceUuid,
        Func<PlayerRecord, InMemoryAuthorizedPlayerMutation<TResult>> onAuthorized,
        Func<TResult> onUnauthorized,
        CancellationToken cancellationToken);
}

internal sealed record InMemoryAuthorizedPlayerMutation<TResult>(
    PlayerRecord UpdatedPlayer,
    TResult Result);
