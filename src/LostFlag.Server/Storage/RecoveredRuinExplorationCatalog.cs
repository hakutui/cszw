using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace LostFlag.Server.Storage;

/// <summary>
/// Recovered 7.4.0 ruin exploration Master rows. This is an immutable content
/// snapshot and a local drop-selection rule; it does not publish a ruin release.
/// </summary>
internal sealed class RecoveredRuinExplorationCatalog
{
    public const string FileName = "recovered-ruin-exploration-740.json";

    private readonly IReadOnlyList<JsonObject> ruins;
    private readonly IReadOnlyList<JsonObject> levelZones;
    private readonly IReadOnlyList<JsonObject> fixedRewardRows;
    private readonly IReadOnlyList<JsonObject> dropRows;
    private readonly IReadOnlyList<JsonObject> effectiveDropRows;
    private readonly IReadOnlyList<JsonObject> battleZones;
    private readonly IReadOnlyList<JsonObject> enemyDecks;
    private readonly IReadOnlyList<JsonObject> enemies;
    private readonly IReadOnlyList<JsonObject> enemySkills;
    private readonly IReadOnlyDictionary<int, JsonObject> ruinsById;
    private readonly IReadOnlyDictionary<int, JsonObject> levelZonesById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> fixedRewardsByZone;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> dropsByZone;
    private readonly IReadOnlyDictionary<int, JsonObject> enemyDecksById;
    private readonly IReadOnlyDictionary<int, JsonObject> enemiesById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> enemySkillsByGroup;

    public RecoveredRuinExplorationCatalog(IWebHostEnvironment env)
        : this(LoadRoot(env))
    {
    }

    internal RecoveredRuinExplorationCatalog(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var snapshot = Clone(root);

        ruins = ReadObjects(snapshot, "ruins");
        levelZones = ReadObjects(snapshot, "level_zones");
        fixedRewardRows = ReadObjects(snapshot, "rewards");
        dropRows = ReadObjects(snapshot, "drops");
        effectiveDropRows = ReadObjects(snapshot, "effective_drops");
        battleZones = ReadObjects(snapshot, "battle_level_zones");
        enemyDecks = ReadObjects(snapshot, "enemy_decks");
        enemies = ReadObjects(snapshot, "enemies");
        enemySkills = ReadObjects(snapshot, "enemy_skills");

        ruinsById = Index(ruins, "id", "ruin");
        levelZonesById = Index(
            levelZones,
            "ruin_exploration_level_zone_id",
            "exploration level zone");
        fixedRewardsByZone = Group(
            fixedRewardRows,
            "ruin_exploration_level_zone_id");
        dropsByZone = Group(dropRows, "ruin_exploration_level_zone_id");
        enemyDecksById = Index(enemyDecks, "id", "enemy deck");
        enemiesById = Index(enemies, "id", "enemy");
        enemySkillsByGroup = Group(
            enemySkills,
            "ruin_battle_enemy_skill_group_id");

        Validate();
    }

    public IReadOnlyList<JsonObject> Ruins => ReadOnly(ruins.Select(Clone));

    public bool Contains(int ruinId) => ruinsById.ContainsKey(ruinId);

    public int MaximumLevel(int ruinId) => levelZones
        .Where(zone => ReadInt(zone, "ruin_id") == ruinId)
        .Max(zone => ReadInt(zone, "level_end"));

    public RuinExplorationDefinition Resolve(int ruinId, int level)
    {
        if (!ruinsById.TryGetValue(ruinId, out var ruin))
        {
            throw new ArgumentOutOfRangeException(
                nameof(ruinId),
                "The requested ruin is absent from the recovered catalog.");
        }

        if (level is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(
                nameof(level),
                "A recovered ruin level must be in the candidate range 1 through 100.");
        }

        var levelZone = FindContainingZone(levelZones, ruinId, level);
        if (levelZone is null)
        {
            throw new InvalidOperationException(
                $"Ruin {ruinId} has no recovered exploration level zone for level {level}.");
        }

        var battleZone = FindContainingZone(battleZones, ruinId, level);
        if (battleZone is null)
        {
            throw new InvalidOperationException(
                $"Ruin {ruinId} has no recovered battle level zone for level {level}.");
        }

        var zoneId = ReadInt(levelZone, "ruin_exploration_level_zone_id");
        var deckId = ReadInt(battleZone, "ruin_battle_enemy_deck_id");
        var enemyDeck = enemyDecksById[deckId];
        var enemyRows = new JsonArray();
        var enemySkillRows = new JsonArray();
        var seenSkillGroups = new HashSet<int>();

        for (var slot = 1; slot <= 6; slot++)
        {
            var enemyId = ReadInt(enemyDeck, $"enemy_id_{slot}");
            if (enemyId == 0)
            {
                continue;
            }

            var enemy = enemiesById[enemyId];
            enemyRows.Add(Clone(enemy));

            var skillGroupId = ReadInt(enemy, "ruin_battle_enemy_skill_group_id");
            if (!seenSkillGroups.Add(skillGroupId))
            {
                continue;
            }

            foreach (var skill in enemySkillsByGroup[skillGroupId])
            {
                enemySkillRows.Add(Clone(skill));
            }
        }

        var firstRewards = new List<PlayerAssetMutation>(capacity: 2);
        AddOptionalReward(
            firstRewards,
            levelZone,
            "first_achieve_reward_type_1",
            "first_achieve_reward_id_1",
            "first_achieve_reward_num_1");
        AddOptionalReward(
            firstRewards,
            levelZone,
            "first_achieve_reward_type_2",
            "first_achieve_reward_id_2",
            "first_achieve_reward_num_2");

        var fixedRewards = fixedRewardsByZone[zoneId]
            .Select(row => ReadReward(row, "reward_type", "reward_id", "reward_num"))
            .ToArray();
        var drops = dropsByZone[zoneId]
            .Select(row => new RuinDrop(
                ReadInt(row, "reward_type"),
                ReadLong(row, "reward_id"),
                ReadLong(row, "reward_num"),
                ReadInt(row, "weight_start"),
                ReadInt(row, "weight_end")))
            .ToArray();

        return new RuinExplorationDefinition(
            ruinId,
            level,
            zoneId,
            ReadInt(ruin, "max_stack_num"),
            ReadInt(levelZone, "ruin_exploration_drop_pick_num"),
            ReadInt(levelZone, "level_start"),
            ReadInt(levelZone, "level_end"),
            Clone(ruin),
            Clone(levelZone),
            Clone(battleZone),
            Clone(enemyDeck),
            enemyRows,
            enemySkillRows,
            ReadOnly(firstRewards),
            ReadOnly(fixedRewards),
            ReadOnly(drops));
    }

    public static IReadOnlyList<PlayerAssetMutation> Roll(
        RuinExplorationDefinition definition,
        int cycles,
        Func<int, int>? choose = null)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ValidateRollDefinition(definition);

        if (cycles is < 1 || cycles > definition.MaxStack)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cycles),
                $"Ruin exploration cycles must be between 1 and {definition.MaxStack}.");
        }

        var weightedDrops = definition.Drops
            .Select(drop => (Drop: drop, Weight: InterpolatedWeight(definition, drop)))
            .ToArray();
        var totalWeight = weightedDrops.Aggregate(
            0L,
            (total, entry) => checked(total + entry.Weight));
        if (totalWeight is <= 0 or > int.MaxValue)
        {
            throw new InvalidOperationException(
                "The recovered ruin drop weights do not form a supported selection range.");
        }

        var grants = new Dictionary<(int AssortmentType, long AssetId), long>();
        for (var cycle = 0; cycle < cycles; cycle++)
        {
            foreach (var fixedReward in definition.FixedRewards)
            {
                AddGrant(grants, fixedReward);
            }

            // All recovered event bonus pools match the ordinary pool in reward,
            // amount and weight; each frozen eligible own character adds one draw.
            for (var draw = 0; draw < definition.PickCount + (definition.BonusPickCount ?? 0) + definition.SkillPickCount; draw++)
            {
                var selected = choose?.Invoke((int)totalWeight) ??
                    RandomNumberGenerator.GetInt32((int)totalWeight);
                if (selected is < 0 || selected >= totalWeight)
                {
                    throw new InvalidOperationException(
                        "The ruin exploration chooser returned an out-of-range value.");
                }

                var selectedDrop = SelectDrop(weightedDrops, selected);
                AddGrant(
                    grants,
                    new PlayerAssetMutation(
                        selectedDrop.AssortmentType,
                        selectedDrop.AssetId,
                        selectedDrop.Amount));
            }
        }

        return ReadOnly(grants
            .OrderBy(pair => pair.Key.AssortmentType)
            .ThenBy(pair => pair.Key.AssetId)
            .Select(pair => new PlayerAssetMutation(
                pair.Key.AssortmentType,
                pair.Key.AssetId,
                pair.Value)));
    }

    private void Validate()
    {
        if (ruins.Count != 28)
        {
            throw new InvalidOperationException(
                "The recovered ruin exploration snapshot must retain all 28 ruin rows.");
        }

        ValidateLevelZones();
        ValidateRewardRows(fixedRewardRows, "fixed reward");
        ValidateDropRows(dropRows, "drop");
        ValidateDropRows(effectiveDropRows, "effective drop");
        ValidateBattleZones();
        ValidateEnemyDecks();
        ValidateEnemySkills();
    }

    private void ValidateLevelZones()
    {
        foreach (var levelZone in levelZones)
        {
            var ruinId = ReadInt(levelZone, "ruin_id");
            var zoneId = ReadInt(levelZone, "ruin_exploration_level_zone_id");
            var minLevel = ReadInt(levelZone, "level_start");
            var maxLevel = ReadInt(levelZone, "level_end");
            if (!ruinsById.ContainsKey(ruinId) ||
                minLevel < 1 ||
                maxLevel < minLevel ||
                ReadInt(levelZone, "ruin_exploration_drop_pick_num") <= 0 ||
                !fixedRewardsByZone.TryGetValue(zoneId, out var fixedRewards) ||
                fixedRewards.Count == 0 ||
                !dropsByZone.TryGetValue(zoneId, out var drops) ||
                drops.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Recovered exploration level zone {zoneId} is incomplete.");
            }

            ValidateOptionalReward(
                levelZone,
                "first_achieve_reward_type_1",
                "first_achieve_reward_id_1",
                "first_achieve_reward_num_1");
            ValidateOptionalReward(
                levelZone,
                "first_achieve_reward_type_2",
                "first_achieve_reward_id_2",
                "first_achieve_reward_num_2");
        }

        ValidateContiguousZones(levelZones, "exploration");
    }

    private void ValidateRewardRows(
        IReadOnlyList<JsonObject> rows,
        string rowKind)
    {
        foreach (var row in rows)
        {
            var zone = ReferencedLevelZone(row, rowKind);
            if (ReadInt(row, "ruin_id") != ReadInt(zone, "ruin_id"))
            {
                throw new InvalidOperationException(
                    $"Recovered {rowKind} row has a mismatched ruin reference.");
            }

            _ = ReadReward(row, "reward_type", "reward_id", "reward_num");
        }
    }

    private void ValidateDropRows(
        IReadOnlyList<JsonObject> rows,
        string rowKind)
    {
        foreach (var row in rows)
        {
            var zone = ReferencedLevelZone(row, rowKind);
            if (ReadInt(row, "ruin_id") != ReadInt(zone, "ruin_id") ||
                ReadInt(row, "weight_start") < 0 ||
                ReadInt(row, "weight_end") < 0)
            {
                throw new InvalidOperationException(
                    $"Recovered {rowKind} row has an invalid zone reference or weight.");
            }

            _ = ReadReward(row, "reward_type", "reward_id", "reward_num");
        }
    }

    private void ValidateBattleZones()
    {
        foreach (var battleZone in battleZones)
        {
            var ruinId = ReadInt(battleZone, "ruin_id");
            var zoneId = ReadInt(battleZone, "ruin_battle_level_zone_id");
            var minLevel = ReadInt(battleZone, "level_start");
            var maxLevel = ReadInt(battleZone, "level_end");
            var deckId = ReadInt(battleZone, "ruin_battle_enemy_deck_id");
            if (!ruinsById.ContainsKey(ruinId) ||
                minLevel < 1 ||
                maxLevel < minLevel ||
                !enemyDecksById.ContainsKey(deckId))
            {
                throw new InvalidOperationException(
                    $"Recovered battle level zone {zoneId} has a missing required reference.");
            }
        }

        ValidateContiguousZones(battleZones, "battle");
    }

    private void ValidateEnemyDecks()
    {
        foreach (var enemyDeck in enemyDecks)
        {
            var hasEnemy = false;
            for (var slot = 1; slot <= 6; slot++)
            {
                var enemyId = ReadInt(enemyDeck, $"enemy_id_{slot}");
                if (enemyId == 0)
                {
                    continue;
                }

                hasEnemy = true;
                if (enemyId < 0 || !enemiesById.ContainsKey(enemyId))
                {
                    throw new InvalidOperationException(
                        $"Recovered enemy deck {ReadInt(enemyDeck, "id")} references a missing enemy.");
                }
            }

            if (!hasEnemy)
            {
                throw new InvalidOperationException(
                    $"Recovered enemy deck {ReadInt(enemyDeck, "id")} has no enemies.");
            }
        }
    }

    private void ValidateEnemySkills()
    {
        foreach (var enemy in enemies)
        {
            var groupId = ReadInt(enemy, "ruin_battle_enemy_skill_group_id");
            if (groupId <= 0 ||
                !enemySkillsByGroup.TryGetValue(groupId, out var skills) ||
                skills.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Recovered enemy {ReadInt(enemy, "id")} references a missing skill group.");
            }
        }
    }

    private void ValidateContiguousZones(
        IReadOnlyList<JsonObject> zones,
        string zoneKind)
    {
        foreach (var ruin in ruinsById.Keys)
        {
            var ordered = zones
                .Where(zone => ReadInt(zone, "ruin_id") == ruin)
                .OrderBy(zone => ReadInt(zone, "level_start"))
                .ThenBy(zone => ReadInt(zone, "level_end"))
                .ToArray();
            if (ordered.Length == 0)
            {
                throw new InvalidOperationException(
                    $"Recovered ruin {ruin} has no {zoneKind} level zones.");
            }

            for (var index = 1; index < ordered.Length; index++)
            {
                if (ReadInt(ordered[index], "level_start") !=
                    ReadInt(ordered[index - 1], "level_end") + 1)
                {
                    throw new InvalidOperationException(
                        $"Recovered ruin {ruin} {zoneKind} level zones are not contiguous and non-overlapping.");
                }
            }
        }
    }

    private JsonObject ReferencedLevelZone(JsonObject row, string rowKind)
    {
        var zoneId = ReadInt(row, "ruin_exploration_level_zone_id");
        if (!levelZonesById.TryGetValue(zoneId, out var zone))
        {
            throw new InvalidOperationException(
                $"Recovered {rowKind} row references missing exploration level zone {zoneId}.");
        }

        return zone;
    }

    private static JsonObject? FindContainingZone(
        IReadOnlyList<JsonObject> zones,
        int ruinId,
        int level) =>
        zones.SingleOrDefault(zone =>
            ReadInt(zone, "ruin_id") == ruinId &&
            ReadInt(zone, "level_start") <= level &&
            level <= ReadInt(zone, "level_end"));

    private static JsonObject LoadRoot(IWebHostEnvironment env)
    {
        ArgumentNullException.ThrowIfNull(env);
        ArgumentException.ThrowIfNullOrWhiteSpace(env.ContentRootPath);
        var path = Path.Combine(env.ContentRootPath, "Content", FileName);
        return JsonNode.Parse(File.ReadAllText(path))?.AsObject() ??
            throw new InvalidOperationException(
                "The recovered ruin exploration snapshot is empty.");
    }

    private static IReadOnlyList<JsonObject> ReadObjects(
        JsonObject root,
        string property)
    {
        if (root[property] is not JsonArray array)
        {
            throw new InvalidOperationException(
                $"The recovered ruin exploration snapshot is missing {property}.");
        }

        return ReadOnly(array.Select(node =>
            node?.AsObject() ?? throw new InvalidOperationException(
                $"The recovered ruin exploration {property} array contains a non-object row.")));
    }

    private static IReadOnlyDictionary<int, JsonObject> Index(
        IReadOnlyList<JsonObject> rows,
        string idProperty,
        string rowKind)
    {
        var result = new Dictionary<int, JsonObject>();
        foreach (var row in rows)
        {
            var id = ReadInt(row, idProperty);
            if (!result.TryAdd(id, row))
            {
                throw new InvalidOperationException(
                    $"The recovered {rowKind} rows contain duplicate id {id}.");
            }
        }

        return new ReadOnlyDictionary<int, JsonObject>(result);
    }

    private static IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> Group(
        IReadOnlyList<JsonObject> rows,
        string keyProperty)
    {
        var groups = new Dictionary<int, List<JsonObject>>();
        foreach (var row in rows)
        {
            var key = ReadInt(row, keyProperty);
            if (!groups.TryGetValue(key, out var group))
            {
                group = [];
                groups.Add(key, group);
            }

            group.Add(row);
        }

        return new ReadOnlyDictionary<int, IReadOnlyList<JsonObject>>(
            groups.ToDictionary(
                pair => pair.Key,
                pair => ReadOnly(pair.Value)));
    }

    private static void ValidateOptionalReward(
        JsonObject row,
        string typeProperty,
        string idProperty,
        string amountProperty)
    {
        var type = ReadInt(row, typeProperty);
        var assetId = ReadLong(row, idProperty);
        var amount = ReadLong(row, amountProperty);
        if (type == 0 && assetId == 0 && amount == 0)
        {
            return;
        }

        ValidateReward(type, assetId, amount);
    }

    private static void AddOptionalReward(
        ICollection<PlayerAssetMutation> destination,
        JsonObject row,
        string typeProperty,
        string idProperty,
        string amountProperty)
    {
        var type = ReadInt(row, typeProperty);
        var assetId = ReadLong(row, idProperty);
        var amount = ReadLong(row, amountProperty);
        if (type == 0 && assetId == 0 && amount == 0)
        {
            return;
        }

        ValidateReward(type, assetId, amount);
        destination.Add(new PlayerAssetMutation(type, assetId, amount));
    }

    private static PlayerAssetMutation ReadReward(
        JsonObject row,
        string typeProperty,
        string idProperty,
        string amountProperty)
    {
        var type = ReadInt(row, typeProperty);
        var assetId = ReadLong(row, idProperty);
        var amount = ReadLong(row, amountProperty);
        ValidateReward(type, assetId, amount);
        return new PlayerAssetMutation(type, assetId, amount);
    }

    private static void ValidateReward(int assortmentType, long assetId, long amount)
    {
        if (amount <= 0 || !PlayerAssetPolicy.IsSupported(assortmentType, assetId))
        {
            throw new InvalidOperationException(
                $"Recovered ruin reward {assortmentType}/{assetId}/{amount} is unsupported.");
        }
    }

    private static void ValidateRollDefinition(RuinExplorationDefinition definition)
    {
        if (definition.MinLevel < 1 ||
            definition.MaxLevel < definition.MinLevel ||
            definition.Level < definition.MinLevel ||
            definition.Level > definition.MaxLevel ||
            definition.MaxStack <= 0 ||
            definition.PickCount <= 0 ||
            definition.SkillPickCount is < 0 or > 1 ||
            definition.BonusPickCount is < 0 ||
            definition.BonusPickCount > RuinExplorationBonusPolicy.MaximumBonusDraws ||
            definition.FixedRewards.Any(reward =>
                reward.Delta <= 0 ||
                !PlayerAssetPolicy.IsSupported(reward.AssortmentType, reward.AssetId)) ||
            definition.Drops.Count == 0 ||
            definition.Drops.Any(drop =>
                drop.Amount <= 0 ||
                drop.WeightStart < 0 ||
                drop.WeightEnd < 0 ||
                !PlayerAssetPolicy.IsSupported(drop.AssortmentType, drop.AssetId)))
        {
            throw new ArgumentException(
                "The ruin exploration definition contains unsupported drop facts.",
                nameof(definition));
        }
    }

    private static long InterpolatedWeight(
        RuinExplorationDefinition definition,
        RuinDrop drop)
    {
        var denominator = Math.Max(1, definition.MaxLevel - definition.MinLevel);
        var offset = definition.Level - definition.MinLevel;

        // Keep the shared denominator in every candidate rather than rounding
        // each interpolated weight down to zero before weighted selection.
        var weight = checked(
            (long)drop.WeightStart * denominator +
            ((long)drop.WeightEnd - drop.WeightStart) * offset);
        if (weight < 0)
        {
            throw new InvalidOperationException(
                "The recovered ruin interpolation produced a negative weight.");
        }

        return weight;
    }

    private static RuinDrop SelectDrop(
        IReadOnlyList<(RuinDrop Drop, long Weight)> weightedDrops,
        int selected)
    {
        long boundary = selected;
        foreach (var entry in weightedDrops)
        {
            boundary -= entry.Weight;
            if (boundary < 0)
            {
                return entry.Drop;
            }
        }

        throw new InvalidOperationException(
            "The recovered ruin weighted selection did not resolve a drop.");
    }

    private static void AddGrant(
        IDictionary<(int AssortmentType, long AssetId), long> grants,
        PlayerAssetMutation mutation)
    {
        ValidateReward(mutation.AssortmentType, mutation.AssetId, mutation.Delta);
        var key = (mutation.AssortmentType, mutation.AssetId);
        grants.TryGetValue(key, out var existing);
        grants[key] = checked(existing + mutation.Delta);
    }

    private static int ReadInt(JsonObject row, string property)
    {
        var value = ReadLong(row, property);
        if (value is < int.MinValue or > int.MaxValue)
        {
            throw new InvalidOperationException(
                $"Recovered ruin row property {property} is outside the Int32 range.");
        }

        return (int)value;
    }

    private static long ReadLong(JsonObject row, string property)
    {
        if (!long.TryParse(
                row[property]?.ToString(),
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var value))
        {
            throw new InvalidOperationException(
                $"Recovered ruin row property {property} is missing or not an integer.");
        }

        return value;
    }

    private static JsonObject Clone(JsonObject source) =>
        source.DeepClone().AsObject();

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    public bool IsDeep(int ruinId, int level) =>
        FindContainingZone(battleZones, ruinId, level) is { } zone && ReadInt(zone, "is_deep") == 1;
}

internal sealed record RuinExplorationDefinition(
    int RuinId,
    int Level,
    int ZoneId,
    int MaxStack,
    int PickCount,
    int MinLevel,
    int MaxLevel,
    JsonObject Ruin,
    JsonObject LevelZone,
    JsonObject BattleZone,
    JsonObject EnemyDeck,
    JsonArray Enemies,
    JsonArray EnemySkills,
    IReadOnlyList<PlayerAssetMutation> FirstRewards,
    IReadOnlyList<PlayerAssetMutation> FixedRewards,
    IReadOnlyList<RuinDrop> Drops,
    int? BonusPickCount = null,
    int SkillPickCount = 0);

internal sealed record RuinDrop(
    int AssortmentType,
    long AssetId,
    long Amount,
    int WeightStart,
    int WeightEnd);
