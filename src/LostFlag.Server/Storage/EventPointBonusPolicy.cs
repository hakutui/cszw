using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal static class EventPointBonusPolicy
{
    public static EventPointRewardBreakdown CalculateBreakdown(
        RecoveredEventPointRule? rule,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        EventActivityProfileCatalog? profiles = null,
        DateTimeOffset? deploymentStartsAtUtc = null,
        DateTimeOffset? deploymentEndsAtUtc = null,
        DateTimeOffset? snapshotAtUtc = null)
    {
        if (rule is null)
        {
            return new EventPointRewardBreakdown(0, 0);
        }

        var profile = (profiles ?? EventActivityProfileCatalog.Default).GetRequired(rule.EventGroupId);
        var baseReward = checked(rule.BaseEventPoint *
            EventEconomyPolicy.PointMultiplier(deploymentStartsAtUtc));
        var bonusPercent = profile.ResolvePointBonusPercent(deck, deploymentStartsAtUtc, deploymentEndsAtUtc, snapshotAtUtc);
        var totalReward = checked((int)((long)baseReward * (100 + bonusPercent) / 100));
        return new EventPointRewardBreakdown(
            baseReward,
            checked(totalReward - baseReward));
    }

    public static int Calculate(
        RecoveredEventPointRule? rule,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        EventActivityProfileCatalog? profiles = null,
        DateTimeOffset? deploymentStartsAtUtc = null,
        DateTimeOffset? deploymentEndsAtUtc = null,
        DateTimeOffset? snapshotAtUtc = null)
    {
        return CalculateBreakdown(rule, deck, profiles, deploymentStartsAtUtc, deploymentEndsAtUtc, snapshotAtUtc).TotalReward;
    }

    public static EventPointRewardBreakdown ResolveBreakdown(
        RecoveredEventPointRule? rule,
        EventBattleCombatSnapshot? snapshot,
        int totalReward)
    {
        if (totalReward <= 0)
        {
            return new EventPointRewardBreakdown(0, 0);
        }

        if (snapshot?.BaseEventPoint is int frozenBase &&
            snapshot.BonusEventPoint is int frozenBonus &&
            frozenBase >= 0 &&
            frozenBonus >= 0 &&
            frozenBase + frozenBonus == totalReward)
        {
            return new EventPointRewardBreakdown(frozenBase, frozenBonus);
        }

        // Tickets created before this display fix have the complete event
        // snapshot but no component fields. Reconstruct the frozen base from
        // the same stage rule and deployment boundary, then preserve the
        // already settled total.
        if (rule is not null)
        {
            var baseReward = checked(rule.BaseEventPoint *
                EventEconomyPolicy.PointMultiplier(snapshot?.ActivityStartsAtUtc));
            if (totalReward >= baseReward)
            {
                return new EventPointRewardBreakdown(
                    baseReward,
                    checked(totalReward - baseReward));
            }
        }

        // Legacy synthetic tickets may not have a matching catalog row. Keep
        // their settled amount internally consistent rather than changing the
        // credited total during replay.
        return new EventPointRewardBreakdown(totalReward, 0);
    }
}

internal readonly record struct EventPointRewardBreakdown(
    int BaseReward,
    int BonusReward)
{
    public int TotalReward => checked(BaseReward + BonusReward);
}
