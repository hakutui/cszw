using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace LostFlag.Server.Storage;

/// <summary>
/// Reads the recovered 7.4.0 total war (総力戦) Master snapshot: 5 total wars,
/// their event phases and stages, the enemies that spawn in them, the weighted
/// drop tables, and the five kaleidoscope piece tables.
///
/// The snapshot carries nineteen keys plus schema_version. Eighteen are Master
/// tables (matching the eighteen rows of source_tables) and every one of them
/// ships rows — unlike <see cref="RecoveredRaidCatalog"/>, nothing here is
/// legitimately empty.
///
/// Four structural differences from the raid snapshot drive most of this file,
/// and all four were measured against the shipped data rather than assumed:
///
///   * stages has NO totalwar_id column. A stage's owner is only discoverable
///     by reading back through event_phases.totalwar_stage_id_1..5, so the
///     constructor builds that reverse index. Every one of the 51 stages has
///     exactly one owner and none is shared across total wars.
///   * Drops are a three-hop chain (stage -> drop_boxes -> drop_elements)
///     rather than the raid's single effective_drop_boxes table, and the two
///     drop_type pools are drawn separately.
///   * enemy_skills.skill_level is 1 on every row, so skill groups are ordered
///     by id. Thirteen skill groups referenced by enemy_level_zones have no
///     enemy_skills rows at all; that is Master's own data, not corruption.
///   * enemy_level_zones.boss_id uses 0 as a "no boss row" sentinel on 180 of
///     its 350 rows, so the reference check skips zeroes.
///
/// Scheduling is deliberately out of scope. totalwars.assessment_end_time and
/// event_phases.condition_display_start_time are carried through verbatim and
/// not enforced here, matching <see cref="RecoveredRaidCatalog"/>: publication
/// windows belong to the event release tables, not to a Master reader.
/// </summary>
internal sealed class RecoveredTotalWarCatalog
{
    public const string FileName = "recovered-totalwar-740.json";

    /// <summary>
    /// drop_elements.element_type for a kaleidoscope piece. The element_id of
    /// such a row is a piece_random_generators id, not a player asset id, so
    /// these rows leave the drop table as generator ids rather than mutations.
    /// </summary>
    public const int PieceElementType = 11012;

    /// <summary>
    /// TotalWarDropElementsMasterData.DropType.Normal. Every drop_element_group
    /// publishes a non-empty Normal pool.
    /// </summary>
    public const int NormalDropType = 0;

    /// <summary>
    /// TotalWarDropElementsMasterData.DropType.Special. A separate pool, never
    /// merged with <see cref="NormalDropType"/>: the client enum declares two
    /// distinct kinds and every group publishes both. What makes the server
    /// draw from Special instead of Normal is private to the official server
    /// and is not recoverable, so the catalog exposes both pools and lets the
    /// caller say which one a clear earned.
    /// </summary>
    public const int SpecialDropType = 1;

    /// <summary>
    /// Highest event_phase the snapshot uses. Every total war ships exactly
    /// three phases numbered 1..3.
    /// </summary>
    public const int MaxEventPhase = 3;

    /// <summary>Number of totalwar_stage_id_N columns on an event phase row.</summary>
    public const int EventPhaseStageSlots = 5;

    /// <summary>
    /// Highest enemy_id_N suffix on a summon deck row. Master exports enemy_id_5
    /// as a blank column, so the recovered rows carry 1..4 and 6..9 and slot 5
    /// reads as absent.
    /// </summary>
    public const int SummonDeckSlots = 9;

    private const string Kind = "totalwar";

    private readonly JsonObject snapshot;

    private readonly IReadOnlyList<JsonObject> totalWars;
    private readonly IReadOnlyList<JsonObject> stages;
    private readonly IReadOnlyList<JsonObject> eventPhases;
    private readonly IReadOnlyList<JsonObject> enemies;
    private readonly IReadOnlyList<JsonObject> enemyLevelZones;
    private readonly IReadOnlyList<JsonObject> enemyGrowthParams;
    private readonly IReadOnlyList<JsonObject> enemySkills;
    private readonly IReadOnlyList<JsonObject> bosses;
    private readonly IReadOnlyList<JsonObject> bossGrowthConditions;
    private readonly IReadOnlyList<JsonObject> summonDecks;
    private readonly IReadOnlyList<JsonObject> dropBoxes;
    private readonly IReadOnlyList<JsonObject> dropElements;
    private readonly IReadOnlyList<JsonObject> jackpotSettings;
    private readonly IReadOnlyList<JsonObject> pieceElements;
    private readonly IReadOnlyList<JsonObject> pieceEffects;
    private readonly IReadOnlyList<JsonObject> pieceCombinations;
    private readonly IReadOnlyList<JsonObject> pieceFixedGenerators;
    private readonly IReadOnlyList<JsonObject> pieceRandomGenerators;
    private readonly IReadOnlyList<JsonObject> sourceTables;

    private readonly IReadOnlyDictionary<int, JsonObject> totalWarsById;
    private readonly IReadOnlyDictionary<int, JsonObject> stagesById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> phasesByTotalWar;
    private readonly IReadOnlyDictionary<int, TotalWarStageOwner> ownerByStage;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<int>> stageIdsByTotalWar;
    private readonly IReadOnlyDictionary<int, JsonObject> enemiesById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> zonesByGroup;
    private readonly IReadOnlyDictionary<int, JsonObject> growthById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> skillsByGroup;
    private readonly IReadOnlySet<int> declaredSkillGroups;
    private readonly IReadOnlyDictionary<int, JsonObject> bossesById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> growthConditionsByGroup;
    private readonly IReadOnlyDictionary<int, JsonObject> summonDecksById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> dropBoxesByGroup;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> dropElementsByGroup;
    private readonly IReadOnlyDictionary<int, JsonObject> jackpotByTotalWar;
    private readonly IReadOnlyDictionary<int, JsonObject> elementsById;
    private readonly IReadOnlyDictionary<int, JsonObject> effectsById;
    private readonly IReadOnlyDictionary<int, JsonObject> randomGeneratorsById;
    private readonly IReadOnlyDictionary<(int TotalWarId, int ElementId, int Rarity), IReadOnlyList<JsonObject>> fixedByTriple;
    private readonly IReadOnlyDictionary<(int TotalWarId, int ElementId), IReadOnlyList<JsonObject>> combinationsByElement;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<int>> fixedCostsByRarity;
    private readonly int fallbackPieceCost;

    public RecoveredTotalWarCatalog(IWebHostEnvironment env)
        : this(RecoveredSnapshotReader.LoadRoot(env, FileName, Kind))
    {
    }

    internal RecoveredTotalWarCatalog(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        snapshot = RecoveredSnapshotReader.Clone(root);

        totalWars = RecoveredSnapshotReader.ReadObjects(snapshot, "totalwars", Kind);
        stages = RecoveredSnapshotReader.ReadObjects(snapshot, "stages", Kind);
        eventPhases = RecoveredSnapshotReader.ReadObjects(snapshot, "event_phases", Kind);
        enemies = RecoveredSnapshotReader.ReadObjects(snapshot, "enemies", Kind);
        enemyLevelZones = RecoveredSnapshotReader.ReadObjects(snapshot, "enemy_level_zones", Kind);
        enemyGrowthParams = RecoveredSnapshotReader.ReadObjects(snapshot, "enemy_growth_params", Kind);
        enemySkills = RecoveredSnapshotReader.ReadObjects(snapshot, "enemy_skills", Kind);
        bosses = RecoveredSnapshotReader.ReadObjects(snapshot, "bosses", Kind);
        bossGrowthConditions = RecoveredSnapshotReader.ReadObjects(snapshot, "boss_growth_conditions", Kind);
        summonDecks = RecoveredSnapshotReader.ReadObjects(snapshot, "summon_decks", Kind);
        dropBoxes = RecoveredSnapshotReader.ReadObjects(snapshot, "drop_boxes", Kind);
        dropElements = RecoveredSnapshotReader.ReadObjects(snapshot, "drop_elements", Kind);
        jackpotSettings = RecoveredSnapshotReader.ReadObjects(snapshot, "jackpot_settings", Kind);
        pieceElements = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_elements", Kind);
        pieceEffects = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_effects", Kind);
        pieceCombinations = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_combinations", Kind);
        pieceFixedGenerators = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_fixed_generators", Kind);
        pieceRandomGenerators = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_random_generators", Kind);
        sourceTables = RecoveredSnapshotReader.ReadObjects(snapshot, "source_tables", Kind);

        totalWarsById = RecoveredSnapshotReader.Index(totalWars, "id", "total war");
        stagesById = RecoveredSnapshotReader.Index(stages, "id", "total war stage");
        enemiesById = RecoveredSnapshotReader.Index(enemies, "id", "total war enemy");
        growthById = RecoveredSnapshotReader.Index(
            enemyGrowthParams, "id", "total war enemy growth parameter");
        bossesById = RecoveredSnapshotReader.Index(bosses, "id", "total war boss");
        summonDecksById = RecoveredSnapshotReader.Index(summonDecks, "id", "total war summon deck");
        elementsById = RecoveredSnapshotReader.Index(pieceElements, "id", "total war piece element");
        effectsById = RecoveredSnapshotReader.Index(pieceEffects, "id", "total war piece effect");
        randomGeneratorsById = RecoveredSnapshotReader.Index(
            pieceRandomGenerators, "id", "total war piece random generator");

        phasesByTotalWar = GroupSorted(eventPhases, "totalwar_id", "total war event phase", "event_phase");
        zonesByGroup = GroupSorted(
            enemyLevelZones, "level_zone_group_id", "total war enemy level zone", "level_start");
        growthConditionsByGroup = GroupSorted(
            bossGrowthConditions, "condition_group_id", "total war boss growth condition", "level_min");
        dropBoxesByGroup = GroupSorted(dropBoxes, "drop_box_group_id", "total war drop box", "level_start");

        // enemy_skills.skill_level is 1 on all 3522 rows, so it cannot order a
        // group the way the raid snapshot's does. Ordering by id reproduces the
        // snapshot's own row order exactly.
        skillsByGroup = GroupSorted(enemySkills, "skill_group_id", "total war enemy skill", "id");

        // Thirteen skill groups are referenced by enemy_level_zones but have no
        // enemy_skills rows. Those ids are legal and must resolve to an empty
        // list instead of throwing, while a group that appears nowhere at all
        // still has to fail. This set is the union of both sources.
        var declared = new HashSet<int>(skillsByGroup.Keys);
        foreach (var row in enemyLevelZones)
        {
            declared.Add(RecoveredSnapshotReader.ReadInt(
                row, "skill_group_id", "total war enemy level zone"));
        }

        declaredSkillGroups = declared;

        dropElementsByGroup = GroupSorted(
            dropElements, "drop_element_group_id", "total war drop element", "id");

        // jackpot_settings ships exactly one row per total war. Unlike the raid
        // snapshot, where raid 1 predates the feature, coverage here is complete
        // and Validate enforces it.
        var jackpots = new Dictionary<int, JsonObject>();
        foreach (var row in jackpotSettings)
        {
            var totalWarId = RecoveredSnapshotReader.ReadInt(
                row, "totalwar_id", "total war jackpot setting");
            if (!jackpots.TryAdd(totalWarId, row))
            {
                throw new InvalidOperationException(
                    "The recovered total war jackpot settings contain more than one row for " +
                    $"total war {totalWarId}.");
            }
        }

        jackpotByTotalWar = new ReadOnlyDictionary<int, JsonObject>(jackpots);

        // The reverse index that replaces the raid snapshot's stages.raid_id.
        // Slot columns hold 0 for "unused", which is not a stage id.
        var owners = new Dictionary<int, TotalWarStageOwner>();
        var stageOrder = new Dictionary<int, List<int>>();
        foreach (var row in eventPhases)
        {
            var totalWarId = RecoveredSnapshotReader.ReadInt(
                row, "totalwar_id", "total war event phase");
            var eventPhase = RecoveredSnapshotReader.ReadInt(
                row, "event_phase", "total war event phase");

            for (var slot = 1; slot <= EventPhaseStageSlots; slot++)
            {
                var stageId = RecoveredSnapshotReader.ReadOptionalInt(
                    row, $"totalwar_stage_id_{slot}", "total war event phase");
                if (stageId == 0)
                {
                    continue;
                }

                if (!owners.TryAdd(stageId, new TotalWarStageOwner(totalWarId, eventPhase, slot)))
                {
                    var existing = owners[stageId];
                    throw new InvalidOperationException(
                        $"The recovered total war stage {stageId} is claimed by total war " +
                        $"{existing.TotalWarId} phase {existing.EventPhase} and by total war " +
                        $"{totalWarId} phase {eventPhase}.");
                }

                if (!stageOrder.TryGetValue(totalWarId, out var bucket))
                {
                    bucket = [];
                    stageOrder.Add(totalWarId, bucket);
                }

                bucket.Add(stageId);
            }
        }

        ownerByStage = new ReadOnlyDictionary<int, TotalWarStageOwner>(owners);
        stageIdsByTotalWar = new ReadOnlyDictionary<int, IReadOnlyList<int>>(
            stageOrder.ToDictionary(
                pair => pair.Key,
                pair => RecoveredSnapshotReader.ReadOnly<int>(pair.Value)));

        var fixedRows = new Dictionary<(int, int, int), List<JsonObject>>();
        foreach (var row in pieceFixedGenerators)
        {
            var key = (
                RecoveredSnapshotReader.ReadInt(row, "totalwar_id", "total war piece fixed generator"),
                RecoveredSnapshotReader.ReadInt(
                    row, "totalwar_piece_element_id", "total war piece fixed generator"),
                RecoveredSnapshotReader.ReadInt(row, "rarity", "total war piece fixed generator"));
            if (!fixedRows.TryGetValue(key, out var bucket))
            {
                bucket = [];
                fixedRows.Add(key, bucket);
            }

            bucket.Add(row);
        }

        fixedByTriple = new ReadOnlyDictionary<(int, int, int), IReadOnlyList<JsonObject>>(
            fixedRows.ToDictionary(
                pair => pair.Key,
                pair => RecoveredSnapshotReader.ReadOnly(pair.Value.OrderBy(
                    row => RecoveredSnapshotReader.ReadInt(
                        row, "id", "total war piece fixed generator")))));

        var combinations = new Dictionary<(int, int), List<JsonObject>>();
        foreach (var row in pieceCombinations)
        {
            var key = (
                RecoveredSnapshotReader.ReadInt(row, "totalwar_id", "total war piece combination"),
                RecoveredSnapshotReader.ReadInt(
                    row, "totalwar_piece_element_id", "total war piece combination"));
            if (!combinations.TryGetValue(key, out var bucket))
            {
                bucket = [];
                combinations.Add(key, bucket);
            }

            bucket.Add(row);
        }

        // Highest priority first: EvaluateKaleidoscope takes the first row whose
        // condition the held pieces satisfy.
        combinationsByElement = new ReadOnlyDictionary<(int, int), IReadOnlyList<JsonObject>>(
            combinations.ToDictionary(
                pair => pair.Key,
                pair => RecoveredSnapshotReader.ReadOnly(pair.Value.OrderByDescending(
                    row => RecoveredSnapshotReader.ReadInt(
                        row, "priority", "total war piece combination")))));

        var costs = new Dictionary<int, List<int>>();
        foreach (var row in pieceFixedGenerators)
        {
            var rarity = RecoveredSnapshotReader.ReadInt(row, "rarity", "total war piece fixed generator");
            var cost = RecoveredSnapshotReader.ReadInt(row, "cost", "total war piece fixed generator");
            if (!costs.TryGetValue(rarity, out var bucket))
            {
                bucket = [];
                costs.Add(rarity, bucket);
            }

            // Every row contributes, so repeated costs stay proportionally
            // represented and a uniform draw reproduces Master's frequencies.
            bucket.Add(cost);
        }

        fixedCostsByRarity = new ReadOnlyDictionary<int, IReadOnlyList<int>>(
            costs.ToDictionary(
                pair => pair.Key,
                pair => RecoveredSnapshotReader.ReadOnly<int>(pair.Value.OrderBy(cost => cost))));

        fallbackPieceCost = pieceFixedGenerators.Count == 0
            ? 0
            : pieceFixedGenerators.Max(row =>
                RecoveredSnapshotReader.ReadInt(row, "cost", "total war piece fixed generator"));

        Validate();
    }

    public IReadOnlyList<JsonObject> TotalWars => Copy(totalWars);

    public IReadOnlyList<JsonObject> Stages => Copy(stages);

    public IReadOnlyList<JsonObject> EventPhases => Copy(eventPhases);

    public IReadOnlyList<JsonObject> Enemies => Copy(enemies);

    public IReadOnlyList<JsonObject> EnemyLevelZones => Copy(enemyLevelZones);

    public IReadOnlyList<JsonObject> EnemyGrowthParams => Copy(enemyGrowthParams);

    public IReadOnlyList<JsonObject> EnemySkills => Copy(enemySkills);

    public IReadOnlyList<JsonObject> Bosses => Copy(bosses);

    public IReadOnlyList<JsonObject> BossGrowthConditions => Copy(bossGrowthConditions);

    public IReadOnlyList<JsonObject> SummonDecks => Copy(summonDecks);

    public IReadOnlyList<JsonObject> DropBoxes => Copy(dropBoxes);

    public IReadOnlyList<JsonObject> DropElements => Copy(dropElements);

    public IReadOnlyList<JsonObject> JackpotSettings => Copy(jackpotSettings);

    public IReadOnlyList<JsonObject> PieceElements => Copy(pieceElements);

    public IReadOnlyList<JsonObject> PieceEffects => Copy(pieceEffects);

    public IReadOnlyList<JsonObject> PieceCombinations => Copy(pieceCombinations);

    public IReadOnlyList<JsonObject> PieceFixedGenerators => Copy(pieceFixedGenerators);

    public IReadOnlyList<JsonObject> PieceRandomGenerators => Copy(pieceRandomGenerators);

    public IReadOnlyList<JsonObject> SourceTables => Copy(sourceTables);

    public IReadOnlyList<int> TotalWarIds =>
        RecoveredSnapshotReader.ReadOnly<int>(totalWarsById.Keys.OrderBy(id => id));

    // The native assessment text orders periods only; real availability remains
    // controlled by GameplayPublication. Never reinterpret these dates as UTC.
    public IReadOnlyList<int> ChronologicalTotalWarIds =>
        RecoveredSnapshotReader.ReadOnly<int>(totalWarsById.Keys
            .OrderBy(id => TotalWar(id).AssessmentEndTime, StringComparer.Ordinal).ThenBy(id => id));

    public bool TryGetTotalWar(int totalWarId, out TotalWarDefinition definition)
    {
        if (totalWarsById.TryGetValue(totalWarId, out var row))
        {
            definition = ReadTotalWar(row);
            return true;
        }

        definition = null!;
        return false;
    }

    public TotalWarDefinition TotalWar(int totalWarId) =>
        TryGetTotalWar(totalWarId, out var definition)
            ? definition
            : throw new InvalidOperationException(
                $"The recovered total war snapshot has no total war {totalWarId}.");

    /// <summary>
    /// Every total war publishes a jackpot row, so a miss is a bad id rather
    /// than a feature gap. <see cref="RecoveredRaidCatalog.Jackpot"/> returns
    /// null instead because raid 1 genuinely has no row.
    /// </summary>
    public JsonObject Jackpot(int totalWarId) =>
        jackpotByTotalWar.TryGetValue(totalWarId, out var row)
            ? RecoveredSnapshotReader.Clone(row)
            : throw new InvalidOperationException(
                $"The recovered total war snapshot has no jackpot setting for total war {totalWarId}.");

    public IReadOnlyList<TotalWarEventPhase> Phases(int totalWarId) =>
        phasesByTotalWar.TryGetValue(totalWarId, out var rows)
            ? RecoveredSnapshotReader.ReadOnly(rows.Select(ReadEventPhase))
            : throw new InvalidOperationException(
                $"The recovered total war {totalWarId} has no event phases.");

    /// <summary>
    /// The stages a total war runs, in event phase order and then in the slot
    /// order the phase row lists them.
    /// </summary>
    public IReadOnlyList<int> StageIds(int totalWarId) =>
        stageIdsByTotalWar.TryGetValue(totalWarId, out var ids)
            ? ids
            : throw new InvalidOperationException(
                $"The recovered total war {totalWarId} has no stages.");

    /// <summary>
    /// Which total war and event phase a stage belongs to. This is the reverse
    /// of event_phases.totalwar_stage_id_1..5 and has no column of its own in
    /// the stages table.
    /// </summary>
    public TotalWarStageOwner OwnerOf(int stageId) =>
        ownerByStage.TryGetValue(stageId, out var owner)
            ? owner
            : throw new InvalidOperationException(
                $"The recovered total war snapshot has no event phase claiming stage {stageId}.");

    public TotalWarStage Stage(int stageId) =>
        stagesById.TryGetValue(stageId, out var row)
            ? ReadStage(row)
            : throw new InvalidOperationException(
                $"The recovered total war snapshot has no stage {stageId}.");

    public TotalWarEnemy Enemy(int enemyId) =>
        enemiesById.TryGetValue(enemyId, out var row)
            ? ReadEnemy(row)
            : throw new InvalidOperationException(
                $"The recovered total war snapshot has no enemy {enemyId}.");

    public TotalWarEnemyGrowth Growth(int growthParameterId) =>
        growthById.TryGetValue(growthParameterId, out var row)
            ? ReadGrowth(row)
            : throw new InvalidOperationException(
                $"The recovered total war snapshot has no enemy growth parameter {growthParameterId}.");

    public TotalWarBoss Boss(int bossId) =>
        bossesById.TryGetValue(bossId, out var row)
            ? ReadBoss(row)
            : throw new InvalidOperationException(
                $"The recovered total war snapshot has no boss {bossId}.");

    /// <summary>
    /// The skills a level zone's skill group grants. Thirteen of the groups the
    /// level zones reference publish no enemy_skills rows, and those resolve to
    /// an empty list; only a group that appears in neither table throws.
    /// </summary>
    public IReadOnlyList<TotalWarEnemySkill> SkillGroup(int skillGroupId)
    {
        if (skillsByGroup.TryGetValue(skillGroupId, out var rows))
        {
            return RecoveredSnapshotReader.ReadOnly(rows.Select(ReadSkill));
        }

        if (declaredSkillGroups.Contains(skillGroupId))
        {
            return RecoveredSnapshotReader.ReadOnly(Array.Empty<TotalWarEnemySkill>());
        }

        throw new InvalidOperationException(
            $"The recovered total war snapshot has no skill group {skillGroupId}.");
    }

    /// <summary>
    /// The escorts that spawn alongside a boss enemy. Only the 17 boss enemies
    /// have a deck; the 18 escort enemies do not, which is why this returns
    /// false rather than throwing for them.
    /// </summary>
    public bool TryGetSummonDeck(int enemyId, out IReadOnlyList<int> enemyIds)
    {
        if (!summonDecksById.TryGetValue(enemyId, out var row))
        {
            enemyIds = RecoveredSnapshotReader.ReadOnly(Array.Empty<int>());
            return false;
        }

        // Slot 5 is exported blank by Master and reads as 0, the same sentinel
        // the populated slots use for "empty".
        enemyIds = RecoveredSnapshotReader.ReadOnly<int>(Enumerable
            .Range(1, SummonDeckSlots)
            .Select(slot => RecoveredSnapshotReader.ReadOptionalInt(
                row, $"enemy_id_{slot}", "total war summon deck"))
            .Where(id => id != 0));
        return true;
    }

    /// <summary>
    /// Resolves everything a stage needs at a challenge level: the owning total
    /// war and phase, the stage row, the enemy, the level zone in force, its
    /// growth parameters and skills, the boss row when the zone names one, the
    /// boss growth condition in force, and the summon deck.
    /// </summary>
    public TotalWarChallenge Resolve(int stageId, int level)
    {
        var stage = Stage(stageId);
        var owner = OwnerOf(stageId);
        var totalWar = TotalWar(owner.TotalWarId);
        var enemy = Enemy(stage.BossEnemyId);

        if (!zonesByGroup.TryGetValue(enemy.LevelZoneGroupId, out var zoneRows))
        {
            throw new InvalidOperationException(
                $"The recovered total war enemy {enemy.Id} has no level zones.");
        }

        var zoneRow = zoneRows.FirstOrDefault(row =>
            RecoveredSnapshotReader.ReadInt(row, "level_start", "total war enemy level zone") <= level &&
            level <= RecoveredSnapshotReader.ReadInt(row, "level_end", "total war enemy level zone"));
        if (zoneRow is null)
        {
            throw new InvalidOperationException(
                $"The recovered total war stage {stageId} has no level zone covering level {level}.");
        }

        var zone = ReadZone(zoneRow);
        var boss = zone.BossId == 0 ? null : Boss(zone.BossId);
        TryGetSummonDeck(enemy.Id, out var summonDeck);

        return new TotalWarChallenge(
            totalWar,
            owner,
            stage,
            level,
            enemy,
            zone,
            Growth(zone.GrowthParameterId),
            SkillGroup(zone.SkillGroupId),
            boss,
            BossGrowthCondition(stage.BossGrowthConditionGroupId, level),
            summonDeck);
    }

    /// <summary>
    /// The boss growth condition in force at a level. boss_growth_conditions has
    /// no level_end column: each row opens at its level_min and stays in force
    /// until the next row, so the row in force is the one with the greatest
    /// level_min at or below the challenge level. Every group has a row starting
    /// at level 1, so a lookup can only miss when the group id is unknown.
    /// </summary>
    public TotalWarBossGrowthCondition BossGrowthCondition(int conditionGroupId, int level)
    {
        if (!growthConditionsByGroup.TryGetValue(conditionGroupId, out var rows))
        {
            throw new InvalidOperationException(
                $"The recovered total war snapshot has no boss growth condition group {conditionGroupId}.");
        }

        JsonObject? inForce = null;
        foreach (var row in rows)
        {
            if (RecoveredSnapshotReader.ReadInt(
                    row, "level_min", "total war boss growth condition") > level)
            {
                break;
            }

            inForce = row;
        }

        if (inForce is null)
        {
            throw new InvalidOperationException(
                $"The recovered total war boss growth condition group {conditionGroupId} has no row " +
                $"covering level {level}.");
        }

        return ReadBossGrowthCondition(inForce);
    }

    /// <summary>
    /// How many drop rolls clearing a stage awards. Master publishes this per
    /// stage rather than per level; every recovered stage pays exactly one, but
    /// the column is honoured rather than hard-coded.
    /// </summary>
    public int PickCount(int stageId) =>
        RecoveredSnapshotReader.ReadInt(
            stagesById.TryGetValue(stageId, out var row)
                ? row
                : throw new InvalidOperationException(
                    $"The recovered total war snapshot has no stage {stageId}."),
            "reward_drop_num",
            "total war stage");

    /// <summary>
    /// Rolls the drops a cleared stage awards from one of the two pools.
    ///
    /// Non-piece rewards come back as <see cref="PlayerAssetMutation"/> triples
    /// exactly as Master states them; piece rewards come back as
    /// piece_random_generators ids for the caller to feed to
    /// <see cref="CreatePiece"/>.
    ///
    /// Like <see cref="RecoveredRaidCatalog.RollDrops"/> this does not run
    /// rewards through <see cref="PlayerAssetPolicy.IsSupported"/>: element_type
    /// 11012 (pieces) and 2202 are both unrecognised by the policy, so copying
    /// the ruin check would throw while the catalog is being constructed and
    /// stop the server from starting. Enforcement belongs to the flow that
    /// spends the result, where a rejection fails one request rather than the
    /// whole process.
    ///
    /// Picks are independent draws from the same pool; Master publishes no
    /// without-replacement marker.
    /// </summary>
    public TotalWarDropPlan RollDrops(
        int stageId,
        int level,
        int dropType,
        Func<int, int>? choose = null,
        int? numberOfRolls = null)
    {
        var pickCount = numberOfRolls ?? PickCount(stageId);
        if (pickCount is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(numberOfRolls));
        var candidates = DropCandidates(stageId, level, dropType);

        var assets = new List<PlayerAssetMutation>();
        var pieces = new List<int>();
        if (pickCount <= 0)
        {
            return new TotalWarDropPlan(
                pickCount,
                dropType,
                RecoveredSnapshotReader.ReadOnly(assets),
                RecoveredSnapshotReader.ReadOnly(pieces));
        }

        var total = RecoveredSnapshotReader.TotalWeight(candidates, "total war drop element");
        for (var pick = 0; pick < pickCount; pick++)
        {
            var selected = Choose(choose, total, "total war drop");
            var row = RecoveredSnapshotReader.SelectWeighted(
                candidates, selected, "total war drop element");

            var elementType = RecoveredSnapshotReader.ReadInt(
                row, "element_type", "total war drop element");
            var elementId = RecoveredSnapshotReader.ReadLong(
                row, "element_id", "total war drop element");
            var elementNum = RecoveredSnapshotReader.ReadLong(
                row, "element_num", "total war drop element");

            if (elementType == PieceElementType)
            {
                // element_num is always 1 on piece rows, but honour it anyway so
                // a future snapshot that pays two pieces does not silently drop
                // one.
                for (var copy = 0L; copy < elementNum; copy++)
                {
                    pieces.Add(checked((int)elementId));
                }

                continue;
            }

            assets.Add(new PlayerAssetMutation(elementType, elementId, elementNum));
        }

        return new TotalWarDropPlan(
            pickCount,
            dropType,
            RecoveredSnapshotReader.ReadOnly(assets),
            RecoveredSnapshotReader.ReadOnly(pieces));
    }

    /// <summary>
    /// Previews one pool of a stage's drop table without rolling it, for the
    /// client's drop list panel. Weights are the post-reduction values the roll
    /// actually uses.
    /// </summary>
    public IReadOnlyList<TotalWarDropCandidate> DropPreview(int stageId, int level, int dropType) =>
        RecoveredSnapshotReader.ReadOnly(DropCandidates(stageId, level, dropType).Select(entry =>
            new TotalWarDropCandidate(
                RecoveredSnapshotReader.ReadInt(entry.Row, "id", "total war drop element"),
                RecoveredSnapshotReader.ReadInt(entry.Row, "drop_type", "total war drop element"),
                RecoveredSnapshotReader.ReadInt(entry.Row, "element_type", "total war drop element"),
                RecoveredSnapshotReader.ReadLong(entry.Row, "element_id", "total war drop element"),
                RecoveredSnapshotReader.ReadLong(entry.Row, "element_num", "total war drop element"),
                RecoveredSnapshotReader.ReadInt(
                    entry.Row, "preview_priority", "total war drop element"),
                entry.Weight,
                RecoveredSnapshotReader.Clone(entry.Row))));

    /// <summary>
    /// Uses a matching fixed profile when one exists. The native fixed-profile
    /// detail preview computes effect_value as cost * effect_size
    /// (RaidPieceDetailWindow.Init, RVA 0x20cfe60, both mode branches).
    /// Fixed rows do not recover the random profile pool or its probabilities.
    /// By default a missing profile has effect_id=0 for offline diagnostics.
    /// Passing a raid catalog explicitly enables compatible native stat strength
    /// with total-war effects 110001/110002, preserving element and rarity.
    /// These profiles keep HasOfficialProfile=false; the official random pool
    /// and its probabilities remain unknown.
    /// </summary>
    public TotalWarPieceGrant CreatePiece(
        int generatorId, Func<int, int>? choose = null, RecoveredRaidCatalog? compatibleStatSource = null)
    {
        if (!randomGeneratorsById.TryGetValue(generatorId, out var generator))
        {
            throw new InvalidOperationException(
                $"The recovered total war snapshot has no piece random generator {generatorId}.");
        }

        var totalWarId = RecoveredSnapshotReader.ReadInt(
            generator, "totalwar_id", "total war piece random generator");
        var elementId = RecoveredSnapshotReader.ReadInt(
            generator, "totalwar_piece_element_id", "total war piece random generator");
        var rarity = RecoveredSnapshotReader.ReadInt(
            generator, "rarity", "total war piece random generator");

        if (fixedByTriple.TryGetValue((totalWarId, elementId, rarity), out var official) &&
            official.Count > 0)
        {
            var row = official.Count == 1
                ? official[0]
                : official[Choose(choose, official.Count, "total war piece fixed generator")];

            var effectSize = RecoveredSnapshotReader.ReadInt(
                row, "effect_size", "total war piece fixed generator");
            var fixedCost = RecoveredSnapshotReader.ReadInt(row, "cost", "total war piece fixed generator");
            return new TotalWarPieceGrant(
                totalWarId,
                generatorId,
                elementId,
                rarity,
                fixedCost,
                RecoveredSnapshotReader.ReadInt(
                    row, "totalwar_piece_effect_id", "total war piece fixed generator"),
                effectSize,
                checked(fixedCost * effectSize),
                HasOfficialProfile: true);
        }

        if (compatibleStatSource is not null)
        {
            if (!compatibleStatSource.TryCreateCompatibleProfile(rarity, choose, out var compatible))
                throw new InvalidOperationException($"The total war compatibility profile has no native stat sample for rarity {rarity}.");
            var effectId = compatible.EffectType == 21 ? 110001 : 110002;
            if (!effectsById.TryGetValue(effectId, out var effect) ||
                RecoveredSnapshotReader.ReadInt(effect, "effect_type", "total war piece effect") != compatible.EffectType)
            {
                throw new InvalidOperationException("The total war compatibility stat effect is unavailable.");
            }
            return new TotalWarPieceGrant(totalWarId, generatorId, elementId, rarity, compatible.Cost,
                effectId, compatible.EffectSize, checked(compatible.Cost * compatible.EffectSize),
                HasOfficialProfile: false);
        }

        var cost = fallbackPieceCost;
        if (fixedCostsByRarity.TryGetValue(rarity, out var sample) && sample.Count > 0)
        {
            cost = sample.Count == 1
                ? sample[0]
                : sample[Choose(choose, sample.Count, "total war piece cost")];
        }

        return new TotalWarPieceGrant(
            totalWarId,
            generatorId,
            elementId,
            rarity,
            cost,
            EffectId: 0,
            EffectSize: 0,
            EffectValue: 0,
            HasOfficialProfile: false);
    }

    /// <summary>
    /// Scores a kaleidoscope board. Pieces are grouped by element; for each
    /// element the highest-priority combination row whose condition the held
    /// pieces satisfy fires, contributing its assessment score and its effects.
    /// All of this is official piece_combinations data — 210 rows, three per
    /// (total war, element) pair, priorities 1..3 unique within a pair.
    ///
    /// A condition reads "at least condition_set_num pieces of this element at
    /// rarity condition_rarity_min or better".
    ///
    /// The table has three effect slots like the raid one, but every total war
    /// row leaves slots 2 and 3 empty. All three are still read so a row that
    /// used them would not be silently truncated.
    /// </summary>
    public TotalWarKaleidoscopeAssessment EvaluateKaleidoscope(
        int totalWarId,
        IEnumerable<TotalWarPieceSlot> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        if (!totalWarsById.ContainsKey(totalWarId))
        {
            throw new InvalidOperationException(
                $"The recovered total war snapshot has no total war {totalWarId}.");
        }

        var byElement = new Dictionary<int, List<int>>();
        foreach (var piece in pieces)
        {
            if (!byElement.TryGetValue(piece.ElementId, out var rarities))
            {
                rarities = [];
                byElement.Add(piece.ElementId, rarities);
            }

            rarities.Add(piece.Rarity);
        }

        var results = new List<TotalWarKaleidoscopeCombination>();
        var total = 0;
        foreach (var (elementId, rarities) in byElement.OrderBy(pair => pair.Key))
        {
            if (!combinationsByElement.TryGetValue((totalWarId, elementId), out var rows))
            {
                continue;
            }

            foreach (var row in rows)
            {
                var minimumRarity = RecoveredSnapshotReader.ReadInt(
                    row, "condition_rarity_min", "total war piece combination");
                var required = RecoveredSnapshotReader.ReadInt(
                    row, "condition_set_num", "total war piece combination");
                if (rarities.Count(rarity => rarity >= minimumRarity) < required)
                {
                    continue;
                }

                var score = RecoveredSnapshotReader.ReadInt(
                    row, "assessment_score", "total war piece combination");
                var effects = new List<TotalWarKaleidoscopeEffect>();
                for (var slot = 1; slot <= 3; slot++)
                {
                    var effectId = RecoveredSnapshotReader.ReadOptionalInt(
                        row, $"totalwar_piece_effect_id_{slot}", "total war piece combination");
                    if (effectId == 0)
                    {
                        continue;
                    }

                    effects.Add(new TotalWarKaleidoscopeEffect(
                        effectId,
                        RecoveredSnapshotReader.ReadOptionalInt(
                            row, $"effect_value_{slot}", "total war piece combination")));
                }

                results.Add(new TotalWarKaleidoscopeCombination(
                    elementId,
                    RecoveredSnapshotReader.ReadInt(row, "priority", "total war piece combination"),
                    score,
                    RecoveredSnapshotReader.ReadOnly(effects),
                    RecoveredSnapshotReader.Clone(row)));
                total = checked(total + score);
                break;
            }
        }

        return new TotalWarKaleidoscopeAssessment(total, RecoveredSnapshotReader.ReadOnly(results));
    }

    /// <summary>
    /// Builds the weighted drop candidates for one pool of a stage at a level.
    ///
    /// The three-hop chain is stage.reward_drop_box_group_id -> the drop_boxes
    /// row whose level segment contains the level -> that row's
    /// drop_element_group_id -> the drop_elements rows of the requested
    /// drop_type. The level segment lives on the drop_boxes row, so the
    /// interpolation denominator comes from the box while the endpoints come
    /// from the element.
    ///
    /// The interpolation is the one <see cref="RecoveredRuinExplorationCatalog"/>
    /// uses: keep the segment width as a shared denominator in every candidate
    /// instead of rounding each interpolated weight down to zero before the
    /// draw. Dividing the candidate set by its greatest common divisor cannot
    /// change the distribution because every weight is scaled by the same exact
    /// factor. Every (element group, drop type, segment boundary level) triple
    /// was checked off-line: none is negative, none totals zero, and the largest
    /// reduced total is 6256244, well inside the range
    /// <see cref="RecoveredSnapshotReader.TotalWeight"/> accepts.
    /// </summary>
    private IReadOnlyList<(JsonObject Row, long Weight)> DropCandidates(
        int stageId,
        int level,
        int dropType)
    {
        RequireDropType(dropType);

        var dropBoxGroupId = RecoveredSnapshotReader.ReadInt(
            stagesById.TryGetValue(stageId, out var stageRow)
                ? stageRow
                : throw new InvalidOperationException(
                    $"The recovered total war snapshot has no stage {stageId}."),
            "reward_drop_box_group_id",
            "total war stage");

        if (!dropBoxesByGroup.TryGetValue(dropBoxGroupId, out var boxRows))
        {
            throw new InvalidOperationException(
                $"The recovered total war stage {stageId} has no drop boxes.");
        }

        var box = boxRows.FirstOrDefault(row =>
            RecoveredSnapshotReader.ReadInt(row, "level_start", "total war drop box") <= level &&
            level <= RecoveredSnapshotReader.ReadInt(row, "level_end", "total war drop box"));
        if (box is null)
        {
            throw new InvalidOperationException(
                $"The recovered total war stage {stageId} has no drop box covering level {level}.");
        }

        var elementGroupId = RecoveredSnapshotReader.ReadInt(
            box, "drop_element_group_id", "total war drop box");
        if (!dropElementsByGroup.TryGetValue(elementGroupId, out var elementRows))
        {
            throw new InvalidOperationException(
                $"The recovered total war drop element group {elementGroupId} has no rows.");
        }

        var start = RecoveredSnapshotReader.ReadInt(box, "level_start", "total war drop box");
        var end = RecoveredSnapshotReader.ReadInt(box, "level_end", "total war drop box");
        var denominator = Math.Max(1, end - start);
        var offset = level - start;

        var candidates = new List<(JsonObject Row, long Weight)>();
        foreach (var row in elementRows)
        {
            if (RecoveredSnapshotReader.ReadInt(row, "drop_type", "total war drop element") != dropType)
            {
                continue;
            }

            var weightStart = RecoveredSnapshotReader.ReadLong(
                row, "weight_start", "total war drop element");
            var weightEnd = RecoveredSnapshotReader.ReadLong(
                row, "weight_end", "total war drop element");
            var interpolated = checked((weightStart * denominator) + ((weightEnd - weightStart) * offset));
            if (interpolated < 0)
            {
                throw new InvalidOperationException(
                    "The recovered total war interpolation produced a negative weight.");
            }

            candidates.Add((row, interpolated));
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                $"The recovered total war drop element group {elementGroupId} has no rows of drop " +
                $"type {dropType}.");
        }

        return Reduce(candidates);
    }

    private static IReadOnlyList<(JsonObject Row, long Weight)> Reduce(
        List<(JsonObject Row, long Weight)> candidates)
    {
        var divisor = 0L;
        foreach (var candidate in candidates)
        {
            divisor = GreatestCommonDivisor(divisor, candidate.Weight);
        }

        if (divisor <= 1)
        {
            return RecoveredSnapshotReader.ReadOnly(candidates);
        }

        return RecoveredSnapshotReader.ReadOnly(
            candidates.Select(candidate => (candidate.Row, candidate.Weight / divisor)));
    }

    private static long GreatestCommonDivisor(long left, long right)
    {
        while (right != 0)
        {
            (left, right) = (right, left % right);
        }

        return Math.Abs(left);
    }

    private static int Choose(Func<int, int>? choose, int exclusiveUpperBound, string rowKind)
    {
        if (exclusiveUpperBound <= 0)
        {
            throw new InvalidOperationException(
                $"The recovered {rowKind} selection has no candidates.");
        }

        var value = choose?.Invoke(exclusiveUpperBound)
            ?? RandomNumberGenerator.GetInt32(exclusiveUpperBound);
        if (value < 0 || value >= exclusiveUpperBound)
        {
            throw new InvalidOperationException(
                $"The recovered {rowKind} chooser returned an out-of-range value.");
        }

        return value;
    }

    private static void RequireDropType(int dropType)
    {
        if (dropType is not (NormalDropType or SpecialDropType))
        {
            throw new InvalidOperationException(
                $"Total war drop type {dropType} is outside the supported range " +
                $"{NormalDropType}..{SpecialDropType}.");
        }
    }

    private static IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> GroupSorted(
        IReadOnlyList<JsonObject> rows,
        string keyProperty,
        string rowKind,
        string sortProperty)
    {
        var groups = new Dictionary<int, List<JsonObject>>();
        foreach (var row in rows)
        {
            var key = RecoveredSnapshotReader.ReadInt(row, keyProperty, rowKind);
            if (!groups.TryGetValue(key, out var bucket))
            {
                bucket = [];
                groups.Add(key, bucket);
            }

            bucket.Add(row);
        }

        return new ReadOnlyDictionary<int, IReadOnlyList<JsonObject>>(
            groups.ToDictionary(
                pair => pair.Key,
                pair => RecoveredSnapshotReader.ReadOnly(pair.Value.OrderBy(
                    row => RecoveredSnapshotReader.ReadInt(row, sortProperty, rowKind)))));
    }

    private static IReadOnlyList<JsonObject> Copy(IReadOnlyList<JsonObject> rows) =>
        RecoveredSnapshotReader.ReadOnly(rows.Select(RecoveredSnapshotReader.Clone));

    private static TotalWarDefinition ReadTotalWar(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war"),
        RecoveredSnapshotReader.ReadInt(row, "totalwar_event_group_id", "total war"),
        RecoveredSnapshotReader.ReadInt(row, "limit_skill_stage_id", "total war"),
        RecoveredSnapshotReader.ReadInt(row, "limit_skill_message_group_id", "total war"),
        RecoveredSnapshotReader.ReadText(row, "limit_skill_bg_image_path"),
        RecoveredSnapshotReader.ReadText(row, "assessment_end_time"),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarEventPhase ReadEventPhase(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war event phase"),
        RecoveredSnapshotReader.ReadInt(row, "totalwar_id", "total war event phase"),
        RecoveredSnapshotReader.ReadInt(row, "event_phase", "total war event phase"),
        RecoveredSnapshotReader.ReadOnly<int>(Enumerable
            .Range(1, EventPhaseStageSlots)
            .Select(slot => RecoveredSnapshotReader.ReadOptionalInt(
                row, $"totalwar_stage_id_{slot}", "total war event phase"))
            .Where(stageId => stageId != 0)),
        RecoveredSnapshotReader.ReadInt(row, "score_commit_cost", "total war event phase"),
        RecoveredSnapshotReader.ReadInt(row, "reward_event_point", "total war event phase"),
        RecoveredSnapshotReader.ReadInt(row, "reward_skill_point", "total war event phase"),
        RecoveredSnapshotReader.ReadText(row, "condition_display_start_time"),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarStage ReadStage(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war stage"),
        RecoveredSnapshotReader.ReadText(row, "name"),
        RecoveredSnapshotReader.ReadInt(row, "boss_enemy_id", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "boss_growth_condition_group_id", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "reward_drop_box_group_id", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "reward_drop_num", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "reward_user_exp", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "reward_unit_exp", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "time_limit", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "field_background_id", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "boss_placement_pattern", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "camera_pattern", "total war stage"),
        RecoveredSnapshotReader.ReadInt(row, "prologue_performance_group_id", "total war stage"),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarEnemy ReadEnemy(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war enemy"),
        RecoveredSnapshotReader.ReadLong(row, "unit_id", "total war enemy"),
        RecoveredSnapshotReader.ReadInt(row, "enemy_type", "total war enemy"),
        RecoveredSnapshotReader.ReadInt(row, "level_zone_group_id", "total war enemy"),
        RecoveredSnapshotReader.ReadText(row, "name"),
        RecoveredSnapshotReader.ReadOnly<int>(Enumerable
            .Range(1, 4)
            .Select(slot => RecoveredSnapshotReader.ReadOptionalInt(
                row, $"weak_attribute_{slot}", "total war enemy"))
            .Where(attribute => attribute != 0)),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarEnemyLevelZone ReadZone(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "level_zone_group_id", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "level_start", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "level_end", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "internal_level", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "skill_group_id", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "growth_parameter_id", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "boss_id", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadLong(row, "strength_min", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadLong(row, "strength_max", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "attack_cool_time", "total war enemy level zone"),
        RecoveredSnapshotReader.ReadInt(row, "attack_motion_speed", "total war enemy level zone"),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarEnemyGrowth ReadGrowth(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war enemy growth parameter"),
        RecoveredSnapshotReader.ReadLong(row, "growth_max_hp_value", "total war enemy growth parameter"),
        RecoveredSnapshotReader.ReadLong(row, "growth_max_hp_rate", "total war enemy growth parameter"),
        RecoveredSnapshotReader.ReadLong(row, "growth_attack_value", "total war enemy growth parameter"),
        RecoveredSnapshotReader.ReadLong(row, "growth_attack_rate", "total war enemy growth parameter"),
        RecoveredSnapshotReader.ReadLong(
            row, "growth_effect_damage_hp", "total war enemy growth parameter"),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarEnemySkill ReadSkill(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war enemy skill"),
        RecoveredSnapshotReader.ReadInt(row, "skill_group_id", "total war enemy skill"),
        RecoveredSnapshotReader.ReadLong(row, "skill_id", "total war enemy skill"),
        RecoveredSnapshotReader.ReadInt(row, "skill_level", "total war enemy skill"),
        RecoveredSnapshotReader.ReadInt(row, "skill_step_max", "total war enemy skill"),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarBoss ReadBoss(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war boss"),
        RecoveredSnapshotReader.ReadInt(row, "killer_skill_level_condition", "total war boss"),
        RecoveredSnapshotReader.ReadInt(row, "killer_skill_level_gauge", "total war boss"),
        RecoveredSnapshotReader.ReadInt(row, "killer_skill_elapsed_time_gauge", "total war boss"),
        RecoveredSnapshotReader.ReadOnly<int>(Enumerable
            .Range(1, 5)
            .Select(slot => RecoveredSnapshotReader.ReadOptionalInt(
                row, $"killer_skill_step_pattern_{slot}", "total war boss"))),
        RecoveredSnapshotReader.Clone(row));

    private static TotalWarBossGrowthCondition ReadBossGrowthCondition(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "total war boss growth condition"),
        RecoveredSnapshotReader.ReadInt(row, "condition_group_id", "total war boss growth condition"),
        RecoveredSnapshotReader.ReadInt(row, "level_min", "total war boss growth condition"),
        RecoveredSnapshotReader.ReadLong(row, "condition_value", "total war boss growth condition"),
        RecoveredSnapshotReader.Clone(row));

    /// <summary>
    /// Every assertion below was run against the shipped snapshot before it was
    /// written, so construction cannot fail on the recovered data. Four of them
    /// are deliberately looser than the raid equivalents, because the data says
    /// so: skill groups may publish no rows (13 do), enemy_level_zones.boss_id
    /// may be 0 (180 rows), event phase stage slots may be 0 (most are), and
    /// summon deck slot 5 is absent from every row.
    /// </summary>
    private void Validate()
    {
        if (totalWars.Count == 0)
        {
            throw new InvalidOperationException("The recovered total war snapshot publishes no total wars.");
        }

        ValidatePhasesAndStages();
        ValidateEnemies();
        ValidateDrops();
        ValidatePieces();
    }

    private void ValidatePhasesAndStages()
    {
        foreach (var (totalWarId, phaseRows) in phasesByTotalWar)
        {
            RequireTotalWar(totalWarId, "event phase");

            var seen = new HashSet<int>();
            foreach (var row in phaseRows)
            {
                var eventPhase = RecoveredSnapshotReader.ReadInt(
                    row, "event_phase", "total war event phase");
                if (eventPhase is < 1 or > MaxEventPhase)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war {totalWarId} declares event phase {eventPhase}.");
                }

                if (!seen.Add(eventPhase))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war {totalWarId} repeats event phase {eventPhase}.");
                }
            }
        }

        foreach (var totalWarId in totalWarsById.Keys)
        {
            if (!phasesByTotalWar.ContainsKey(totalWarId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war {totalWarId} has no event phases.");
            }

            if (!stageIdsByTotalWar.ContainsKey(totalWarId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war {totalWarId} has no stages.");
            }

            if (!jackpotByTotalWar.ContainsKey(totalWarId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war {totalWarId} has no jackpot setting.");
            }

            var limitSkillStageId = RecoveredSnapshotReader.ReadInt(
                totalWarsById[totalWarId], "limit_skill_stage_id", "total war");
            if (limitSkillStageId != 0 && !stagesById.ContainsKey(limitSkillStageId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war {totalWarId} references unknown limit skill stage " +
                    $"{limitSkillStageId}.");
            }
        }

        foreach (var (stageId, owner) in ownerByStage)
        {
            if (!stagesById.ContainsKey(stageId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war event phase references unknown stage {stageId}.");
            }

            RequireTotalWar(owner.TotalWarId, "event phase stage slot");
        }

        // stages has no owning column, so an orphan stage would silently become
        // unreachable rather than failing a reference check. All 51 are claimed.
        foreach (var stageId in stagesById.Keys)
        {
            if (!ownerByStage.ContainsKey(stageId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war stage {stageId} is claimed by no event phase.");
            }
        }

        foreach (var row in stages)
        {
            var stageId = RecoveredSnapshotReader.ReadInt(row, "id", "total war stage");

            var enemyId = RecoveredSnapshotReader.ReadInt(row, "boss_enemy_id", "total war stage");
            if (!enemiesById.ContainsKey(enemyId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war stage {stageId} references unknown enemy {enemyId}.");
            }

            var conditionGroupId = RecoveredSnapshotReader.ReadInt(
                row, "boss_growth_condition_group_id", "total war stage");
            if (!growthConditionsByGroup.ContainsKey(conditionGroupId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war stage {stageId} references unknown boss growth " +
                    $"condition group {conditionGroupId}.");
            }

            var dropBoxGroupId = RecoveredSnapshotReader.ReadInt(
                row, "reward_drop_box_group_id", "total war stage");
            if (!dropBoxesByGroup.ContainsKey(dropBoxGroupId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war stage {stageId} references unknown drop box group " +
                    $"{dropBoxGroupId}.");
            }

            if (RecoveredSnapshotReader.ReadInt(row, "reward_drop_num", "total war stage") < 0)
            {
                throw new InvalidOperationException(
                    $"The recovered total war stage {stageId} awards a negative number of drops.");
            }
        }

        foreach (var (conditionGroupId, rows) in growthConditionsByGroup)
        {
            if (RecoveredSnapshotReader.ReadInt(
                    rows[0], "level_min", "total war boss growth condition") != 1)
            {
                throw new InvalidOperationException(
                    $"The recovered total war boss growth condition group {conditionGroupId} has no " +
                    "row starting at level 1.");
            }

            var levels = new HashSet<int>();
            foreach (var row in rows)
            {
                if (!levels.Add(RecoveredSnapshotReader.ReadInt(
                        row, "level_min", "total war boss growth condition")))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war boss growth condition group {conditionGroupId} " +
                        "repeats a level_min.");
                }

                if (RecoveredSnapshotReader.ReadLong(
                        row, "condition_value", "total war boss growth condition") < 0)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war boss growth condition group {conditionGroupId} " +
                        "contains a negative condition value.");
                }
            }
        }
    }

    private void ValidateEnemies()
    {
        foreach (var row in enemies)
        {
            var enemyId = RecoveredSnapshotReader.ReadInt(row, "id", "total war enemy");
            var groupId = RecoveredSnapshotReader.ReadInt(row, "level_zone_group_id", "total war enemy");
            if (!zonesByGroup.ContainsKey(groupId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war enemy {enemyId} references unknown level zone group " +
                    $"{groupId}.");
            }
        }

        foreach (var (groupId, zoneRows) in zonesByGroup)
        {
            if (!enemiesById.ContainsKey(groupId) && !enemies.Any(row =>
                    RecoveredSnapshotReader.ReadInt(row, "level_zone_group_id", "total war enemy") ==
                    groupId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war level zone group {groupId} belongs to no enemy.");
            }

            var expected = 1;
            foreach (var row in zoneRows)
            {
                var start = RecoveredSnapshotReader.ReadInt(
                    row, "level_start", "total war enemy level zone");
                var end = RecoveredSnapshotReader.ReadInt(
                    row, "level_end", "total war enemy level zone");
                if (start != expected || end < start)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war level zone group {groupId} is not contiguous at " +
                        $"level {start}.");
                }

                expected = end + 1;

                if (RecoveredSnapshotReader.ReadLong(row, "strength_min", "total war enemy level zone") >
                    RecoveredSnapshotReader.ReadLong(row, "strength_max", "total war enemy level zone"))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war level zone group {groupId} inverts a strength range.");
                }

                var growthParameterId = RecoveredSnapshotReader.ReadInt(
                    row, "growth_parameter_id", "total war enemy level zone");
                if (!growthById.ContainsKey(growthParameterId))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war level zone group {groupId} references unknown " +
                        $"growth parameter {growthParameterId}.");
                }

                // 0 is the "this zone has no boss row" sentinel on 180 of the
                // 350 zones, so only non-zero ids are resolved.
                var bossId = RecoveredSnapshotReader.ReadInt(row, "boss_id", "total war enemy level zone");
                if (bossId != 0 && !bossesById.ContainsKey(bossId))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war level zone group {groupId} references unknown boss " +
                        $"{bossId}.");
                }
            }
        }

        // Thirteen skill groups publish no rows; that is legal. What must hold
        // is that every group WITH rows is reachable from a level zone, so no
        // skill data is stranded.
        foreach (var skillGroupId in skillsByGroup.Keys)
        {
            if (!declaredSkillGroups.Contains(skillGroupId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war skill group {skillGroupId} is referenced by no level zone.");
            }
        }

        foreach (var row in summonDecks)
        {
            var deckId = RecoveredSnapshotReader.ReadInt(row, "id", "total war summon deck");
            if (!enemiesById.ContainsKey(deckId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war summon deck {deckId} is not an enemy id.");
            }

            for (var slot = 1; slot <= SummonDeckSlots; slot++)
            {
                var enemyId = RecoveredSnapshotReader.ReadOptionalInt(
                    row, $"enemy_id_{slot}", "total war summon deck");
                if (enemyId != 0 && !enemiesById.ContainsKey(enemyId))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war summon deck {deckId} references unknown enemy " +
                        $"{enemyId}.");
                }
            }
        }
    }

    private void ValidateDrops()
    {
        foreach (var (groupId, boxRows) in dropBoxesByGroup)
        {
            var expected = 1;
            foreach (var row in boxRows)
            {
                var start = RecoveredSnapshotReader.ReadInt(row, "level_start", "total war drop box");
                var end = RecoveredSnapshotReader.ReadInt(row, "level_end", "total war drop box");
                if (start != expected || end < start)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war drop box group {groupId} is not contiguous at level " +
                        $"{start}.");
                }

                expected = end + 1;

                var elementGroupId = RecoveredSnapshotReader.ReadInt(
                    row, "drop_element_group_id", "total war drop box");
                if (!dropElementsByGroup.ContainsKey(elementGroupId))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war drop box group {groupId} references unknown drop " +
                        $"element group {elementGroupId}.");
                }
            }
        }

        // The drop box segments and the level zone segments share one layout, so
        // any level Resolve accepts also has a drop segment. Checking the
        // ceilings is enough to keep that true in a future snapshot.
        var zoneCeiling = zonesByGroup.Values.Max(rows => rows.Max(row =>
            RecoveredSnapshotReader.ReadInt(row, "level_end", "total war enemy level zone")));
        foreach (var (groupId, boxRows) in dropBoxesByGroup)
        {
            var dropCeiling = boxRows.Max(row =>
                RecoveredSnapshotReader.ReadInt(row, "level_end", "total war drop box"));
            if (dropCeiling < zoneCeiling)
            {
                throw new InvalidOperationException(
                    $"The recovered total war drop box group {groupId} stops at level {dropCeiling} " +
                    $"but its level zones reach {zoneCeiling}.");
            }
        }

        foreach (var (elementGroupId, elementRows) in dropElementsByGroup)
        {
            var hasNormal = false;
            var hasSpecial = false;

            foreach (var row in elementRows)
            {
                var id = RecoveredSnapshotReader.ReadInt(row, "id", "total war drop element");

                var dropType = RecoveredSnapshotReader.ReadInt(row, "drop_type", "total war drop element");
                switch (dropType)
                {
                    case NormalDropType:
                        hasNormal = true;
                        break;
                    case SpecialDropType:
                        hasSpecial = true;
                        break;
                    default:
                        throw new InvalidOperationException(
                            $"The recovered total war drop element {id} declares unknown drop type " +
                            $"{dropType}.");
                }

                if (RecoveredSnapshotReader.ReadLong(row, "weight_start", "total war drop element") < 0 ||
                    RecoveredSnapshotReader.ReadLong(row, "weight_end", "total war drop element") < 0)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war drop element group {elementGroupId} contains a " +
                        "negative weight.");
                }

                if (RecoveredSnapshotReader.ReadLong(row, "element_num", "total war drop element") < 1)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war drop element {id} awards nothing.");
                }

                if (RecoveredSnapshotReader.ReadInt(row, "element_type", "total war drop element") !=
                    PieceElementType)
                {
                    continue;
                }

                var generatorId = RecoveredSnapshotReader.ReadInt(
                    row, "element_id", "total war drop element");
                if (!randomGeneratorsById.ContainsKey(generatorId))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war drop element {id} awards unknown piece generator " +
                        $"{generatorId}.");
                }
            }

            // Both pools are populated in every one of the 150 groups, so a
            // caller can always roll either kind.
            if (!hasNormal || !hasSpecial)
            {
                throw new InvalidOperationException(
                    $"The recovered total war drop element group {elementGroupId} is missing the " +
                    $"{(hasNormal ? "special" : "normal")} pool.");
            }
        }
    }

    private void ValidatePieces()
    {
        // Unlike the raid snapshot, where 10 of the 1130 generators are never
        // dropped, every total war generator is reachable from a drop element.
        var reachable = dropElements
            .Where(row => RecoveredSnapshotReader.ReadInt(
                row, "element_type", "total war drop element") == PieceElementType)
            .Select(row => RecoveredSnapshotReader.ReadInt(row, "element_id", "total war drop element"))
            .ToHashSet();

        foreach (var row in pieceRandomGenerators)
        {
            var id = RecoveredSnapshotReader.ReadInt(row, "id", "total war piece random generator");
            RequireTotalWar(
                RecoveredSnapshotReader.ReadInt(row, "totalwar_id", "total war piece random generator"),
                "piece random generator");

            var elementId = RecoveredSnapshotReader.ReadInt(
                row, "totalwar_piece_element_id", "total war piece random generator");
            if (!elementsById.ContainsKey(elementId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war piece random generator {id} references unknown element " +
                    $"{elementId}.");
            }

            if (RecoveredSnapshotReader.ReadInt(row, "rarity", "total war piece random generator") < 1)
            {
                throw new InvalidOperationException(
                    $"The recovered total war piece random generator {id} declares a non-positive rarity.");
            }

            if (!reachable.Contains(id))
            {
                throw new InvalidOperationException(
                    $"The recovered total war piece random generator {id} is awarded by no drop element.");
            }
        }

        foreach (var row in pieceFixedGenerators)
        {
            var id = RecoveredSnapshotReader.ReadInt(row, "id", "total war piece fixed generator");
            RequireTotalWar(
                RecoveredSnapshotReader.ReadInt(row, "totalwar_id", "total war piece fixed generator"),
                "piece fixed generator");

            var elementId = RecoveredSnapshotReader.ReadInt(
                row, "totalwar_piece_element_id", "total war piece fixed generator");
            if (!elementsById.ContainsKey(elementId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war piece fixed generator {id} references unknown element " +
                    $"{elementId}.");
            }

            var effectId = RecoveredSnapshotReader.ReadInt(
                row, "totalwar_piece_effect_id", "total war piece fixed generator");
            if (!effectsById.ContainsKey(effectId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war piece fixed generator {id} references unknown effect " +
                    $"{effectId}.");
            }

            if (RecoveredSnapshotReader.ReadInt(row, "cost", "total war piece fixed generator") < 0 ||
                RecoveredSnapshotReader.ReadInt(row, "effect_size", "total war piece fixed generator") < 0)
            {
                throw new InvalidOperationException(
                    $"The recovered total war piece fixed generator {id} declares a negative cost or " +
                    "effect size.");
            }
        }

        foreach (var ((totalWarId, elementId), rows) in combinationsByElement)
        {
            RequireTotalWar(totalWarId, "piece combination");
            if (!elementsById.ContainsKey(elementId))
            {
                throw new InvalidOperationException(
                    $"The recovered total war piece combinations reference unknown element {elementId}.");
            }

            var priorities = new HashSet<int>();
            foreach (var row in rows)
            {
                if (!priorities.Add(RecoveredSnapshotReader.ReadInt(
                        row, "priority", "total war piece combination")))
                {
                    throw new InvalidOperationException(
                        $"The recovered total war {totalWarId} element {elementId} combinations repeat " +
                        "a priority.");
                }

                if (RecoveredSnapshotReader.ReadInt(
                        row, "condition_set_num", "total war piece combination") < 1)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war {totalWarId} element {elementId} combination " +
                        "requires no pieces.");
                }

                if (RecoveredSnapshotReader.ReadInt(
                        row, "assessment_score", "total war piece combination") < 0)
                {
                    throw new InvalidOperationException(
                        $"The recovered total war {totalWarId} element {elementId} combination scores " +
                        "negative.");
                }

                for (var slot = 1; slot <= 3; slot++)
                {
                    var effectId = RecoveredSnapshotReader.ReadOptionalInt(
                        row, $"totalwar_piece_effect_id_{slot}", "total war piece combination");
                    if (effectId != 0 && !effectsById.ContainsKey(effectId))
                    {
                        throw new InvalidOperationException(
                            $"The recovered total war {totalWarId} element {elementId} combination " +
                            $"references unknown effect {effectId}.");
                    }
                }
            }
        }
    }

    private void RequireTotalWar(int totalWarId, string rowKind)
    {
        if (!totalWarsById.ContainsKey(totalWarId))
        {
            throw new InvalidOperationException(
                $"The recovered total war {rowKind} references unknown total war {totalWarId}.");
        }
    }
}

internal sealed record TotalWarDefinition(
    int Id,
    int EventGroupId,
    int LimitSkillStageId,
    int LimitSkillMessageGroupId,
    string LimitSkillBackgroundImagePath,
    string AssessmentEndTime,
    JsonObject Row);

/// <summary>
/// Where a stage sits, recovered from event_phases rather than from the stages
/// table, which has no owning column. <paramref name="Slot"/> is the
/// totalwar_stage_id_N column the stage was listed in.
/// </summary>
internal sealed record TotalWarStageOwner(int TotalWarId, int EventPhase, int Slot);

internal sealed record TotalWarEventPhase(
    int Id,
    int TotalWarId,
    int EventPhase,
    IReadOnlyList<int> StageIds,
    int ScoreCommitCost,
    int RewardEventPoint,
    int RewardSkillPoint,
    string ConditionDisplayStartTime,
    JsonObject Row);

internal sealed record TotalWarStage(
    int Id,
    string Name,
    int BossEnemyId,
    int BossGrowthConditionGroupId,
    int RewardDropBoxGroupId,
    int RewardDropNum,
    int RewardUserExp,
    int RewardUnitExp,
    int TimeLimit,
    int FieldBackgroundId,
    int BossPlacementPattern,
    int CameraPattern,
    int ProloguePerformanceGroupId,
    JsonObject Row);

internal sealed record TotalWarEnemy(
    int Id,
    long UnitId,
    int EnemyType,
    int LevelZoneGroupId,
    string Name,
    IReadOnlyList<int> WeakAttributes,
    JsonObject Row);

internal sealed record TotalWarEnemyLevelZone(
    int Id,
    int LevelZoneGroupId,
    int LevelStart,
    int LevelEnd,
    int InternalLevel,
    int SkillGroupId,
    int GrowthParameterId,
    int BossId,
    long StrengthMin,
    long StrengthMax,
    int AttackCoolTime,
    int AttackMotionSpeed,
    JsonObject Row);

internal sealed record TotalWarEnemyGrowth(
    int Id,
    long GrowthMaxHpValue,
    long GrowthMaxHpRate,
    long GrowthAttackValue,
    long GrowthAttackRate,
    long GrowthEffectDamageHp,
    JsonObject Row);

internal sealed record TotalWarEnemySkill(
    int Id,
    int GroupId,
    long SkillId,
    int SkillLevel,
    int SkillStepMax,
    JsonObject Row);

internal sealed record TotalWarBoss(
    int Id,
    int KillerSkillLevelCondition,
    int KillerSkillLevelGauge,
    int KillerSkillElapsedTimeGauge,
    IReadOnlyList<int> KillerSkillStepPatterns,
    JsonObject Row);

internal sealed record TotalWarBossGrowthCondition(
    int Id,
    int ConditionGroupId,
    int LevelMin,
    long ConditionValue,
    JsonObject Row);

/// <summary>
/// Everything a stage clear needs at one challenge level. <paramref name="Boss"/>
/// is null when the level zone in force carries the boss_id 0 sentinel, and
/// <paramref name="Skills"/> is empty for the thirteen skill groups that publish
/// no rows.
/// </summary>
internal sealed record TotalWarChallenge(
    TotalWarDefinition TotalWar,
    TotalWarStageOwner Owner,
    TotalWarStage Stage,
    int Level,
    TotalWarEnemy Enemy,
    TotalWarEnemyLevelZone Zone,
    TotalWarEnemyGrowth Growth,
    IReadOnlyList<TotalWarEnemySkill> Skills,
    TotalWarBoss? Boss,
    TotalWarBossGrowthCondition BossGrowthCondition,
    IReadOnlyList<int> SummonDeck);

internal sealed record TotalWarDropCandidate(
    int Id,
    int DropType,
    int ElementType,
    long ElementId,
    long ElementNum,
    int PreviewPriority,
    long Weight,
    JsonObject Row);

internal sealed record TotalWarDropPlan(
    int PickCount,
    int DropType,
    IReadOnlyList<PlayerAssetMutation> Assets,
    IReadOnlyList<int> PieceGeneratorIds);

/// <summary>
/// A rolled piece. <paramref name="HasOfficialProfile"/> records whether cost and
/// effect came from a piece_fixed_generators row (official) or from the rarity
/// fallback described on <see cref="RecoveredTotalWarCatalog.CreatePiece"/>.
/// </summary>
internal sealed record TotalWarPieceGrant(
    int TotalWarId,
    int GeneratorId,
    int ElementId,
    int Rarity,
    int Cost,
    int EffectId,
    int EffectSize,
    int EffectValue,
    bool HasOfficialProfile);

internal sealed record TotalWarPieceSlot(int ElementId, int Rarity);

internal sealed record TotalWarKaleidoscopeEffect(int EffectId, int EffectValue);

internal sealed record TotalWarKaleidoscopeCombination(
    int ElementId,
    int Priority,
    int AssessmentScore,
    IReadOnlyList<TotalWarKaleidoscopeEffect> Effects,
    JsonObject Row);

internal sealed record TotalWarKaleidoscopeAssessment(
    int TotalScore,
    IReadOnlyList<TotalWarKaleidoscopeCombination> Combinations);
