namespace LostFlag.Server.Storage;

internal static class PermanentExpeditionPolicy
{
    public const int ExpeditionId = 1;
    public const int EventId = 0;
    public const int RequestId = 1;
    public const int Position = 1;
    public const int DurationSeconds = 10_800;
    public const int RecommendedStrength = 388;
    public const int MaxParticipants = 5;
    public const int RewardOrdinaryCoin = 200;
    public const int RewardItemId = 4_000_201;
    public const int RewardItemAmount = 1;

    // expedition_requests row 1 rewards three currencies, not one. Only
    // reward_ordinary_coin had been transcribed, so every settlement credited
    // the coins and silently dropped the unit EXP and the conquest points.
    public const int RewardUnitExp = 26;
    public const int RewardConquestPoint = 300;

    // Local protocol availability horizon, not an original-server value or trip deadline.
    public static readonly DateTimeOffset LocalProtocolAvailabilityHorizonUtc =
        new(2050, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static long ResolveAuthId(long userId) =>
        userId is >= 1 and <= int.MaxValue ? userId : ExpeditionId;
}

internal static class ExpeditionRequestCompatibilityPolicy
{
    public const string Revision = "expedition-request-local/v2";
    public const int FirstRequestId = 1;
    public const int LastRequestId = 28;
    public const int FourStarFirstRequestId = 25;
    public const int FourStarLastRequestId = 28;
    public const int EventFirstRequestId = 50010;
    public const int EventLastRequestId = 50018;
    public const int FourStarDurationSeconds = 43_200;
    public const int FourStarRecommendedStrength = 56_000;

    public static bool IsSupported(int requestId) =>
        requestId is >= FirstRequestId and <= LastRequestId ||
        requestId is >= EventFirstRequestId and <= EventLastRequestId;

    private sealed record Terms(int DurationSeconds, int RecommendedStrength);
    private static readonly Lazy<Dictionary<int, Terms>> TermsByRequest = new(() =>
        CatalogInput.Read<Dictionary<int, Terms>>("expedition-terms"));
    private static Terms Resolve(int id) =>
        IsSupported(id) && TermsByRequest.Value.TryGetValue(id, out var terms) &&
        terms.DurationSeconds > 0 && terms.RecommendedStrength > 0 ? terms :
            throw new InvalidOperationException("Missing expedition terms.");
    public static int ResolveDurationSeconds(int requestId) => Resolve(requestId).DurationSeconds;
    public static int ResolveRecommendedStrength(int requestId) => Resolve(requestId).RecommendedStrength;
}

internal enum ExpeditionLifecycleStatus
{
    Before = 20,
    Running = 30,
    Discarded = 40,
    Claimable = 50,
    Claimed = 60
}

internal sealed record ExpeditionRequestState(
    long UserId,
    long AuthId,
    Guid RunId,
    string RequestRevision,
    string? RewardRevision,
    ExpeditionLifecycleStatus Status,
    int Position,
    int EventId,
    int RequestId,
    int DeckId,
    long Strength,
    DateTimeOffset OrderAvailableAtUtc,
    DateTimeOffset ReceivedAtUtc,
    DateTimeOffset EndAtUtc,
    int DurationSeconds,
    int ReducedTime,
    bool IsExpired,
    string DeckJson,
    string? AcceptFingerprint,
    string? FinishFingerprint,
    string? FinishResponseJson,
    Guid? SourceTicketId = null,
    int? SourceDropOrdinal = null,
    long? DrawingItemId = null,
    string? MercenaryJson = null)
{
    public Guid? ActivityDeploymentId { get; init; }
    public Guid? SourceMissionClaimId { get; init; }
    public long? SourceExpeditionAuthId { get; init; }
    public string? SourceSpecializedRewardKey { get; init; }
}

internal sealed record ExpeditionAcceptCommand(
    long UserId,
    long AuthId,
    int DeckId,
    string DeckJson,
    string RequestFingerprint,
    string RewardRevision,
    DateTimeOffset AcceptedAtUtc)
{
    public FriendSession? NativeSession { get; init; }
    public IReadOnlyList<PlayerDeckRecord> NativeDeckUpdates { get; init; } = [];
    public ExpeditionMercenarySelection? Mercenary { get; init; }
}

internal sealed record ExpeditionFinishCommand(
    long UserId,
    long AuthId,
    string RequestFingerprint,
    string RewardRevision,
    DateTimeOffset FinishedAtUtc,
    Func<ExpeditionSettlementOutcome, string> ResponseFactory);

internal sealed record ExpeditionSettlementOutcome(
    ExpeditionRequestState State,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    IReadOnlyList<PlayerAssetLedgerEntry> Grants,
    IReadOnlyList<ExpeditionRequestState> RemainingRequests)
{
    public int SuccessType { get; init; } = 1;
    /// <summary>
    /// The dispatched party as it stood before and after the EXP credit. Empty when the
    /// store settled without a growth catalog, in which case the caller projects the
    /// session roster unchanged rather than inventing growth it never persisted.
    /// </summary>
    public IReadOnlyList<PlayerUnitRecord> BeforeUnits { get; init; } = [];

    public IReadOnlyList<PlayerUnitRecord> AfterUnits { get; init; } = [];

    /// <summary>EXP actually credited to each party member, already clamped by the level cap.</summary>
    public int CreditedUnitExp { get; init; }
    public int BoostUnitExp { get; init; }
    public IReadOnlyList<RedWhiteExpeditionRewards.Reward> ExtraRewards { get; init; } = [];
    public BattleEventPointSettlement? EventPoints { get; init; }
    public bool EventPointsDiscarded { get; init; }
}

internal sealed record ExpeditionAcceptResult(
    ExpeditionRequestState State,
    bool Replayed);

internal sealed record ExpeditionFinishResult(
    ExpeditionRequestState State,
    bool Replayed,
    string ResponseJson);

internal sealed record ExpeditionItemUseSelection(
    long AuthId,
    long ItemId,
    int Amount);

internal sealed record ExpeditionUseItemsCommand(
    long UserId,
    IReadOnlyList<ExpeditionItemUseSelection> Items,
    string? ClientOperationId,
    string RequestFingerprint,
    DateTimeOffset UsedAtUtc,
    Func<ExpeditionItemUseOutcome, string> ResponseFactory);

internal sealed record ExpeditionItemUseOutcome(
    IReadOnlyList<ExpeditionRequestState> Requests,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets);

internal sealed record ExpeditionUseItemsResult(
    string ResponseJson,
    bool Replayed);

internal sealed record ExpeditionAssetSettlement(
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    IReadOnlyList<PlayerAssetLedgerEntry> Grants,
    string ResponseJson);

internal sealed class ExpeditionStateException(
    string code,
    string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal interface IExpeditionStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<ExpeditionRequestState?> GetAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ExpeditionRequestState>> ListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<ExpeditionAcceptResult> AcceptAsync(
        ExpeditionAcceptCommand command,
        CancellationToken cancellationToken);

    Task<ExpeditionRequestState?> CheckExpiredAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<ExpeditionRequestState>> CheckExpiredListAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        bool includePermanentOffer = true);

    Task<ExpeditionFinishResult> FinishAsync(
        ExpeditionFinishCommand command,
        CancellationToken cancellationToken);

    Task<ExpeditionUseItemsResult> UseItemsAsync(
        ExpeditionUseItemsCommand command,
        CancellationToken cancellationToken);

    Task<string> DiscardAsync(ExpeditionDiscardCommand command, CancellationToken cancellationToken);
}

internal static class PermanentExpeditionRewardPolicy
{
    public const string RewardComponentRevision = "expedition-permanent/v1";
    private static readonly Lazy<Dictionary<int, ExpeditionFixedReward>> Rewards = new(() =>
        CatalogInput.Read<Dictionary<int, ExpeditionFixedReward>>("expedition-rewards"));

    public static void RequireAvailableRevision(string? revision)
    {
        if (string.IsNullOrWhiteSpace(revision))
        {
            throw new ExpeditionStateException(
                "expedition_reward_revision_unavailable",
                "The reward revision for this expedition is not available.");
        }
    }

    public static void RequireMatchingRevision(
        string? storedRevision,
        string currentRevision)
    {
        RequireAvailableRevision(storedRevision);
        if (!string.Equals(storedRevision, currentRevision, StringComparison.Ordinal))
        {
            throw new ExpeditionStateException(
                "expedition_reward_revision_unavailable",
                "The reward revision stored for this expedition is not available.");
        }
    }

    public static ExpeditionFixedReward ResolveFixedReward(
        int requestId = PermanentExpeditionPolicy.RequestId) =>
        Rewards.Value.TryGetValue(requestId, out var row) ? row :
            throw new InvalidOperationException("Unknown expedition reward.");

    public static IReadOnlyList<PlayerAssetLedgerEntry> CreateGrants(
        long userId,
        Guid runId,
        DateTimeOffset createdAtUtc,
        int requestId = PermanentExpeditionPolicy.RequestId)
    {
        var reward = ResolveFixedReward(requestId);
        var ledgerSourceId = requestId <
            ExpeditionRequestCompatibilityPolicy.FourStarFirstRequestId
                ? PermanentExpeditionPolicy.RequestId
                : requestId;
        return
        [
            new PlayerAssetLedgerEntry(
                null,
                userId,
                $"expedition:{runId:D}:coin",
                "expedition",
                ledgerSourceId,
                FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                0,
                reward.OrdinaryCoin,
                createdAtUtc),
            new PlayerAssetLedgerEntry(
                null,
                userId,
                $"expedition:{runId:D}:item:{reward.ItemId}",
                "expedition",
                ledgerSourceId,
                FirstNormalStageSettlementPolicy.ItemAssortmentType,
                reward.ItemId,
                reward.ItemAmount,
                createdAtUtc),
            // reward_conquest_point. Without this entry the settlement would publish
            // a reward on the result screen while the balance never moved.
            new PlayerAssetLedgerEntry(
                null,
                userId,
                $"expedition:{runId:D}:conquest_point",
                "expedition",
                ledgerSourceId,
                PlayerAssetPolicy.ConquestPointAssortmentType,
                0,
                reward.ConquestPoint,
                createdAtUtc)
        ];
    }
}

internal readonly record struct ExpeditionFixedReward(
    int OrdinaryCoin,
    int UnitExp,
    int ConquestPoint,
    int ItemId,
    int ItemAmount);
