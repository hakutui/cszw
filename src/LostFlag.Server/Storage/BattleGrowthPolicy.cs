using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed record BattlePlayerGrowthState(int Rank, int Exp, int MaxStamina);

internal sealed record BattleUnitGrowthChange(
    PlayerUnitRecord Before,
    PlayerUnitRecord After,
    int CreditedExperience);

internal sealed record BattleGrowthSettlement(
    string Revision,
    int RewardUserExperience,
    int RewardUnitExperience,
    BattlePlayerGrowthState BeforePlayer,
    BattlePlayerGrowthState AfterPlayer,
    IReadOnlyList<BattleUnitGrowthChange> Units,
    IReadOnlyList<PlayerUnitRecord> BeforeUnits,
    IReadOnlyList<PlayerUnitRecord> AfterUnits)
{
    // Defaults preserve settlements saved before EXP bonuses were implemented.
    public int BoostUserExperience { get; init; }
    public int BoostUnitExperience { get; init; }
}

internal static class BattleGrowthPolicy
{
    public static BattleGrowthSettlement? Apply(
        PlayerRecord player,
        IReadOnlyCollection<int> recipientUnitIds,
        BattleStageRewardSnapshot? reward,
        bool isFirstClear,
        string? growthRevision,
        BattleGrowthCatalog catalog,
        IEnumerable<int>? participatingUnitIds = null,
        IReadOnlyList<BattleDeckPositionSnapshot>? frozenDeck = null,
        BattleMechanismSnapshot? frozenMechanisms = null, AlphaPlayableUnitCatalog? unitCatalog = null)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(recipientUnitIds);
        ArgumentNullException.ThrowIfNull(catalog);

        if (growthRevision is null)
        {
            return null;
        }

        if (!string.Equals(
                growthRevision,
                BattleGrowthCatalog.RevisionId,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Battle growth revision '{growthRevision}' is not supported.");
        }

        if (reward is null)
        {
            throw new InvalidOperationException(
                "A growth-enabled battle ticket must freeze a reward snapshot.");
        }

        var beforeRank = RequirePlayerRank(catalog, player.UserRank);
        if (player.UserExp < beforeRank.CumulativeExp || player.UserExp < 0)
        {
            throw new InvalidOperationException(
                "The persisted player EXP is below its current rank threshold.");
        }

        var participants = (participatingUnitIds ?? recipientUnitIds).ToArray();
        var basisPoints = frozenMechanisms?.ExperienceBasisPoints ?? (frozenDeck is null ? (int?)null : Math.Max(
            BattleStartMechanismPolicy.ExperienceBasisPoints(frozenDeck, unitCatalog),
            // Legacy tickets did not freeze skills. Retain the established Haku
            // entitlement only for those positions; never infer new skill levels.
            frozenDeck.Any(position => position.UnitId == HakuExperienceBonusPolicy.UnitId &&
                position.UnitState is null) ? 10_000 : 0));
        var boostUserExperience = basisPoints is { } userBonus
            ? BattleStartMechanismPolicy.Boost(reward.UserExperience, userBonus)
            : HakuExperienceBonusPolicy.Boost(reward.UserExperience, participants);
        var boostUnitExperience = basisPoints is { } unitBonus
            ? BattleStartMechanismPolicy.Boost(reward.UnitExperience, unitBonus)
            : HakuExperienceBonusPolicy.Boost(reward.UnitExperience, participants);
        var rewardUserExperience = checked(reward.UserExperience + boostUserExperience +
            (isFirstClear ? reward.FirstClearUserExperience : 0));
        var rewardUnitExperience = checked(reward.UnitExperience + boostUnitExperience);
        var maximumPlayerExp = checked((int)catalog.PlayerRanks[^1].CumulativeExp);
        // Limit credit before addition so even a large reward fits in Int32.
        var remaining = Math.Max(0, maximumPlayerExp - player.UserExp);
        var afterUserExp = checked(player.UserExp + Math.Min(remaining, rewardUserExperience));
        var resolvedPlayerRank = catalog.PlayerRanks.Last(
            rank => rank.CumulativeExp <= afterUserExp);
        if (resolvedPlayerRank.Rank < player.UserRank)
        {
            resolvedPlayerRank = beforeRank;
        }

        var beforePlayer = new BattlePlayerGrowthState(
            player.UserRank,
            player.UserExp,
            beforeRank.MaxStamina);
        var afterPlayer = new BattlePlayerGrowthState(
            resolvedPlayerRank.Rank,
            afterUserExp,
            resolvedPlayerRank.MaxStamina);
        var recipients = recipientUnitIds.Distinct().Order().ToArray();
        if (recipients.Length == 0)
        {
            throw new InvalidOperationException(
                "A growth-enabled battle ticket must contain at least one owned unit.");
        }

        var ownedById = player.Units.ToDictionary(unit => unit.UnitId);
        if (recipients.Any(unitId => !ownedById.ContainsKey(unitId)))
        {
            throw new InvalidOperationException(
                "A growth-enabled battle ticket references a unit the player does not own.");
        }

        var unitChanges = recipients
            .Select(unitId => ApplyUnitGrowth(
                ownedById[unitId],
                rewardUnitExperience,
                resolvedPlayerRank.Rank,
                catalog))
            .ToArray();
        var changedUnits = unitChanges.ToDictionary(change => change.After.UnitId);
        var beforeUnits = player.Units.ToArray();
        var afterUnits = beforeUnits
            .Select(unit => changedUnits.GetValueOrDefault(unit.UnitId)?.After ?? unit)
            .ToArray();
        return new BattleGrowthSettlement(
            growthRevision,
            rewardUserExperience,
            rewardUnitExperience,
            beforePlayer,
            afterPlayer,
            unitChanges,
            beforeUnits,
            afterUnits)
        {
            BoostUserExperience = boostUserExperience,
            BoostUnitExperience = boostUnitExperience
        };
    }

    /// <summary>
    /// Credits one unit with EXP along the official curve. Expedition settlement reuses
    /// this rather than re-deriving the level thresholds: the curve, the
    /// unit-cannot-outrank-the-player cap, and the never-lose-progress clamps must stay
    /// identical wherever EXP is granted.
    /// </summary>
    internal static BattleUnitGrowthChange ApplyUnitGrowth(
        PlayerUnitRecord unit,
        int rewardExperience,
        int playerRank,
        BattleGrowthCatalog catalog)
    {
        if (unit.Level is < 1 or > BattleGrowthCatalog.ExpectedUnitLevelCount ||
            unit.Exp < 0 || rewardExperience < 0)
        {
            throw new InvalidOperationException(
                "The battle unit growth input is outside the official curve.");
        }

        if (rewardExperience == 0)
        {
            return new BattleUnitGrowthChange(unit, unit, 0);
        }

        var effectiveLevelCap = Math.Min(
            BattleGrowthCatalog.ExpectedUnitLevelCount,
            Math.Max(unit.Level, playerRank));
        var expCap = effectiveLevelCap == BattleGrowthCatalog.ExpectedUnitLevelCount
            ? catalog.UnitLevels[^1].CumulativeExp
            : catalog.UnitLevels[effectiveLevelCap].CumulativeExp - 1;
        var afterExp = Math.Max(
            unit.Exp,
            Math.Min(expCap, checked((long)unit.Exp + rewardExperience)));
        var resolvedLevel = catalog.UnitLevels.Last(
            level => level.CumulativeExp <= afterExp).Level;
        var afterLevel = Math.Max(unit.Level, Math.Min(effectiveLevelCap, resolvedLevel));
        var after = unit with
        {
            Level = afterLevel,
            Exp = checked((int)afterExp)
        };
        return new BattleUnitGrowthChange(
            unit,
            after,
            checked(after.Exp - unit.Exp));
    }

    private static BattleGrowthPlayerRank RequirePlayerRank(
        BattleGrowthCatalog catalog,
        int rank)
    {
        if (!catalog.TryGetPlayerRank(rank, out var playerRank) || playerRank is null)
        {
            throw new InvalidOperationException(
                "The persisted player rank is outside the official curve.");
        }

        return playerRank;
    }
}
