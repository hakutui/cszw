using System.Text.Json;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

// Generated from the complete playable-unit/equipment Master graph, not a unit-ID whitelist.
// Only deterministic battle-start passives are eligible. Combat remains native.
internal static class BattleStartMechanismPolicy
{
    private static readonly Catalog Master = Load();
    private static readonly Rule[] Rules = Master.Rules;
    private static readonly Lazy<EquipmentProgressionCatalog> EquipmentProgression = new(() =>
        EquipmentProgressionCatalog.LoadFromContentRoot(AppContext.BaseDirectory));

    internal static int ExperienceBasisPoints(IReadOnlyList<BattleDeckPositionSnapshot> deck, AlphaPlayableUnitCatalog? catalog = null) =>
        RewardBasisPoints(deck, 0, catalog);

    internal static int CoinBasisPoints(IReadOnlyList<BattleDeckPositionSnapshot> deck, AlphaPlayableUnitCatalog? catalog = null) =>
        RewardBasisPoints(deck, 1, catalog);

    // Native TotalWarUtility.GetBoostRewardsSkillEffectValue (0x2279160):
    // CountUp values add; Update values compete by maximum. The return at
    // 0x2279338 is max(sum(CountUp), max(Update)), not a sum of multipliers.
    private static int RewardBasisPoints(IReadOnlyList<BattleDeckPositionSnapshot> deck, int detail, AlphaPlayableUnitCatalog? catalog)
    {
        var effects = Effects(deck, catalog).Where(effect =>
            effect.Rule.NativeEffectType == 27 && effect.Rule.DetailId == detail).ToArray();
        return Math.Max(effects.Where(effect => effect.Rule.EffectGroup == 1).Sum(effect => effect.Value),
            effects.Where(effect => effect.Rule.EffectGroup == 2).Select(effect => effect.Value)
                .DefaultIfEmpty(0).Max());
    }

    internal static int TimeExtensionMilliseconds(IReadOnlyList<BattleDeckPositionSnapshot> deck, AlphaPlayableUnitCatalog? catalog = null) =>
        Effects(deck, catalog).Where(effect => effect.Rule.NativeEffectType == 31).Sum(effect => effect.Value);

    internal static bool HasAdditionalRewardSlot(IReadOnlyList<BattleDeckPositionSnapshot> deck, AlphaPlayableUnitCatalog? catalog = null) =>
        Effects(deck.Where(position => position.Mercenary is null).ToArray(), catalog)
            .Any(effect => effect.Rule.NativeEffectType == 55 && effect.Value > 0);

    internal static int BattleCostCutBasisPoints(IEnumerable<int> participants) =>
        Master.UnitFlags.Where(flag => participants.Contains(flag.UnitId))
            .Select(flag => flag.BattleCostCut).DefaultIfEmpty(0).Max();

    internal static int AdditionalEquipmentSlots(int unitId, AlphaPlayableUnitCatalog? catalog = null) =>
        catalog is not null && catalog.TryGetUnit(unitId, out var unit) && unit is not null &&
        unit.DevelopmentAdditionalEquipmentSlots > 0 ? unit.DevelopmentAdditionalEquipmentSlots :
        Master.UnitFlags.SingleOrDefault(flag => flag.UnitId == unitId)?.EquipmentNumbers ?? 0;

    internal static bool ReceivesPotential(int unitId, IEnumerable<int> participants, AlphaPlayableUnitCatalog? catalog = null) =>
        participants.Any(other => other != unitId &&
            (Master.UnitFlags.Any(flag => flag.UnitId == other && flag.IsLiberator == 1) ||
             catalog is not null && catalog.TryGetUnit(other, out var unit) && unit is { DevelopmentIsLiberator: true }));

    // Native SkillParamaterUtility.GetAfterBattleCostCut: apply after campaign
    // adjustment, truncate once, and preserve a minimum cost of one for paid battles.
    internal static int StaminaCost(int cost, IEnumerable<int> participants) => cost <= 0 ? cost :
        Math.Max(1, checked((int)((long)cost * (10_000 - BattleCostCutBasisPoints(participants)) / 10_000)));

    internal static int Boost(int amount, int basisPoints) =>
        checked((int)((long)amount * basisPoints / 10_000));

    internal const string CoinBonusSource = "battle-skill-coin";

    internal static PlayerAssetLedgerEntry[] AddCoinBonus(
        IReadOnlyList<PlayerAssetLedgerEntry> rewards, IReadOnlyList<BattleDeckPositionSnapshot> deck, AlphaPlayableUnitCatalog? catalog = null) =>
        AddCoinBonus(rewards, CoinBasisPoints(deck, catalog));

    internal static PlayerAssetLedgerEntry[] AddCoinBonus(
        IReadOnlyList<PlayerAssetLedgerEntry> rewards, int basisPoints)
    {
        if (basisPoints == 0) return rewards.ToArray();
        // Native passive 100890301 explicitly covers coins earned by battle and
        // expedition. Ordinary stage Master has zero fixed coins; battle coins
        // are drop grants. Missions/first-clear rewards are separate entitlements.
        return rewards.Concat(rewards.Where(reward => reward.SourceKind is "stage" or "drop" or "expedition" &&
                reward.AssortmentType == FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType &&
                reward.AssetId == 0 && reward.Delta > 0)
            .Select(reward => reward with
            {
                SourceKey = reward.SourceKey + ":skill-coin", SourceKind = CoinBonusSource,
                Delta = checked(reward.Delta * basisPoints / 10_000)
            }).Where(reward => reward.Delta > 0)).ToArray();
    }

    internal static IReadOnlyList<long> EquipmentSkillIds(int id)
    {
        var rules = Rules.Where(rule => rule.OwnerKind == "equipment" && rule.OwnerId == id).ToArray();
        var ids = new long[rules.Select(rule => rule.Slot).DefaultIfEmpty(0).Max()];
        foreach (var rule in rules) ids[rule.Slot - 1] = rule.SkillId;
        return ids;
    }

    private static IEnumerable<(Rule Rule, int Value)> Effects(IReadOnlyList<BattleDeckPositionSnapshot> deck, AlphaPlayableUnitCatalog? catalog)
    {
        var participants = deck.Where(position => position.UnitState?.UnitId == position.UnitId)
            .Select(position => position.UnitId).ToArray();
        var seenUnits = new HashSet<(long Owner, int Unit)>();
        var seenEquipment = new HashSet<(long Owner, int Auth)>();
        foreach (var position in deck)
        {
            var owner = position.Mercenary?.OwnerUserId ?? 0;
            if (!seenUnits.Add((owner, position.UnitId))) continue;
            foreach (var rule in Rules.Where(rule => rule.OwnerKind == "unit" && rule.OwnerId == position.UnitId))
            {
                if (position.UnitState is not { } state || state.UnitId != position.UnitId) continue;
                var skills = ReceivesPotential(position.UnitId, participants, catalog) ? PotentialSkills(state) : state.SkillOverrides;
                var skill = skills.SingleOrDefault(skill => skill.LearningType == 0 &&
                    skill.SkillSlot == rule.Slot && skill.SkillId == rule.SkillId);
                if (skill is not null && skill.SkillLevel >= rule.MinimumSkillLevel)
                    yield return (rule, Value(rule, skill.SkillLevel));
            }
            foreach (var equipment in position.Equipments)
            {
                if (equipment.AuthId <= 0 || !seenEquipment.Add((owner, equipment.AuthId))) continue;
                var rules = Rules.Where(rule => rule.OwnerKind == "equipment" &&
                    rule.OwnerId == equipment.EquipmentId).ToArray();
                if (rules.Length == 0) continue;
                var step = EquipmentProgression.Value.FindExtendStep(equipment.EquipmentId, equipment.ExtendedCount);
                if (step is null) continue;
                foreach (var rule in rules)
                {
                    if (equipment.SkillIds.Count < rule.Slot || equipment.SkillIds[rule.Slot - 1] != rule.SkillId) continue;
                    var level = rule.Slot == 1 ? step.SkillLevel1 : step.SkillLevel2;
                    if (level >= rule.MinimumSkillLevel) yield return (rule, Value(rule, level));
                }
            }
        }
    }

    // Potential is a temporary native view, never persisted character growth.
    // Config.UNIT_RANK_MAX=5; native relevels learned rows and adds the rank passive.
    private static IReadOnlyList<BattleUnitSkillSnapshot> PotentialSkills(BattleUnitStateSnapshot state)
    {
        var catalog = UnitSkillLevelUpCatalog.EmbeddedDefault;
        if (!catalog.TryGetUnit(state.UnitId, out var unit) || unit is null) return state.SkillOverrides;
        var skills = state.SkillOverrides.Select(skill => skill.LearningType == 0 &&
            catalog.TryGetMaximumLevel(state.UnitId, 0, skill.SkillSlot, 5, unit.MaximumPromotionLevel, out var max)
            ? skill with { SkillLevel = max } : skill).ToList();
        if (!skills.Any(skill => skill.LearningType == 0 && skill.SkillSlot == 3) &&
            catalog.TryGetSkill(state.UnitId, 0, 3, out var rank) && rank is not null &&
            catalog.TryGetMaximumLevel(state.UnitId, 0, 3, 5, unit.MaximumPromotionLevel, out var maximum))
            skills.Add(new(0, 3, rank.SkillId, maximum));
        return skills;
    }

    private static int Value(Rule rule, int level) => checked(rule.Value + rule.Growth.Sum(growth =>
        Math.Max(0, Math.Min(level, growth.SkillLevelEnd) - growth.SkillLevelStart) * growth.GrowthValue));

    private static Catalog Load()
    {
        using var stream = typeof(BattleStartMechanismPolicy).Assembly
            .GetManifestResourceStream("LostFlag.BattleStartMechanisms")
            ?? throw new InvalidOperationException("Battle-start mechanism Master is missing.");
        return JsonSerializer.Deserialize<Catalog>(stream, new JsonSerializerOptions
            { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })
            ?? throw new InvalidOperationException("Battle-start mechanism Master is empty.");
    }

    private sealed record Catalog(Rule[] Rules, UnitFlag[] UnitFlags);
    private sealed record UnitFlag(int UnitId, int IsLiberator, int BattleCostCut, int EquipmentNumbers);

    private sealed record Rule(string OwnerKind, int OwnerId, int Slot, int SkillId,
        int MinimumSkillLevel, int EffectId, int NativeEffectType, int DetailId, int Value,
        int DuplicationType, int EffectGroup, Growth[] Growth);
    private sealed record Growth(int SkillLevelStart, int SkillLevelEnd, int GrowthValue);
}
