namespace LostFlag.Server.Storage;

/// <summary>Reads the per-opponent Koi-Koi progress used by character missions.</summary>
internal interface IKoikoiMissionCountStore
{
    /// <summary>key = opponent unit_id, value = cumulative wins against that opponent</summary>
    Task<IReadOnlyDictionary<int, long>> GetWinCountsAsync(long userId, CancellationToken ct);

    /// <summary>key = opponent unit_id, value = yaku IDs achieved against that opponent</summary>
    Task<IReadOnlyDictionary<int, IReadOnlySet<int>>> GetYakuAsync(long userId, CancellationToken ct);

    /// <summary>
    /// key = opponent unit_id, value = highest mission score including the
    /// actual victory transfer in a finished win. Legacy v1 records retain
    /// their former +30 mission interpretation. Fixed-win skips never contribute.
    /// </summary>
    Task<IReadOnlyDictionary<int, long>> GetBestWinningPointsAsync(long userId, CancellationToken ct);
}
