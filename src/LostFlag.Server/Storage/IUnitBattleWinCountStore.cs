namespace LostFlag.Server.Storage;

internal interface IUnitBattleWinCountStore
{
    /// <summary>Returns cumulative battle wins by owned unit ID.</summary>
    Task<IReadOnlyDictionary<int, long>> GetAsync(long userId, CancellationToken ct);
}
