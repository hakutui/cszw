using System.Collections.ObjectModel;
using System.Security.Cryptography;

namespace LostFlag.Server.Application;

public interface IOrdinaryBattleDropRandomSource
{
    int GetInt32(int exclusiveUpperBound);
}

internal sealed class CryptographicOrdinaryBattleDropRandomSource :
    IOrdinaryBattleDropRandomSource
{
    public int GetInt32(int exclusiveUpperBound) =>
        RandomNumberGenerator.GetInt32(exclusiveUpperBound);
}

/// <summary>
/// Versioned local selection policy over the immutable 7.4.0 ordinary-drop
/// Master. Unity still owns battle execution; this service only freezes the
/// eventual server-side grants when the battle ticket is created.
/// </summary>
public sealed class OrdinaryBattleDropRollService(
    OrdinaryMainlineDropCatalog catalog,
    IOrdinaryBattleDropRandomSource random)
{
    /// <summary>
    /// Whether the ordinary-drop Master carries this stage. The Master mirrors the whole
    /// published mainline scope, so this holds for every published stage; the check is
    /// kept so a stage published ahead of its drop rows grants no items rather than
    /// failing the battle.
    /// </summary>
    public bool CanRoll(int stageId) => catalog.TryGetStage(stageId, out _);

    public OrdinaryBattleDropSnapshot Roll(int stageId) => Roll(stageId, []);

    internal OrdinaryBattleDropSnapshot Roll(int stageId, IReadOnlyList<BattleDeckPositionSnapshot> deck)
    {
        if (!catalog.TryGetStage(stageId, out _))
        {
            throw new ArgumentOutOfRangeException(
                nameof(stageId),
                stageId,
                "The stage is absent from the approved ordinary-drop Master.");
        }

        var grants = new List<OrdinaryBattleDropGrant>();
        foreach (var box in catalog.GetBoxesForStage(stageId))
        {
            var probabilityRoll = Next(10_000);
            if (probabilityRoll >= box.Probability)
            {
                continue;
            }

            if (!catalog.TryGetElementGroup(box.DropElementGroupId, out var group) ||
                group is null)
            {
                throw new InvalidOperationException(
                    $"Drop box {box.BoxId} references a missing element group.");
            }

            var element = SelectWeighted(group.Elements);
            int? expeditionRequestId = element.ElementType == 2202
                ? SelectExpeditionRequest(element.AssetId)
                : null;
            grants.Add(new OrdinaryBattleDropGrant(
                grants.Count + 1,
                box.BoxId,
                element.ElementId,
                element.ElementType,
                element.AssetId,
                element.Amount,
                expeditionRequestId));
        }

        // Preserve the original random draws; supplement only a missed coin.
        var coin = OrdinaryBattleDropSnapshotPolicy.GetGuaranteedCoin(stageId, catalog);
        if (!grants.Any(grant => grant.AnyType == 1101))
            grants.Add(new OrdinaryBattleDropGrant(grants.Count + 1, coin.Box.BoxId,
                coin.Element.ElementId, 1101, 0, coin.Element.Amount, null));

        if (BattleStartMechanismPolicy.HasAdditionalRewardSlot(deck) &&
            AdditionalRewardSlotDropPolicy.Roll(catalog.GetBoxesForStage(stageId),
                id => catalog.TryGetElementGroup(id, out var group) ? group! :
                    throw new InvalidOperationException("Additional reward group missing."), Next) is { } extra)
        {
            var element = extra.Element;
            grants.Add(new OrdinaryBattleDropGrant(grants.Count + 1, extra.Box.BoxId, element.ElementId,
                element.ElementType, element.AssetId, element.Amount,
                element.ElementType == 2202 ? SelectExpeditionRequest(element.AssetId) : null)
            { IsAdditionalSkillReward = true });
        }

        var snapshot = new OrdinaryBattleDropSnapshot(
            OrdinaryBattleDropSnapshotPolicy.SchemaVersion,
            OrdinaryBattleDropSnapshotPolicy.RuleRevision,
            OrdinaryMainlineDropCatalog.RevisionId,
            stageId,
            new ReadOnlyCollection<OrdinaryBattleDropGrant>(grants))
        {
            MainlineCoinGuaranteeRevision = OrdinaryBattleDropSnapshotPolicy.CoinGuaranteeRevision
        };
        if (!OrdinaryBattleDropSnapshotPolicy.IsComplete(snapshot, stageId, catalog))
        {
            throw new InvalidOperationException(
                "The ordinary battle drop roll produced an invalid snapshot.");
        }

        return snapshot;
    }

    private OrdinaryMainlineDropElement SelectWeighted(
        IReadOnlyList<OrdinaryMainlineDropElement> elements)
    {
        var eligible = elements.Where(element => element.Weight > 0).ToArray();
        if (eligible.Length == 0)
        {
            throw new InvalidOperationException(
                "An ordinary drop element group has no positive-weight element.");
        }

        var totalWeight = eligible.Aggregate(
            0,
            (total, element) => checked(total + element.Weight));
        var roll = Next(totalWeight);
        foreach (var element in eligible)
        {
            if (roll < element.Weight)
            {
                return element;
            }

            roll -= element.Weight;
        }

        throw new InvalidOperationException(
            "The ordinary drop weighted choice did not resolve an element.");
    }

    private int SelectExpeditionRequest(long sourceAssetId)
    {
        return ExpeditionDrawingSelectionPolicy.SelectRequest(sourceAssetId, Next);
    }

    private int Next(int exclusiveUpperBound)
    {
        var value = random.GetInt32(exclusiveUpperBound);
        if (value < 0 || value >= exclusiveUpperBound)
        {
            throw new InvalidOperationException(
                "The ordinary battle drop random source returned an out-of-range value.");
        }

        return value;
    }
}

public sealed record OrdinaryBattleDropSnapshot(
    string SchemaVersion,
    string RuleRevision,
    string MasterRevision,
    int StageId,
    IReadOnlyList<OrdinaryBattleDropGrant> Grants)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public EventBattleBonusDropSnapshot? EventBonus { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? MainlineCoinGuaranteeRevision { get; init; }
}

public sealed record EventBattleBonusDropSnapshot(string Revision, int SourceRuleId, int DrawCount);

public sealed record OrdinaryBattleDropGrant(
    int Ordinal,
    int BoxId,
    int ElementId,
    int AnyType,
    long AnyId,
    int AnyNum,
    int? ExpeditionRequestId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int EventBonusDrawOrdinal { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsAdditionalSkillReward { get; init; }
}

internal static class OrdinaryBattleDropSnapshotPolicy
{
    public const string SchemaVersion = "lostflag-ordinary-battle-drop-snapshot/v1";
    public const string RuleRevision = "lostflag-ordinary-drop-local/v1";
    public const string CoinGuaranteeRevision = "lostflag-mainline-coin-guarantee/v1";

    public static (OrdinaryMainlineDropBox Box, OrdinaryMainlineDropElement Element) GetGuaranteedCoin(
        int stageId, OrdinaryMainlineDropCatalog catalog)
    {
        var coins = catalog.GetBoxesForStage(stageId)
            .SelectMany(box => catalog.TryGetElementGroup(box.DropElementGroupId, out var group) && group is not null
                ? group.Elements.Where(element => element.Weight > 0 && element.ElementType == 1101)
                    .Select(element => (Box: box, Element: element))
                : [])
            .ToArray();
        if (coins.Length != 1 || coins[0].Box.Probability != 10_000 ||
            coins[0].Element.AssetId != 0 || coins[0].Element.Amount <= 0)
            throw new InvalidOperationException("A mainline stage must define one coin amount in a guaranteed box.");
        return coins[0];
    }

    private static readonly IReadOnlyDictionary<long, IReadOnlyList<int>> ExpeditionRequests =
        new ReadOnlyDictionary<long, IReadOnlyList<int>>(
            new Dictionary<long, IReadOnlyList<int>>
            {
                [13_000_001] = Array.AsReadOnly([1, 2, 3, 4, 5, 6]),
                [13_000_002] = Array.AsReadOnly([9, 10, 11, 12, 7, 8]),
                [13_000_003] = Array.AsReadOnly(
                    [17, 18, 13, 14, 15, 16, 19, 20, 21, 22, 23, 24]),
                [13_000_029] = Array.AsReadOnly([25, 26, 27, 28]),
                // Red-white event mission drawing items use the event expedition
                // request ids recovered from the native event index.
                [13_000_007] = Array.AsReadOnly([50010, 50011, 50012]),
                [13_000_008] = Array.AsReadOnly([50013, 50014, 50015]),
                [13_000_009] = Array.AsReadOnly([50016, 50017, 50018])
            });

    public static IReadOnlyList<int> GetExpeditionRequests(long sourceAssetId) =>
        ExpeditionRequests.TryGetValue(sourceAssetId, out var requests)
            ? requests
            : throw new InvalidOperationException(
                $"Expedition drawing item {sourceAssetId} has no approved request group.");

    public static bool IsComplete(
        OrdinaryBattleDropSnapshot snapshot,
        int expectedStageId,
        OrdinaryMainlineDropCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!string.Equals(snapshot.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(snapshot.RuleRevision, RuleRevision, StringComparison.Ordinal) ||
            !string.Equals(
                snapshot.MasterRevision,
                OrdinaryMainlineDropCatalog.RevisionId,
                StringComparison.Ordinal) ||
            snapshot.StageId != expectedStageId ||
            snapshot.Grants is null ||
            (snapshot.MainlineCoinGuaranteeRevision is not null &&
             snapshot.MainlineCoinGuaranteeRevision != CoinGuaranteeRevision))
        {
            return false;
        }

        var boxes = catalog.GetBoxesForStage(expectedStageId);
        if (boxes.Count == 0)
        {
            return false;
        }

        var boxesById = boxes.ToDictionary(box => box.BoxId);
        var selectedBoxIds = new HashSet<int>();
        var skillDraws = 0;
        for (var index = 0; index < snapshot.Grants.Count; index++)
        {
            var grant = snapshot.Grants[index];
            var supplementalCoin = snapshot.MainlineCoinGuaranteeRevision == CoinGuaranteeRevision &&
                !grant.IsAdditionalSkillReward &&
                snapshot.Grants.Skip(index + 1).All(row => row.IsAdditionalSkillReward) && grant.AnyType == 1101 &&
                selectedBoxIds.Contains(grant.BoxId);
            if (grant.Ordinal != index + 1 ||
                grant.EventBonusDrawOrdinal != 0 ||
                (!grant.IsAdditionalSkillReward && !supplementalCoin && !selectedBoxIds.Add(grant.BoxId)) ||
                !boxesById.TryGetValue(grant.BoxId, out var box) ||
                (grant.IsAdditionalSkillReward && (++skillDraws > 1 || box.Probability <= 0)) ||
                !catalog.TryGetElementGroup(box.DropElementGroupId, out var group) ||
                group is null)
            {
                return false;
            }

            var element = group.Elements.SingleOrDefault(candidate =>
                candidate.ElementId == grant.ElementId);
            if (element is null ||
                element.Weight <= 0 ||
                grant.AnyType != element.ElementType ||
                grant.AnyId != element.AssetId ||
                grant.AnyNum != element.Amount ||
                !IsSupportedGrant(grant))
            {
                return false;
            }
        }

        if (snapshot.MainlineCoinGuaranteeRevision == CoinGuaranteeRevision)
        {
            var expected = GetGuaranteedCoin(expectedStageId, catalog);
            var coins = snapshot.Grants.Where(grant => grant.AnyType == 1101 && !grant.IsAdditionalSkillReward).ToArray();
            if (coins.Length != 1 || coins[0].BoxId != expected.Box.BoxId ||
                coins[0].ElementId != expected.Element.ElementId ||
                coins[0].AnyNum != expected.Element.Amount)
                return false;
        }

        return boxes
            .Where(box => box.Probability == 10_000)
            .All(box => selectedBoxIds.Contains(box.BoxId));
    }

    public static OrdinaryBattleDropSnapshot Clone(OrdinaryBattleDropSnapshot snapshot) =>
        snapshot with
        {
            Grants = new ReadOnlyCollection<OrdinaryBattleDropGrant>(
                snapshot.Grants.Select(grant => grant with { }).ToArray())
        };

    private static bool IsSupportedGrant(OrdinaryBattleDropGrant grant) =>
        grant.AnyType switch
        {
            1101 => grant.AnyId == 0 && grant.ExpeditionRequestId is null,
            2201 or 2501 => grant.AnyId > 0 && grant.ExpeditionRequestId is null,
            2202 => grant.AnyNum == 1 &&
                ExpeditionRequests.TryGetValue(grant.AnyId, out var requests) &&
                grant.ExpeditionRequestId is int requestId &&
                requests.Contains(requestId),
            _ => false
        };
}
