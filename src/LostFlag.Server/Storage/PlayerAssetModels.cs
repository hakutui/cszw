using System.Globalization;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

public sealed record PlayerAssetItemBalance(
    long ItemId,
    long Amount);

public sealed record PlayerAssetGrowthEquipmentBalance(
    long EquipmentId,
    int Amount);

public sealed record PlayerAssetRuinBalance(int AssortmentType, long AssetId, long Amount);

public sealed record PlayerAssetBalances(
    long SkillPoints,
    long OrdinaryCoin,
    long FreeCoin,
    IReadOnlyList<PlayerAssetItemBalance> Items)
{
    public IReadOnlyList<PlayerAssetGrowthEquipmentBalance> GrowthEquipments { get; init; } = [];
    public IReadOnlyList<PlayerAssetRuinBalance> RuinAssets { get; init; } = [];
    public long PaidCoin { get; init; }

    /// <summary>
    /// AssortmentTypeID.MinigamePoint (6000) — the Koi-Koi currency, published as
    /// <c>user_minigame_status.minigame_point</c>.
    /// </summary>
    public long MinigamePoint { get; init; }

    /// <summary>
    /// AssortmentTypeID.ConquestPoint (5000) — the expedition currency, published as
    /// <c>user_status.conquest_point</c>. Every expedition rewards it
    /// (expedition_requests.reward_conquest_point), so the settlement needs a real
    /// balance to credit rather than a hard-coded zero.
    /// </summary>
    public long ConquestPoint { get; init; }

    public long RescuePoint { get; init; }
    public long Dust { get; init; }
    public long GachaReductionPoint { get; init; }

    public static PlayerAssetBalances Empty { get; } = new(0, 0, 0, []);
}

public interface IPlayerAssetReader
{
    Task<PlayerAssetBalances> GetAssetsAsync(
        long userId,
        CancellationToken cancellationToken);
}

public sealed record PlayerAssetMutation(
    int AssortmentType,
    long AssetId,
    long Delta);

public sealed record PlayerAssetTransactionCommand(
    long UserId,
    string OperationKey,
    string RequestFingerprint,
    string SourceKind,
    long SourceId,
    IReadOnlyList<PlayerAssetMutation> Mutations,
    string ResponseJson,
    DateTimeOffset CreatedAtUtc)
{
    public Func<PlayerAssetBalances, string>? ResponseFactory { get; init; }

}

public enum PlayerAssetTransactionStatus
{
    Completed,
    Replayed,
    Conflict,
    InsufficientBalance
}

public sealed record PlayerAssetTransactionResult(
    PlayerAssetTransactionStatus Status,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    string? ResponseJson);

public interface IPlayerAssetTransactionStore : IPlayerAssetReader
{
    Task<PlayerAssetTransactionResult> TransactAsync(
        PlayerAssetTransactionCommand command,
        CancellationToken cancellationToken);
}

internal sealed record PlayerAssetLedgerEntry(
    Guid? TicketId,
    long UserId,
    string SourceKey,
    string SourceKind,
    long SourceId,
    int AssortmentType,
    long AssetId,
    long Delta,
    DateTimeOffset CreatedAtUtc);

internal static class PlayerAssetPolicy
{
    public static string CreateResponse(
        PlayerAssetTransactionCommand command, PlayerAssetBalances before, PlayerAssetBalances after)
    {
        if (command.ResponseFactory is null) return command.ResponseJson;
        var response = command.ResponseFactory(after);
        if (string.IsNullOrWhiteSpace(response))
            throw new InvalidOperationException("The asset response factory returned an empty snapshot.");
        if (command.SourceKind == ItemFlowService.SourceKind && command.Mutations.Count == 2)
        {
            var gross = command.Mutations[1].Delta;
            var actual = after.OrdinaryCoin - before.OrdinaryCoin;
            if (gross > actual)
            {
                var receipt = System.Text.Json.Nodes.JsonNode.Parse(response)!.AsObject();
                var coin = receipt["sales"]![0]!;
                coin["any_num"] = actual.ToString(CultureInfo.InvariantCulture);
                coin["discarded_num"] = (gross - actual).ToString(CultureInfo.InvariantCulture);
                return receipt.ToJsonString();
            }
        }
        using var document = System.Text.Json.JsonDocument.Parse(response);
        return response;
    }

    public const int GrowthEquipmentAssortmentType = 2501;

    /// <summary>AssortmentTypeID.MinigamePoint — the Koi-Koi currency.</summary>
    public const int MinigamePointAssortmentType = 6000;

    /// <summary>AssortmentTypeID.ConquestPoint — the expedition currency.</summary>
    public const int ConquestPointAssortmentType = 5000;

    public const int RescuePointAssortmentType = 1040;
    public const int DustAssortmentType = 9000;
    public const int GachaReductionPointAssortmentType = 1050;
    public const int PaidPreciousCoinAssortmentType = 1001;

    private static readonly HashSet<long> GrowthEquipmentIds =
    [
        12_001,
        22_001,
        32_001,
        13_001,
        23_001,
        33_001
    ];

    public static void ValidateTransaction(PlayerAssetTransactionCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.OperationKey) ||
            command.OperationKey.Length > 128 ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            string.IsNullOrWhiteSpace(command.SourceKind) ||
            command.SourceKind.Length > 64 ||
            command.Mutations is not { Count: > 0 } ||
            command.Mutations.Count > (command.SourceKind switch
            {
                "normal_shop_bulk" => 256,
                ItemBulkExchangePolicy.SourceKind => ItemBulkExchangePolicy.MaximumSources + 1,
                _ => 20
            }) ||
            string.IsNullOrWhiteSpace(command.ResponseJson) ||
            command.Mutations.Any(mutation => mutation.Delta == 0) ||
            command.Mutations
                .GroupBy(mutation => (mutation.AssortmentType, mutation.AssetId))
                .Any(group => group.Count() != 1) ||
            command.Mutations.Any(mutation => !IsSupported(
                mutation.AssortmentType,
                mutation.AssetId)))
        {
            throw new ArgumentException("Invalid player asset transaction.", nameof(command));
        }

        if (command.SourceKind == ItemBulkExchangePolicy.SourceKind &&
            (command.Mutations.Count < 2 || command.Mutations.Any(m => m.AssortmentType != 2201) ||
             command.Mutations.Count(m => m.AssetId == UnitRankUpCatalog.CommonMaterialItemId && m.Delta > 0) != 1 ||
             command.Mutations.Any(m => m.AssetId != UnitRankUpCatalog.CommonMaterialItemId && m.Delta >= 0) ||
             command.Mutations.Any(m => m.Delta < -int.MaxValue || m.Delta > int.MaxValue) ||
             command.Mutations.Sum(m => m.Delta) != 0))
            throw new ArgumentException("Bulk exchange must conserve exclusive materials into common material.", nameof(command));

        try
        {
            using var _ = System.Text.Json.JsonDocument.Parse(command.ResponseJson);
        }
        catch (System.Text.Json.JsonException exception)
        {
            throw new ArgumentException(
                "The player asset response snapshot must be valid JSON.",
                nameof(command),
                exception);
        }
    }

    // Apply only to sale proceeds. Never reduce a balance earned above the cap.
    internal static long SaleCredit(long balance, long gross, long cap) =>
        balance >= cap ? 0 : Math.Min(gross, cap - balance);

    internal static IReadOnlyList<PlayerAssetMutation> SaleMutations(
        PlayerAssetBalances before, IReadOnlyList<PlayerAssetMutation> requested)
    {
        var actual = new List<PlayerAssetMutation>(requested.Count);
        foreach (var change in requested)
        {
            var delta = change.Delta;
            if (delta > 0 && change.AssetId == 0)
            {
                if (change.AssortmentType == ItemSaleCatalog.OrdinaryCoinAssortmentType)
                    delta = SaleCredit(before.OrdinaryCoin, delta, NativeHoldingCapGameSettingsProjectionPolicy.MaxNumOrdinaryCoin);
                else if (change.AssortmentType == DustAssortmentType)
                    delta = SaleCredit(before.Dust, delta, NativeHoldingCapGameSettingsProjectionPolicy.MaxNumPointCurrency);
            }
            // A full wallet still permits the sale, but zero is not a ledger entry.
            if (delta != 0) actual.Add(delta == change.Delta ? change : change with { Delta = delta });
        }
        return actual;
    }

    public static IReadOnlyList<PlayerAssetMutation> ResolveMutations(
        PlayerAssetTransactionCommand command, PlayerAssetBalances before)
    {
        if (command.SourceKind is ItemFlowService.SourceKind or PlayerEquipmentSalePolicy.SourceKind)
            return SaleMutations(before, command.Mutations);
        return command.Mutations;
    }

    public static bool IsAssetized(
        BattleRewardLedgerEntry entry,
        MainlineStageLedgerCatalog? mainlineStageLedger = null,
        EventBattleCombatSnapshot? eventCombatSnapshot = null)
    {
        var canonicalKind = MainlineChapterBatchClearPolicy.CanonicalSourceKind(entry.SourceKind);
        if (canonicalKind != entry.SourceKind)
        {
            if (!string.Equals(entry.SourceKind, $"batch_{canonicalKind}:{entry.StageId}",
                    StringComparison.Ordinal) ||
                !MainlineChapterBatchClearPolicy.GetLedger(mainlineStageLedger)
                    .TryGetCompleteStage(entry.StageId, out var linked) || linked is null) return false;
            return canonicalKind == "mission"
                ? linked.StageMissions.Any(slot => slot.Mission is { } mission &&
                    mission.MissionId == entry.SourceId && mission.RewardType == entry.AssortmentType &&
                    mission.RewardId == entry.AssetId && mission.RewardNum == entry.Amount)
                : entry.SourceId == entry.StageId &&
                    linked.StageMissionCompleteReward.RewardType == entry.AssortmentType &&
                    linked.StageMissionCompleteReward.RewardId == entry.AssetId &&
                    linked.StageMissionCompleteReward.RewardNum == entry.Amount;
        }
        if ((entry.SourceKind is "mission" or "mission_all") &&
            eventCombatSnapshot is { MissionRewards: not null })
            return EventBattleCombatSnapshotPolicy.IsMissionReward(entry, eventCombatSnapshot);
        return entry switch
        {
            {
                SourceKind: "stage",
                AssortmentType: FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                AssetId: 0
            } when IsExpectedStageSkillPoint(entry, mainlineStageLedger) => true,
            {
                SourceKind: "mission",
                SourceId: FirstNormalStageSettlementPolicy.VictoryMissionId,
                AssortmentType: FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                AssetId: 0,
                Amount: FirstNormalStageSettlementPolicy.VictoryMissionRewardAmount
            } when IsRewardStage(entry.StageId) => true,
            {
                SourceKind: "mission",
                SourceId: FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId,
                AssortmentType: FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType,
                AssetId: 0,
                Amount: FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionRewardAmount
            } when IsRewardStage(entry.StageId) => true,
            {
                SourceKind: "mission",
                SourceId: FirstNormalStageSettlementPolicy.FourSurvivorsMissionId,
                AssortmentType: FirstNormalStageSettlementPolicy.ItemAssortmentType,
                AssetId: FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardItemId,
                Amount: FirstNormalStageSettlementPolicy.FourSurvivorsMissionRewardAmount
            } when IsRewardStage(entry.StageId) => true,
            {
                SourceKind: "mission_all",
                AssortmentType: FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType,
                AssetId: 0,
                Amount: FirstNormalStageSettlementPolicy.AllMissionsRewardAmount
            } when IsRewardStage(entry.StageId) && entry.SourceId == entry.StageId => true,
            _ => false
        };
    }

    public static PlayerAssetLedgerEntry ToAssetLedgerEntry(
        BattleRewardLedgerEntry entry,
        MainlineStageLedgerCatalog? mainlineStageLedger = null,
        EventBattleCombatSnapshot? eventCombatSnapshot = null)
    {
        if (!IsAssetized(entry, mainlineStageLedger, eventCombatSnapshot))
        {
            throw new ArgumentOutOfRangeException(
                nameof(entry),
                "The reward intent is not an approved player asset grant.");
        }

        return new PlayerAssetLedgerEntry(
            entry.TicketId,
            entry.UserId,
            BuildSourceKey(entry),
            entry.SourceKind,
            entry.SourceId,
            entry.AssortmentType,
            entry.AssetId,
            entry.Amount,
            entry.CreatedAtUtc);
    }

    public static IReadOnlyList<PlayerAssetLedgerEntry> ToOrdinaryBattleDropLedgerEntries(
        Guid ticketId,
        long userId,
        OrdinaryBattleDropSnapshot? snapshot,
        DateTimeOffset createdAtUtc)
    {
        if (snapshot is null)
        {
            return [];
        }

        if (ticketId == Guid.Empty || userId <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(ticketId),
                "Ordinary battle drops require a valid ticket and player.");
        }

        var entries = new List<PlayerAssetLedgerEntry>();
        var ordinals = new HashSet<int>();
        foreach (var grant in snapshot.Grants)
        {
            if (grant.Ordinal <= 0 ||
                grant.BoxId <= 0 ||
                grant.ElementId <= 0 ||
                grant.AnyNum <= 0 ||
                !ordinals.Add(grant.Ordinal))
            {
                throw new InvalidOperationException(
                    "The ordinary battle drop snapshot contains an invalid grant identity.");
            }

            if (grant.AnyType == 2202)
            {
                continue;
            }

            if (!IsSupported(grant.AnyType, grant.AnyId))
            {
                throw new InvalidOperationException(
                    $"Unsupported ordinary battle drop {grant.AnyType}/{grant.AnyId}.");
            }

            entries.Add(new PlayerAssetLedgerEntry(
                ticketId,
                userId,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"battle:{ticketId:D}:drop:{grant.Ordinal}:{grant.BoxId}:{grant.ElementId}"),
                "drop",
                grant.BoxId,
                grant.AnyType,
                grant.AnyId,
                grant.AnyNum,
                createdAtUtc));
        }

        return entries;
    }

    public static PlayerAssetBalances Apply(
        PlayerAssetBalances before,
        IEnumerable<PlayerAssetLedgerEntry> grants)
        => ApplyMutations(
            before,
            grants.Select(grant => new PlayerAssetMutation(
                grant.AssortmentType,
                grant.AssetId,
                grant.Delta)),
            requirePositive: true);

    public static PlayerAssetBalances ApplyMutations(
        PlayerAssetBalances before,
        IEnumerable<PlayerAssetMutation> mutations,
        bool requirePositive = false)
    {
        var skillPoints = before.SkillPoints;
        var ordinaryCoin = before.OrdinaryCoin;
        var freeCoin = before.FreeCoin;
        var paidCoin = before.PaidCoin;
        var items = before.Items
            .GroupBy(item => item.ItemId)
            .ToDictionary(
                group => group.Key,
                group => group.Sum(item => item.Amount));
        var growthEquipments = before.GrowthEquipments
            .GroupBy(equipment => equipment.EquipmentId)
            .ToDictionary(
                group => group.Key,
                group => group.Sum(equipment => (long)equipment.Amount));
        var ruinAssets = before.RuinAssets.ToDictionary(a => (a.AssortmentType, a.AssetId), a => a.Amount);
        var minigamePoint = before.MinigamePoint;
        var conquestPoint = before.ConquestPoint;
        var rescuePoint = before.RescuePoint;
        var dust = before.Dust;
        var gachaReductionPoint = before.GachaReductionPoint;

        foreach (var mutation in mutations)
        {
            if (mutation.Delta == 0 || requirePositive && mutation.Delta < 0)
            {
                throw new InvalidOperationException(
                    requirePositive
                        ? "Player asset grants must be positive."
                        : "Player asset mutations must be non-zero.");
            }

            checked
            {
                switch (mutation.AssortmentType)
                {
                    case FirstNormalStageSettlementPolicy.SkillPointAssortmentType when mutation.AssetId == 0:
                        skillPoints += mutation.Delta;
                        break;
                    case FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType when mutation.AssetId == 0:
                        ordinaryCoin += mutation.Delta;
                        break;
                    case FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType when mutation.AssetId == 0:
                        freeCoin += mutation.Delta;
                        break;
                    case PaidPreciousCoinAssortmentType when mutation.AssetId == 0:
                        paidCoin += mutation.Delta;
                        break;
                    case FirstNormalStageSettlementPolicy.ItemAssortmentType:
                        items[mutation.AssetId] =
                            items.GetValueOrDefault(mutation.AssetId) + mutation.Delta;
                        break;
                    case GrowthEquipmentAssortmentType
                        when GrowthEquipmentIds.Contains(mutation.AssetId):
                        growthEquipments[mutation.AssetId] =
                            growthEquipments.GetValueOrDefault(mutation.AssetId) + mutation.Delta;
                        break;
                    case MinigamePointAssortmentType when mutation.AssetId == 0:
                        minigamePoint += mutation.Delta;
                        break;
                    case ConquestPointAssortmentType when mutation.AssetId == 0:
                        conquestPoint += mutation.Delta;
                        break;
                    case RescuePointAssortmentType when mutation.AssetId == 0:
                        rescuePoint += mutation.Delta;
                        break;
                    case DustAssortmentType when mutation.AssetId == 0:
                        dust += mutation.Delta;
                        break;
                    case GachaReductionPointAssortmentType when mutation.AssetId == 0:
                        gachaReductionPoint += mutation.Delta;
                        break;
                    case 10000 or 10101 or 10201 or 2601 or 2602 when IsSupported(mutation.AssortmentType, mutation.AssetId):
                        var key = (mutation.AssortmentType, mutation.AssetId);
                        ruinAssets[key] = ruinAssets.GetValueOrDefault(key) + mutation.Delta;
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"Unsupported player asset {mutation.AssortmentType}/{mutation.AssetId}.");
                }
            }
        }

        if (skillPoints < 0 || ordinaryCoin < 0 || freeCoin < 0 || paidCoin < 0 || minigamePoint < 0 || conquestPoint < 0 || rescuePoint is < 0 or > int.MaxValue || dust is < 0 or > int.MaxValue ||
            gachaReductionPoint is < 0 or > int.MaxValue || items.Values.Any(amount => amount < 0) ||
            growthEquipments.Values.Any(amount => amount is < 0 or > int.MaxValue) ||
            ruinAssets.Values.Any(amount => amount is < 0 or > int.MaxValue))
        {
            throw new InvalidOperationException(
                "Player asset balances cannot become negative or exceed their supported limit.");
        }

        return new PlayerAssetBalances(
            skillPoints,
            ordinaryCoin,
            freeCoin,
            items
                .Where(item => item.Value > 0)
                .OrderBy(item => item.Key)
                .Select(item => new PlayerAssetItemBalance(item.Key, item.Value))
                .ToArray())
        {
            PaidCoin = paidCoin,
            RuinAssets = ruinAssets.Where(a => a.Value > 0).OrderBy(a => a.Key.AssortmentType).ThenBy(a => a.Key.AssetId)
                .Select(a => new PlayerAssetRuinBalance(a.Key.AssortmentType, a.Key.AssetId, a.Value)).ToArray(),
            MinigamePoint = minigamePoint,
            ConquestPoint = conquestPoint,
            RescuePoint = rescuePoint,
            Dust = dust,
            GachaReductionPoint = gachaReductionPoint,
            GrowthEquipments = growthEquipments
                .OrderBy(equipment => equipment.Key)
                .Select(equipment => new PlayerAssetGrowthEquipmentBalance(
                    equipment.Key,
                    checked((int)equipment.Value)))
                .ToArray()
        };
    }

    private static string BuildSourceKey(BattleRewardLedgerEntry entry) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"battle:{entry.TicketId:D}:{entry.SourceKind}:{entry.SourceId}:{entry.AssortmentType}:{entry.AssetId}");

    private static bool IsRewardStage(int stageId) =>
        MainlineReleaseCatalog.IsManagedStage(stageId) ||
        BattleSettlementStagePolicy.IsEventStage(stageId);

    internal static bool IsSupported(int assortmentType, long assetId) =>
        assortmentType switch
        {
            FirstNormalStageSettlementPolicy.SkillPointAssortmentType => assetId == 0,
            FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType => assetId == 0,
            FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType => assetId == 0,
            PaidPreciousCoinAssortmentType => assetId == 0,
            FirstNormalStageSettlementPolicy.ItemAssortmentType => assetId > 0,
            GrowthEquipmentAssortmentType => GrowthEquipmentIds.Contains(assetId),
            MinigamePointAssortmentType => assetId == 0,
            ConquestPointAssortmentType => assetId == 0,
            RescuePointAssortmentType => assetId == 0,
            DustAssortmentType => assetId == 0,
            GachaReductionPointAssortmentType => assetId == 0,
            10000 => assetId == 0,
            // 2601 Synonym only ever comes from opening a treasure, so it stayed out of this
            // list for as long as /treasure/open was a compatibility boundary. Ruin drops grant
            // 2602 (the same synonym plus its slot unlock item) instead.
            10101 or 10201 or 2601 or 2602 => assetId > 0,
            _ => false
        };

    private static bool IsExpectedStageSkillPoint(
        BattleRewardLedgerEntry entry,
        MainlineStageLedgerCatalog? mainlineStageLedger)
    {
        if (entry.SourceId != entry.StageId)
        {
            return false;
        }

        if (MainlineReleaseCatalog.IsManagedStage(entry.StageId) &&
            mainlineStageLedger is not null &&
            mainlineStageLedger.TryGetCompleteStage(entry.StageId, out var ledgerStage) &&
            ledgerStage is not null)
        {
            return entry.Amount == ledgerStage.Rewards.SkillPoint;
        }

        return entry.Amount == entry.StageId switch
        {
            FirstNormalStageSettlementPolicy.StageId =>
                FirstNormalStageSettlementPolicy.SkillPoints,
            SecondNormalStageSettlementPolicy.StageId =>
                SecondNormalStageSettlementPolicy.SkillPoints,
            ThirdNormalStageSettlementPolicy.StageId =>
                ThirdNormalStageSettlementPolicy.SkillPoints,
            FourthNormalStageSettlementPolicy.StageId =>
                FourthNormalStageSettlementPolicy.SkillPoints,
            FifthNormalStageSettlementPolicy.StageId =>
                FifthNormalStageSettlementPolicy.SkillPoints,
            SixthNormalStageSettlementPolicy.StageId =>
                SixthNormalStageSettlementPolicy.SkillPoints,
            SeventhNormalStageSettlementPolicy.StageId =>
                SeventhNormalStageSettlementPolicy.SkillPoints,
            EighthNormalStageSettlementPolicy.StageId =>
                EighthNormalStageSettlementPolicy.SkillPoints,
            NinthNormalStageSettlementPolicy.StageId =>
                NinthNormalStageSettlementPolicy.SkillPoints,
            TenthNormalStageSettlementPolicy.StageId =>
                TenthNormalStageSettlementPolicy.SkillPoints,
            EleventhNormalStageSettlementPolicy.StageId =>
                EleventhNormalStageSettlementPolicy.SkillPoints,
            Q205NormalStageSettlementPolicy.StageId =>
                Q205NormalStageSettlementPolicy.SkillPoints,
            Q206NormalStageSettlementPolicy.StageId =>
                Q206NormalStageSettlementPolicy.SkillPoints,
            Q207NormalStageSettlementPolicy.StageId =>
                Q207NormalStageSettlementPolicy.SkillPoints,
            Q208NormalStageSettlementPolicy.StageId =>
                Q208NormalStageSettlementPolicy.SkillPoints,
            Q301NormalStageSettlementPolicy.StageId =>
                Q301NormalStageSettlementPolicy.SkillPoints,
            Q302NormalStageSettlementPolicy.StageId =>
                Q302NormalStageSettlementPolicy.SkillPoints,
            _ when BattleSettlementStagePolicy.IsEventStage(entry.StageId) => 10,
            _ => -1
        };
    }
}
