namespace LostFlag.Server.Storage;

internal sealed class InMemoryExpeditionStore(
    InMemoryBattleSettlementStore store) : IExpeditionStore
{
    public string ProviderName => store.ProviderName;

    public Task InitializeAsync(CancellationToken cancellationToken) =>
        store.InitializeAsync(cancellationToken);

    public Task<ExpeditionRequestState?> GetAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        store.GetAsync(userId, nowUtc, cancellationToken);

    public Task<IReadOnlyList<ExpeditionRequestState>> ListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        store.ListAsync(userId, nowUtc, cancellationToken);

    public Task<ExpeditionAcceptResult> AcceptAsync(
        ExpeditionAcceptCommand command,
        CancellationToken cancellationToken) =>
        store.AcceptAsync(command, cancellationToken);

    public Task<ExpeditionRequestState?> CheckExpiredAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        store.CheckExpiredAsync(userId, nowUtc, cancellationToken);

    public Task<IReadOnlyList<ExpeditionRequestState>> CheckExpiredListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        bool includePermanentOffer = true) =>
        store.CheckExpiredListAsync(userId, nowUtc, cancellationToken, includePermanentOffer);

    public Task<ExpeditionFinishResult> FinishAsync(
        ExpeditionFinishCommand command,
        CancellationToken cancellationToken) =>
        store.FinishAsync(command, cancellationToken);

    public Task<ExpeditionUseItemsResult> UseItemsAsync(
        ExpeditionUseItemsCommand command,
        CancellationToken cancellationToken) =>
        store.UseItemsAsync(command, cancellationToken);

    public Task<string> DiscardAsync(ExpeditionDiscardCommand command, CancellationToken cancellationToken) =>
        store.DiscardAsync(command, cancellationToken);
}
