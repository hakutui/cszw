using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal static class TrainingGrowthPolicy
{
    public static BattleGrowthSettlement? Apply(PlayerRecord? player, TrainingStageDefinition stage,
        int count, IReadOnlyList<TrainingDeckPosition> deck, BattleGrowthCatalog? catalog)
    {
        if (player is null || count == 0 || stage.UserExperience == 0 && stage.UnitExperience == 0)
            return null;
        return BattleGrowthPolicy.Apply(player, deck.Select(p => p.UnitId).Distinct().ToArray(),
            new(checked(stage.UserExperience * count), 0, checked(stage.UnitExperience * count), 0),
            false, BattleGrowthCatalog.RevisionId, catalog ?? throw new InvalidOperationException(
                "Training growth catalog is required."), frozenMechanisms:
            deck.FirstOrDefault()?.ExperienceBasisPoints is { } bonus
                ? new BattleMechanismSnapshot(bonus, 0, 0, false) : null);
    }

    public static PlayerRecord Project(PlayerRecord player, BattleGrowthSettlement? growth, bool after) =>
        growth is null ? player : player with
        {
            UserRank = (after ? growth.AfterPlayer : growth.BeforePlayer).Rank,
            UserExp = (after ? growth.AfterPlayer : growth.BeforePlayer).Exp,
            Units = (after ? growth.AfterUnits : growth.BeforeUnits).ToArray()
        };
}
