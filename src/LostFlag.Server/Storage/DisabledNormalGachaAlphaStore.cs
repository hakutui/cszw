namespace LostFlag.Server.Storage;

/// <summary>
/// Explicit non-PostgreSQL fallback. Normal Alpha gacha cannot settle without
/// PostgreSQL's transaction, asset lock, and durable replay snapshots.
/// </summary>
internal sealed class DisabledNormalGachaAlphaStore : INormalGachaAlphaStore
{
    public string ProviderName => "Unavailable";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<NormalGachaAlphaSettlementResult> SettleAsync(
        NormalGachaAlphaSettleCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new NormalGachaAlphaSettlementResult(
            NormalGachaAlphaSettlementStatus.Unavailable,
            null,
            null));
    }
}
