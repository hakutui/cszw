using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace LostFlag.Server.Storage;

/// <summary>
/// Recovered 7.4.0 treasure (宝物) Master rows: 95 sealed containers, their
/// 1191 weighted contents and the 3 importance tiers that drive the opening
/// presentation.
///
/// This is an immutable content snapshot plus the local draw rule; it does not
/// publish a treasure release. Period columns are carried through verbatim and
/// not enforced here, matching RecoveredRuinExplorationCatalog.
/// </summary>
internal sealed class RecoveredTreasureCatalog
{
    public const string FileName = "recovered-treasure-740.json";

    private const string Kind = "treasure";

    /// <summary>
    /// AssortmentTypeID.AssortmentGroup — a treasure element with this type does not pay out
    /// directly, it names a Master/assortments group whose rows are the real payout. 594 of the
    /// 1191 elements use it, so a catalog that cannot expand it drops half of every treasure.
    /// </summary>
    private const int AssortmentGroupElementType = 101;

    /// <summary>AssortmentTypeID.Assortment — the sibling indirection, never used by treasures.</summary>
    private const int AssortmentElementType = 102;

    private readonly IReadOnlyList<JsonObject> treasures;
    private readonly IReadOnlyList<JsonObject> elements;
    private readonly IReadOnlyList<JsonObject> importances;
    private readonly IReadOnlyList<JsonObject> assortments;
    private readonly IReadOnlyDictionary<int, JsonObject> treasuresById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> elementsByGroup;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> importancesByGroup;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> assortmentsByGroup;

    public RecoveredTreasureCatalog(IWebHostEnvironment env)
        : this(RecoveredSnapshotReader.LoadRoot(env, FileName, Kind))
    {
    }

    internal RecoveredTreasureCatalog(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var snapshot = RecoveredSnapshotReader.Clone(root);

        treasures = RecoveredSnapshotReader.ReadObjects(snapshot, "treasures", Kind);
        elements = RecoveredSnapshotReader.ReadObjects(snapshot, "elements", Kind);
        importances = RecoveredSnapshotReader.ReadObjects(snapshot, "importances", Kind);
        assortments = RecoveredSnapshotReader.ReadObjects(snapshot, "assortments", Kind);

        treasuresById = RecoveredSnapshotReader.Index(treasures, "id", "treasure");
        elementsByGroup = RecoveredSnapshotReader.Group(
            elements,
            "treasure_element_group_id",
            "treasure element");
        importancesByGroup = RecoveredSnapshotReader.Group(
            importances,
            "treasure_importance_group_id",
            "treasure importance");
        assortmentsByGroup = RecoveredSnapshotReader.Group(
            assortments,
            "assortment_group_id",
            "assortment");

        Validate();
    }

    public IReadOnlyList<JsonObject> Treasures =>
        RecoveredSnapshotReader.ReadOnly(treasures.Select(RecoveredSnapshotReader.Clone));

    public bool HasTreasure(int treasureId) => treasuresById.ContainsKey(treasureId);

    public TreasureDefinition Resolve(int treasureId)
    {
        if (!treasuresById.TryGetValue(treasureId, out var row))
        {
            throw new KeyNotFoundException(
                $"The recovered treasure snapshot has no treasure {treasureId}.");
        }

        var groupId = RecoveredSnapshotReader.ReadInt(row, "treasure_element_group_id", "treasure");
        if (!elementsByGroup.TryGetValue(groupId, out var group))
        {
            throw new InvalidOperationException(
                $"Recovered treasure {treasureId} references unknown element group {groupId}.");
        }

        var contents = RecoveredSnapshotReader.ReadOnly(group.Select(ResolveElement));

        return new TreasureDefinition(
            treasureId,
            RecoveredSnapshotReader.ReadText(row, "name"),
            groupId,
            RecoveredSnapshotReader.ReadInt(row, "pick_num", "treasure"),
            RecoveredSnapshotReader.ReadInt(row, "treasure_importance_group_id", "treasure"),
            RecoveredSnapshotReader.ReadInt(row, "rarity", "treasure"),
            contents,
            RecoveredSnapshotReader.Clone(row));
    }

    /// <summary>
    /// Turns one Master treasure_elements row into the drawable element plus the
    /// assets it actually pays out. A direct element pays out itself; an
    /// AssortmentGroup element (element_type 101) pays out its Master/assortments
    /// rows, each multiplied by the element's own element_num.
    /// </summary>
    private TreasureElement ResolveElement(JsonObject element)
    {
        var id = RecoveredSnapshotReader.ReadInt(element, "id", "treasure element");
        var type = RecoveredSnapshotReader.ReadInt(element, "element_type", "treasure element");
        var assetId = RecoveredSnapshotReader.ReadLong(element, "element_id", "treasure element");
        var amount = RecoveredSnapshotReader.ReadLong(element, "element_num", "treasure element");
        var weight = RecoveredSnapshotReader.ReadLong(element, "weight", "treasure element");
        var importance = RecoveredSnapshotReader.ReadInt(element, "treasure_importance", "treasure element");

        IReadOnlyList<TreasureElementReward> rewardRows;
        if (type == AssortmentGroupElementType)
        {
            if (!assortmentsByGroup.TryGetValue(checked((int)assetId), out var rows))
            {
                throw new InvalidOperationException(
                    $"Recovered treasure element {id} references unknown assortment group {assetId}.");
            }

            rewardRows = RecoveredSnapshotReader.ReadOnly(rows.Select(row => new TreasureElementReward(
                id,
                checked((int)assetId),
                RecoveredSnapshotReader.ReadInt(row, "id", "assortment"),
                0,
                new PlayerAssetMutation(
                    RecoveredSnapshotReader.ReadInt(row, "any_type", "assortment"),
                    RecoveredSnapshotReader.ReadLong(row, "any_id", "assortment"),
                    checked(RecoveredSnapshotReader.ReadLong(row, "any_num", "assortment") * amount)))));
        }
        else
        {
            rewardRows = RecoveredSnapshotReader.ReadOnly(
                new[] { new TreasureElementReward(id, 0, 0, 0, new PlayerAssetMutation(type, assetId, amount)) });
        }

        return new TreasureElement(id, type, assetId, amount, weight, importance, rewardRows);
    }

    /// <summary>
    /// Opens <paramref name="count"/> copies of a treasure. Each copy draws
    /// pick_num weighted elements with replacement, which is what the client
    /// expects: TreasureOpenResponseData carries reward_treasure_element_ids
    /// (one entry per draw, duplicates included) alongside rewards linked to each
    /// draw. Only the asset mutations are merged across draws.
    /// </summary>
    public TreasureOpenResult Open(
        TreasureDefinition definition,
        int count,
        Func<int, int>? choose = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (count < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(count),
                "At least one treasure must be opened.");
        }

        var weighted = definition.Contents
            .Select(element => (Item: element, Weight: element.Weight))
            .ToArray();
        var totalWeight = RecoveredSnapshotReader.TotalWeight(weighted, "treasure element");

        var drawnElementIds = new List<int>(checked(count * definition.PickNum));
        var elementRewards = new List<TreasureElementReward>();
        var grants = new Dictionary<(int AssortmentType, long AssetId), long>();
        for (var copy = 0; copy < count; copy++)
        {
            for (var draw = 0; draw < definition.PickNum; draw++)
            {
                var selected = choose?.Invoke(totalWeight) ??
                    RandomNumberGenerator.GetInt32(totalWeight);
                if (selected is < 0 || selected >= totalWeight)
                {
                    throw new InvalidOperationException(
                        "The treasure chooser returned an out-of-range value.");
                }

                var element = RecoveredSnapshotReader.SelectWeighted(
                    weighted,
                    selected,
                    "treasure element");
                drawnElementIds.Add(element.Id);

                foreach (var reward in element.RewardRows)
                {
                    // The native client pairs group rows by element id and original_uq.
                    // A different draw must get its own group, even for the same element.
                    elementRewards.Add(reward.AssortmentGroupId > 0
                        ? reward with { OriginalUq = drawnElementIds.Count }
                        : reward);
                    var payout = reward.Grant;
                    var key = (payout.AssortmentType, payout.AssetId);
                    grants.TryGetValue(key, out var existing);
                    grants[key] = checked(existing + payout.Delta);
                }
            }
        }

        var rewards = RecoveredSnapshotReader.ReadOnly(grants
            .OrderBy(pair => pair.Key.AssortmentType)
            .ThenBy(pair => pair.Key.AssetId)
            .Select(pair => new PlayerAssetMutation(
                pair.Key.AssortmentType,
                pair.Key.AssetId,
                pair.Value)));

        return new TreasureOpenResult(
            RecoveredSnapshotReader.ReadOnly(drawnElementIds),
            rewards,
            RecoveredSnapshotReader.ReadOnly(elementRewards));
    }

    private void Validate()
    {
        if (treasures.Count == 0)
        {
            throw new InvalidOperationException(
                "The recovered treasure snapshot contains no treasures.");
        }

        foreach (var row in treasures)
        {
            var id = RecoveredSnapshotReader.ReadInt(row, "id", "treasure");
            var pickNum = RecoveredSnapshotReader.ReadInt(row, "pick_num", "treasure");
            if (pickNum < 1)
            {
                throw new InvalidOperationException(
                    $"Recovered treasure {id} draws {pickNum} elements.");
            }

            var groupId = RecoveredSnapshotReader.ReadInt(
                row,
                "treasure_element_group_id",
                "treasure");
            if (!elementsByGroup.TryGetValue(groupId, out var group))
            {
                throw new InvalidOperationException(
                    $"Recovered treasure {id} references unknown element group {groupId}.");
            }

            var totalWeight = group.Aggregate(0L, (sum, element) => checked(
                sum + RecoveredSnapshotReader.ReadLong(element, "weight", "treasure element")));
            if (totalWeight <= 0)
            {
                throw new InvalidOperationException(
                    $"Recovered treasure {id} element group {groupId} has no positive weight.");
            }

            var importanceGroupId = RecoveredSnapshotReader.ReadInt(
                row,
                "treasure_importance_group_id",
                "treasure");
            if (!importancesByGroup.ContainsKey(importanceGroupId))
            {
                throw new InvalidOperationException(
                    $"Recovered treasure {id} references unknown importance group {importanceGroupId}.");
            }
        }

        foreach (var element in elements)
        {
            var id = RecoveredSnapshotReader.ReadInt(element, "id", "treasure element");
            var amount = RecoveredSnapshotReader.ReadLong(element, "element_num", "treasure element");
            if (amount <= 0)
            {
                throw new InvalidOperationException(
                    $"Recovered treasure element {id} grants {amount} of its asset.");
            }

            var weight = RecoveredSnapshotReader.ReadLong(element, "weight", "treasure element");
            if (weight < 0)
            {
                throw new InvalidOperationException(
                    $"Recovered treasure element {id} has a negative weight.");
            }

            // Fails fast at startup rather than when a player opens the treasure.
            var payouts = ResolveElement(element).Payouts;
            if (payouts.Any(payout =>
                payout.AssortmentType is AssortmentGroupElementType or AssortmentElementType))
            {
                throw new InvalidOperationException(
                    $"Recovered treasure element {id} nests an assortment indirection, " +
                    "which the one-level expansion does not support.");
            }

            if (payouts.Any(payout => payout.Delta <= 0))
            {
                throw new InvalidOperationException(
                    $"Recovered treasure element {id} has a non-positive payout.");
            }
        }
    }
}

internal sealed record TreasureDefinition(
    int Id,
    string Name,
    int ElementGroupId,
    int PickNum,
    int ImportanceGroupId,
    int Rarity,
    IReadOnlyList<TreasureElement> Contents,
    JsonObject Row);

/// <summary>
/// One drawable treasure content. <c>AssortmentType</c>/<c>AssetId</c>/<c>Amount</c> are the
/// Master row verbatim — for an AssortmentGroup element that is the group reference, not an
/// asset. <c>Payouts</c> is what the draw actually grants.
/// </summary>
internal sealed record TreasureElement(
    int Id,
    int AssortmentType,
    long AssetId,
    long Amount,
    long Weight,
    int Importance,
    IReadOnlyList<TreasureElementReward> RewardRows)
{
    public IReadOnlyList<PlayerAssetMutation> Payouts { get; } =
        RecoveredSnapshotReader.ReadOnly(RewardRows.Select(reward => reward.Grant));
}

internal sealed record TreasureElementReward(
    int ElementId,
    int AssortmentGroupId,
    int AssortmentId,
    int OriginalUq,
    PlayerAssetMutation Grant);

internal sealed record TreasureOpenResult(
    IReadOnlyList<int> ElementIds,
    IReadOnlyList<PlayerAssetMutation> Rewards,
    IReadOnlyList<TreasureElementReward> ElementRewards);
