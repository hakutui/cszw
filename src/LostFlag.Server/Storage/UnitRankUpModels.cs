using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal enum UnitRankUpStatus
{
    Completed,
    Replayed,
    Conflict,
    Unauthorized,
    UnitNotOwned,
    InsufficientMaterials,
    RankCapReached,
    UnitStateConflict,
    Unsupported
}

internal sealed record UnitRankUpCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int UnitId,
    int RequestedRank,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    bool IsLegacyOperation,
    int? CatalogMaximumRank,
    UnitRankUpRule? Rule);

internal sealed record UnitRankUpMaterialDebit(
    int AssortmentType,
    int ItemId,
    int Count);

internal sealed record UnitRankUpResult(
    UnitRankUpStatus Status,
    string? StoredResponseJson,
    PlayerUnitRecord? BeforeUnit,
    PlayerUnitRecord? AfterUnit,
    PlayerAssetBalances? BeforeAssets,
    PlayerAssetBalances? AfterAssets,
    UnitRankUpRule? AppliedRule,
    IReadOnlyList<UnitRankUpMaterialDebit>? MaterialDebits);

internal sealed record StoredUnitRankUpOperation(
    string RequestFingerprint,
    string ResponseJson,
    bool IsLegacyOperation,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ReplayUntilUtc,
    UnitRankUpRule Rule,
    IReadOnlyList<UnitRankUpMaterialDebit> MaterialDebits);

internal interface IUnitRankUpStore
{
    Task<UnitRankUpResult> RankUpAsync(
        UnitRankUpCommand command,
        Func<
            UnitRankUpRule,
            IReadOnlyList<PlayerUnitSkillRecord>,
            PlayerUnitRecord,
            PlayerUnitRecord,
            PlayerAssetBalances,
            PlayerAssetBalances,
            string> responseFactory,
        CancellationToken cancellationToken);
}

internal static class UnitRankUpProgressionPolicy
{
    public const string Operation = "unit_rank_up:local/v1";
    public const int ItemAssortmentType = 2201;
    public const int MaxOperationIdLength = 128;

    /// <summary>
    /// Shards a single exchange request may buy. The dearest transition in the
    /// catalog costs 500, so this is loose enough for any real request and still
    /// bounds the value before it reaches the response projection.
    /// </summary>
    public const int MaxExchangeCount = 1000;

    /// <summary>
    /// A unit may be awakened into ranks 2..5. Newly summoned units use the
    /// catalog initial rank; legacy starter records still begin at rank 1.
    /// Both the range check below and the protocol-level refusal in
    /// <c>UnitRankUpFlowService</c> read these, so the bounds live in one place.
    /// </summary>
    public const int MinimumAwakenedRank = 2;

    /// <inheritdoc cref="MinimumAwakenedRank"/>
    public const int MaximumAwakenedRank = 5;

    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(UnitRankUpCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 || command.UnitId <= 0 ||
            command.RequestedRank is < MinimumAwakenedRank or > MaximumAwakenedRank ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            string.IsNullOrWhiteSpace(command.OperationId) ||
            command.OperationId.Length > MaxOperationIdLength ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestedAtUtc == default ||
            command.CatalogMaximumRank is
                < MinimumAwakenedRank or > MaximumAwakenedRank ||
            (command.Rule is not null &&
             (command.Rule.UnitId != command.UnitId ||
              command.Rule.AfterRank != command.RequestedRank ||
              command.Rule.BeforeRank is < 1 or > 4 ||
              command.Rule.AfterRank != command.Rule.BeforeRank + 1 ||
              command.Rule.SegmentItemId <= 0 ||
              command.Rule.CommonMaterialItemId <= 0 ||
              command.Rule.SegmentItemId == command.Rule.CommonMaterialItemId ||
              command.Rule.TotalMaterialCost <= 0)))
        {
            throw new ArgumentException("Invalid unit Rank-up command.", nameof(command));
        }
    }

    public static UnitRankUpStatus TryApply(
        UnitRankUpCommand command,
        PlayerUnitRecord unit,
        out PlayerUnitRecord afterUnit)
    {
        Validate(command);
        ArgumentNullException.ThrowIfNull(unit);
        afterUnit = unit;
        if (unit.UnitId != command.UnitId || unit.UnitRank is < 1 or > 5)
        {
            return UnitRankUpStatus.UnitStateConflict;
        }

        if (command.CatalogMaximumRank is null)
        {
            return UnitRankUpStatus.Unsupported;
        }

        var rule = command.Rule;
        if (rule is null)
        {
            return unit.UnitRank >= command.CatalogMaximumRank.Value
                ? UnitRankUpStatus.RankCapReached
                : UnitRankUpStatus.UnitStateConflict;
        }

        if (rule.UnitId != unit.UnitId ||
            rule.BeforeRank != unit.UnitRank ||
            rule.AfterRank != command.RequestedRank)
        {
            return UnitRankUpStatus.UnitStateConflict;
        }

        afterUnit = unit with { UnitRank = rule.AfterRank };
        return UnitRankUpStatus.Completed;
    }

    public static bool TryAllocateMaterials(
        UnitRankUpRule rule,
        IReadOnlyDictionary<int, long> balances,
        out IReadOnlyList<UnitRankUpMaterialDebit> debits)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(balances);
        var segmentBalance = Math.Max(0, balances.GetValueOrDefault(rule.SegmentItemId));
        var commonBalance = Math.Max(0, balances.GetValueOrDefault(rule.CommonMaterialItemId));
        var segmentCount = checked((int)Math.Min(segmentBalance, rule.TotalMaterialCost));
        var commonCount = rule.TotalMaterialCost - segmentCount;
        if (commonBalance < commonCount)
        {
            debits = [];
            return false;
        }

        var allocated = new List<UnitRankUpMaterialDebit>(2);
        if (segmentCount > 0)
        {
            allocated.Add(new(ItemAssortmentType, rule.SegmentItemId, segmentCount));
        }

        if (commonCount > 0)
        {
            allocated.Add(new(ItemAssortmentType, rule.CommonMaterialItemId, commonCount));
        }

        debits = allocated.OrderBy(debit => debit.ItemId).ToArray();
        return debits.Count > 0 && debits.Sum(debit => debit.Count) == rule.TotalMaterialCost;
    }

    public static string BuildRequestFingerprint(int unitId, int requestedRank) =>
        JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["unit_id"] = unitId,
                ["rank"] = requestedRank
            });

    /// <summary>
    /// The exchange route awakens through the same store call as
    /// <c>unit/rank_up</c> but answers with a different response shape, so its
    /// fingerprint has to differ too. Sharing one would let a client that reused an
    /// operation id across both routes replay the wrong shape back at itself.
    /// </summary>
    public static string BuildExchangeRequestFingerprint(
        int unitId,
        int requestedRank,
        int exchangeCount) =>
        JsonSemanticFingerprint.Compute(
            new JsonObject
            {
                ["route"] = "unit/exchange_rank_up_material",
                ["unit_id"] = unitId,
                ["rank"] = requestedRank,
                ["exchange_num"] = exchangeCount
            });

    public static string BuildLegacyOperationId() =>
        $"legacy-unit-rank-up:{Guid.NewGuid():N}";

    public static string BuildMaterialAssetSourceKey(string operationId, int itemId) =>
        $"{Operation}:{operationId}:material:{itemId}";

    public static string SerializeRuleSnapshot(UnitRankUpRule rule) =>
        BuildRuleNode(rule).ToJsonString();

    public static string BuildRuleFingerprint(UnitRankUpRule rule) =>
        JsonSemanticFingerprint.Compute(BuildRuleNode(rule));

    public static string SerializeMaterialDebits(
        IReadOnlyList<UnitRankUpMaterialDebit> debits) =>
        new JsonArray(
            debits
                .OrderBy(debit => debit.ItemId)
                .Select(
                    debit => (JsonNode)new JsonObject
                    {
                        ["assortment_type"] = debit.AssortmentType,
                        ["item_id"] = debit.ItemId,
                        ["count"] = debit.Count
                    })
                .ToArray())
        .ToJsonString();

    private static JsonObject BuildRuleNode(UnitRankUpRule rule) =>
        new()
        {
            ["revision"] = UnitRankUpCatalog.RevisionId,
            ["source_id"] = rule.SourceId,
            ["unit_id"] = rule.UnitId,
            ["before_rank"] = rule.BeforeRank,
            ["after_rank"] = rule.AfterRank,
            ["segment_item_id"] = rule.SegmentItemId,
            ["common_material_item_id"] = rule.CommonMaterialItemId,
            ["total_material_cost"] = rule.TotalMaterialCost,
            ["equip_slot_num"] = rule.EquipSlotNum,
            ["skill_step_max_level"] = rule.SkillStepMaxLevel,
            ["skill_passive_max_level"] = rule.SkillPassiveMaxLevel,
            ["additional_max_hp"] = rule.AdditionalMaxHp,
            ["additional_attack"] = rule.AdditionalAttack,
            ["additional_defense"] = rule.AdditionalDefense,
            ["additional_ratio"] = rule.AdditionalRatio
        };
}
