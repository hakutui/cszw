using System.Collections.ObjectModel;
using System.Security.Cryptography;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public interface IEventBattleDropRandomSource
{
    int GetInt32(int exclusiveUpperBound);
}

internal sealed class CryptographicEventBattleDropRandomSource :
    IEventBattleDropRandomSource
{
    public int GetInt32(int exclusiveUpperBound) =>
        RandomNumberGenerator.GetInt32(exclusiveUpperBound);
}

/// <summary>
/// Independent event battle drop policy over the immutable recovered Master slice.
/// Each box performs its own 10,000-point probability roll and, on success,
/// selects exactly one positive-weight element.
/// </summary>
public sealed class EventBattleDropRollService(
    EventBattleDropCatalog catalog,
    IEventBattleDropRandomSource random)
{
    public bool CanRoll(int stageId) => catalog.TryGetStage(stageId, out _);

    public OrdinaryBattleDropSnapshot Roll(int stageId)
        => RollCore(stageId, null, null, null, null);

    internal OrdinaryBattleDropSnapshot Roll(int stageId, IReadOnlyList<BattleDeckPositionSnapshot> frozenDeck,
        DateTimeOffset? startsAtUtc, DateTimeOffset? endsAtUtc, DateTimeOffset atUtc)
        => RollCore(stageId, frozenDeck, startsAtUtc, endsAtUtc, atUtc);

    private OrdinaryBattleDropSnapshot RollCore(int stageId, IReadOnlyList<BattleDeckPositionSnapshot>? frozenDeck,
        DateTimeOffset? startsAtUtc, DateTimeOffset? endsAtUtc, DateTimeOffset? atUtc)
    {
        if (!catalog.TryGetStage(stageId, out _))
        {
            throw new ArgumentOutOfRangeException(
                nameof(stageId),
                stageId,
                "The stage is absent from the approved event battle drop Master.");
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
                    $"Event drop box {box.BoxId} references a missing element group.");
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

        EventBattleBonusDropSnapshot? bonusSnapshot = null;
        if (frozenDeck is not null && BattleStartMechanismPolicy.HasAdditionalRewardSlot(frozenDeck) &&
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
        var bonuses = FollowupEventBonusCatalog.Default;
        if (frozenDeck is not null && bonuses.TryGetStage(stageId, out var stage) && stage is { DropBoxId: > 0 } &&
            bonuses.TryGetGroup(stage.EventGroupId, out var activity) && activity is not null)
        {
            var drawCount = activity.Calculate(frozenDeck, 30, startsAtUtc, endsAtUtc, atUtc);
            if (drawCount > activity.MaximumExtraDraws)
                throw new InvalidOperationException("The frozen activity deck has duplicate additional-reward effects.");
            bonusSnapshot = new EventBattleBonusDropSnapshot(FollowupEventBonusCatalog.Revision, stage.SourceRuleId, drawCount);
            var box = bonuses.GetBox(stage.DropBoxId);
            var group = bonuses.GetElementGroup(box.DropElementGroupId);
            // These Master boxes have probability=0: the native conditional rule
            // requests a direct weighted reward slot for each RewardDropUp count.
            for (var draw = 1; draw <= drawCount; draw++)
            {
                var element = SelectWeighted(group.Elements);
                grants.Add(new OrdinaryBattleDropGrant(grants.Count + 1, box.BoxId, element.ElementId,
                    element.ElementType, element.AssetId, element.Amount,
                    element.ElementType == 2202 ? SelectExpeditionRequest(element.AssetId) : null)
                { EventBonusDrawOrdinal = draw });
            }
        }

        var snapshot = new OrdinaryBattleDropSnapshot(
            EventBattleDropSnapshotPolicy.SchemaVersion,
            EventBattleDropSnapshotPolicy.RuleRevision,
            EventBattleDropCatalog.RevisionId,
            stageId,
            new ReadOnlyCollection<OrdinaryBattleDropGrant>(grants)) { EventBonus = bonusSnapshot };
        if (!EventBattleDropSnapshotPolicy.IsComplete(snapshot, stageId, catalog))
        {
            throw new InvalidOperationException(
                "The event battle drop roll produced an invalid snapshot.");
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
                "An event drop element group has no positive-weight element.");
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
            "The event drop weighted choice did not resolve an element.");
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
                "The event battle drop random source returned an out-of-range value.");
        }

        return value;
    }
}

internal static class EventBattleDropSnapshotPolicy
{
    public const string SchemaVersion = "lostflag-event-battle-drop-snapshot/v1";
    public const string RuleRevision = "lostflag-event-drop-local/v1";

    public static bool IsComplete(
        OrdinaryBattleDropSnapshot snapshot,
        int expectedStageId,
        EventBattleDropCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (!string.Equals(snapshot.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(snapshot.RuleRevision, RuleRevision, StringComparison.Ordinal) ||
            !string.Equals(
                snapshot.MasterRevision,
                EventBattleDropCatalog.RevisionId,
                StringComparison.Ordinal) ||
            snapshot.StageId != expectedStageId ||
            snapshot.Grants is null || snapshot.MainlineCoinGuaranteeRevision is not null)
        {
            return false;
        }

        var boxes = catalog.GetBoxesForStage(expectedStageId);
        if (boxes.Count == 0)
        {
            // The retrospective practice stage explicitly has no Master drop
            // group. Only its empty frozen snapshot is a complete result.
            return expectedStageId == 5093101 &&
                   catalog.TryGetStage(expectedStageId, out var practice) &&
                   practice!.DropBoxGroupId == 0 &&
                   snapshot.Grants.Count == 0 && snapshot.EventBonus is null;
        }

        var boxesById = boxes.ToDictionary(box => box.BoxId);
        var selectedBoxIds = new HashSet<int>();
        var bonusDraws = new HashSet<int>();
        var skillDraws = 0;
        OrdinaryMainlineDropBox? bonusBox = null;
        OrdinaryMainlineDropElementGroup? bonusGroup = null;
        if (snapshot.EventBonus is { } bonus)
        {
            var bonuses = FollowupEventBonusCatalog.Default;
            if (bonus.Revision != FollowupEventBonusCatalog.Revision ||
                !bonuses.TryGetStage(expectedStageId, out var stage) || stage is null || stage.DropBoxId <= 0 ||
                stage.SourceRuleId != bonus.SourceRuleId ||
                !bonuses.TryGetGroup(stage.EventGroupId, out var activity) || activity is null ||
                bonus.DrawCount < 0 || bonus.DrawCount > activity.MaximumExtraDraws)
                return false;
            bonusBox = bonuses.GetBox(stage.DropBoxId);
            bonusGroup = bonuses.GetElementGroup(bonusBox.DropElementGroupId);
        }
        for (var index = 0; index < snapshot.Grants.Count; index++)
        {
            var grant = snapshot.Grants[index];
            if (grant.Ordinal != index + 1 || grant.EventBonusDrawOrdinal < 0) return false;
            OrdinaryMainlineDropElementGroup? group;
            if (grant.EventBonusDrawOrdinal > 0)
            {
                if (grant.IsAdditionalSkillReward || snapshot.EventBonus is null || bonusBox is null || bonusGroup is null ||
                    grant.BoxId != bonusBox.BoxId || grant.EventBonusDrawOrdinal > snapshot.EventBonus.DrawCount ||
                    !bonusDraws.Add(grant.EventBonusDrawOrdinal)) return false;
                group = bonusGroup;
            }
            else if ((!grant.IsAdditionalSkillReward && !selectedBoxIds.Add(grant.BoxId)) ||
                     !boxesById.TryGetValue(grant.BoxId, out var box) ||
                     (grant.IsAdditionalSkillReward && (++skillDraws > 1 || box.Probability <= 0)) ||
                     !catalog.TryGetElementGroup(box.DropElementGroupId, out group) || group is null)
                return false;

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

        return bonusDraws.Count == (snapshot.EventBonus?.DrawCount ?? 0) && boxes
            .Where(box => box.Probability == 10_000)
            .All(box => selectedBoxIds.Contains(box.BoxId));
    }

    public static OrdinaryBattleDropSnapshot Clone(OrdinaryBattleDropSnapshot snapshot) =>
        OrdinaryBattleDropSnapshotPolicy.Clone(snapshot);

    private static bool IsSupportedGrant(OrdinaryBattleDropGrant grant) =>
        grant.AnyType switch
        {
            1101 => grant.AnyId == 0 && grant.ExpeditionRequestId is null,
            2201 or 2501 => grant.AnyId > 0 && grant.ExpeditionRequestId is null,
            10201 => grant.EventBonusDrawOrdinal > 0 && grant.AnyId > 0 && grant.ExpeditionRequestId is null,
            2202 => IsSupportedExpeditionGrant(grant),
            _ => false
        };

    private static bool IsSupportedExpeditionGrant(OrdinaryBattleDropGrant grant)
    {
        if (grant.AnyNum != 1 || grant.ExpeditionRequestId is not int requestId)
        {
            return false;
        }

        try
        {
            return OrdinaryBattleDropSnapshotPolicy
                .GetExpeditionRequests(grant.AnyId)
                .Contains(requestId);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
