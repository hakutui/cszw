namespace LostFlag.Server.Storage;

/// <summary>
/// One ledger grant produced by a character mission. Direct rewards carry
/// zero assortment IDs; rewardType 101 missions expand into one grant per
/// supported Master <c>assortments</c> row, keeping that row's IDs so the
/// client's <c>AssortmentResponseData.assortment_group_id / assortment_id</c>
/// can be filled faithfully.
/// </summary>
internal sealed record CharacterMissionRewardGrant(
    int AnyType,
    long AnyId,
    long AnyNum,
    int AssortmentGroupId,
    int AssortmentId);

/// <summary>
/// A requested mission after the service evaluated it. Achievement is
/// computed before the claim transaction; every counter it reads only grows,
/// so the store only has to guard against paying the same mission twice.
/// </summary>
internal sealed record CharacterMissionClaimCandidate(
    int MissionId,
    long Progress,
    bool IsAchieved,
    IReadOnlyList<CharacterMissionRewardGrant> Grants,
    int UnitId = 0);

internal sealed record CharacterMissionClaimCommand(
    long UserId,
    int UnitId,
    IReadOnlyList<CharacterMissionClaimCandidate> Candidates,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc);

internal enum CharacterMissionClaimStatus
{
    Completed,
    Replayed,
    Conflict,
    OperationInProgress,
    Failed
}

/// <summary>
/// <see cref="ResponseJson"/> is set for Completed and Replayed.
/// <see cref="ErrorCode"/> is set for Failed: <c>mission_reward_already_claimed</c>
/// when something requested is achieved but already paid,
/// <c>mission_not_completed</c> when nothing requested is achieved, and
/// <c>mission_reward_unavailable</c> for a grant the asset ledger cannot hold.
/// </summary>
internal sealed record CharacterMissionClaimResult(
    CharacterMissionClaimStatus Status,
    string? ResponseJson,
    string? ErrorCode);

internal interface ICharacterMissionRewardClaimStore
{
    /// <summary>Mission IDs of <paramref name="unitId"/> already paid to the player.</summary>
    Task<IReadOnlySet<int>> ListClaimedMissionIdsAsync(long userId, int unitId, CancellationToken ct);

    /// <summary>Paid mission IDs grouped by each requested unit, including units with no claims.</summary>
    Task<IReadOnlyDictionary<int, IReadOnlySet<int>>> ListClaimedMissionIdsByUnitAsync(
        long userId, IReadOnlyCollection<int> unitIds, CancellationToken ct);

    /// <summary>
    /// Pays every candidate that is achieved and not yet claimed, in one
    /// transaction under the player's asset lock, and skips the rest (the
    /// client's claim-all sends every mission ID in the tab). The paid subset
    /// is handed to <paramref name="responseFactory"/>; its JSON is stored with
    /// the operation so a replay returns the same body without paying again.
    /// </summary>
    Task<CharacterMissionClaimResult> ClaimAsync(
        CharacterMissionClaimCommand command,
        Func<IReadOnlyList<CharacterMissionClaimCandidate>, PlayerAssetBalances, string> responseFactory,
        CancellationToken ct);
}
