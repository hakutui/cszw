using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace LostFlag.Server.Storage;

/// <summary>
/// Reads the recovered 7.4.0 raid (討伐) Master snapshot: 17 raids, their level
/// zones and phases, the boss units that spawn in them, the weighted drop tables,
/// and the four kaleidoscope piece tables.
///
/// The snapshot carries eighteen keys. Seventeen are Master tables (matching the
/// seventeen rows of source_tables); kaleidoscope_assessments really does ship
/// zero rows and must not be treated as corruption.
///
/// Scheduling is deliberately out of scope. raids.assessment_end_time and
/// level_zones.period_*_time are carried through verbatim and not enforced here,
/// matching <see cref="RecoveredRuinExplorationCatalog"/> and
/// <see cref="RecoveredArtifactCatalog"/>: publication windows belong to the
/// event release tables, not to a Master reader.
/// </summary>
internal sealed class RecoveredRaidCatalog
{
    public const string FileName = "recovered-raid-740.json";

    /// <summary>
    /// effective_drop_boxes.reward_type for a kaleidoscope piece. The reward_id
    /// of such a row is a piece_random_generators id, not a player asset id, so
    /// these rows leave the drop table as generator ids rather than mutations.
    /// </summary>
    public const int PieceRewardType = 7012;

    /// <summary>
    /// The basis of phase_N_weight_additional_value. Master uses 10000 for "no
    /// adjustment"; the recovered rows span 5000..90000 and never contain 0.
    /// </summary>
    public const int PhaseWeightScale = 10_000;

    /// <summary>Highest phase_no the snapshot uses, and the number of phase_N columns.</summary>
    public const int MaxPhaseNo = 3;

    private const string Kind = "raid";

    private readonly JsonObject snapshot;

    private readonly IReadOnlyList<JsonObject> raids;
    private readonly IReadOnlyList<JsonObject> levelZones;
    private readonly IReadOnlyList<JsonObject> levelZonePhases;
    private readonly IReadOnlyList<JsonObject> units;
    private readonly IReadOnlyList<JsonObject> unitGrowthParameters;
    private readonly IReadOnlyList<JsonObject> skills;
    private readonly IReadOnlyList<JsonObject> bossBerserks;
    private readonly IReadOnlyList<JsonObject> dropBoxes;
    private readonly IReadOnlyList<JsonObject> effectiveDropBoxes;
    private readonly IReadOnlyList<JsonObject> dropSuccessGroups;
    private readonly IReadOnlyList<JsonObject> jackpotSettings;
    private readonly IReadOnlyList<JsonObject> pieceElements;
    private readonly IReadOnlyList<JsonObject> pieceEffects;
    private readonly IReadOnlyList<JsonObject> pieceCombinations;
    private readonly IReadOnlyList<JsonObject> pieceFixedGenerators;
    private readonly IReadOnlyList<JsonObject> pieceRandomGenerators;
    private readonly IReadOnlyList<JsonObject> kaleidoscopeAssessments;
    private readonly IReadOnlyList<JsonObject> sourceTables;

    private readonly IReadOnlyDictionary<int, JsonObject> raidsById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> zonesByRaid;
    private readonly IReadOnlyDictionary<(int RaidId, int LevelZoneId), IReadOnlyList<JsonObject>> phasesByZone;
    private readonly IReadOnlyDictionary<int, JsonObject> unitsById;
    private readonly IReadOnlyDictionary<int, JsonObject> growthByGroup;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> skillsByGroup;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> berserksByGroup;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> dropsByRaid;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<JsonObject>> successGroupsByRaid;
    private readonly IReadOnlyDictionary<int, JsonObject> jackpotByRaid;
    private readonly IReadOnlyDictionary<int, JsonObject> elementsById;
    private readonly IReadOnlyDictionary<int, JsonObject> effectsById;
    private readonly IReadOnlyDictionary<int, JsonObject> randomGeneratorsById;
    private readonly IReadOnlyDictionary<(int RaidId, int ElementId, int Rarity), IReadOnlyList<JsonObject>> fixedByTriple;
    private readonly IReadOnlyDictionary<(int RaidId, int ElementId), IReadOnlyList<JsonObject>> combinationsByElement;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<int>> fixedCostsByRarity;
    private readonly int fallbackPieceCost;
    private readonly CompatiblePieceProfileResolver compatibleProfiles;

    public RecoveredRaidCatalog(IWebHostEnvironment env)
        : this(RecoveredSnapshotReader.LoadRoot(env, FileName, Kind))
    {
    }

    internal RecoveredRaidCatalog(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        snapshot = RecoveredSnapshotReader.Clone(root);

        raids = RecoveredSnapshotReader.ReadObjects(snapshot, "raids", Kind);
        levelZones = RecoveredSnapshotReader.ReadObjects(snapshot, "level_zones", Kind);
        levelZonePhases = RecoveredSnapshotReader.ReadObjects(snapshot, "level_zone_phases", Kind);
        units = RecoveredSnapshotReader.ReadObjects(snapshot, "units", Kind);
        unitGrowthParameters = RecoveredSnapshotReader.ReadObjects(snapshot, "unit_growth_parameters", Kind);
        skills = RecoveredSnapshotReader.ReadObjects(snapshot, "skills", Kind);
        bossBerserks = RecoveredSnapshotReader.ReadObjects(snapshot, "boss_berserks", Kind);
        dropBoxes = RecoveredSnapshotReader.ReadObjects(snapshot, "drop_boxes", Kind);
        effectiveDropBoxes = RecoveredSnapshotReader.ReadObjects(snapshot, "effective_drop_boxes", Kind);
        dropSuccessGroups = RecoveredSnapshotReader.ReadObjects(snapshot, "drop_success_groups", Kind);
        jackpotSettings = RecoveredSnapshotReader.ReadObjects(snapshot, "jackpot_settings", Kind);
        pieceElements = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_elements", Kind);
        pieceEffects = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_effects", Kind);
        pieceCombinations = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_combinations", Kind);
        pieceFixedGenerators = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_fixed_generators", Kind);
        pieceRandomGenerators = RecoveredSnapshotReader.ReadObjects(snapshot, "piece_random_generators", Kind);
        kaleidoscopeAssessments = RecoveredSnapshotReader.ReadObjects(snapshot, "kaleidoscope_assessments", Kind);
        sourceTables = RecoveredSnapshotReader.ReadObjects(snapshot, "source_tables", Kind);

        raidsById = RecoveredSnapshotReader.Index(raids, "id", "raid");
        unitsById = RecoveredSnapshotReader.Index(units, "id", "raid unit");
        elementsById = RecoveredSnapshotReader.Index(pieceElements, "id", "raid piece element");
        effectsById = RecoveredSnapshotReader.Index(pieceEffects, "id", "raid piece effect");
        randomGeneratorsById = RecoveredSnapshotReader.Index(
            pieceRandomGenerators, "id", "raid piece random generator");

        zonesByRaid = GroupSorted(levelZones, "raid_id", "raid level zone", "level_start");
        skillsByGroup = GroupSorted(skills, "raid_skill_group_id", "raid skill", "skill_level");
        berserksByGroup = GroupSorted(bossBerserks, "berserk_group_id", "raid boss berserk", "berserk_level");
        dropsByRaid = GroupSorted(effectiveDropBoxes, "raid_id", "raid drop box", "id");
        successGroupsByRaid = GroupSorted(dropSuccessGroups, "raid_id", "raid drop success group", "level_start");

        // unit_growth_parameters ships exactly one row per group (228 rows /
        // 228 groups), so this is a plain id index rather than a group map.
        var growth = new Dictionary<int, JsonObject>();
        foreach (var row in unitGrowthParameters)
        {
            var group = RecoveredSnapshotReader.ReadInt(
                row, "raid_unit_growth_group_id", "raid unit growth parameter");
            if (!growth.TryAdd(group, row))
            {
                throw new InvalidOperationException(
                    $"The recovered raid unit growth group {group} contains more than one row.");
            }
        }

        growthByGroup = new ReadOnlyDictionary<int, JsonObject>(growth);

        // jackpot_settings ships one row per raid, but raid 1 has no row at all:
        // the first event predates the jackpot feature. A missing row is legal.
        var jackpots = new Dictionary<int, JsonObject>();
        foreach (var row in jackpotSettings)
        {
            var raidId = RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid jackpot setting");
            if (!jackpots.TryAdd(raidId, row))
            {
                throw new InvalidOperationException(
                    $"The recovered raid jackpot settings contain more than one row for raid {raidId}.");
            }
        }

        jackpotByRaid = new ReadOnlyDictionary<int, JsonObject>(jackpots);

        var phases = new Dictionary<(int, int), List<JsonObject>>();
        foreach (var row in levelZonePhases)
        {
            var key = (
                RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid level zone phase"),
                RecoveredSnapshotReader.ReadInt(row, "level_zone_id", "raid level zone phase"));
            if (!phases.TryGetValue(key, out var bucket))
            {
                bucket = [];
                phases.Add(key, bucket);
            }

            bucket.Add(row);
        }

        phasesByZone = new ReadOnlyDictionary<(int, int), IReadOnlyList<JsonObject>>(
            phases.ToDictionary(
                pair => pair.Key,
                pair => RecoveredSnapshotReader.ReadOnly(pair.Value.OrderBy(
                    row => RecoveredSnapshotReader.ReadInt(row, "phase_no", "raid level zone phase")))));

        var fixedRows = new Dictionary<(int, int, int), List<JsonObject>>();
        foreach (var row in pieceFixedGenerators)
        {
            var key = (
                RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid piece fixed generator"),
                RecoveredSnapshotReader.ReadInt(row, "raid_piece_element_id", "raid piece fixed generator"),
                RecoveredSnapshotReader.ReadInt(row, "rarity", "raid piece fixed generator"));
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
                    row => RecoveredSnapshotReader.ReadInt(row, "id", "raid piece fixed generator")))));

        var combinations = new Dictionary<(int, int), List<JsonObject>>();
        foreach (var row in pieceCombinations)
        {
            var key = (
                RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid piece combination"),
                RecoveredSnapshotReader.ReadInt(row, "raid_piece_element_id", "raid piece combination"));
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
                    row => RecoveredSnapshotReader.ReadInt(row, "priority", "raid piece combination")))));

        var costs = new Dictionary<int, List<int>>();
        foreach (var row in pieceFixedGenerators)
        {
            var rarity = RecoveredSnapshotReader.ReadInt(row, "rarity", "raid piece fixed generator");
            var cost = RecoveredSnapshotReader.ReadInt(row, "cost", "raid piece fixed generator");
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
                RecoveredSnapshotReader.ReadInt(row, "cost", "raid piece fixed generator"));

        compatibleProfiles = CompatiblePieceProfileResolver.FromRaid(pieceFixedGenerators, effectsById);

        Validate();
    }

    public IReadOnlyList<JsonObject> Raids => Copy(raids);

    public IReadOnlyList<JsonObject> LevelZones => Copy(levelZones);

    public IReadOnlyList<JsonObject> LevelZonePhases => Copy(levelZonePhases);

    public IReadOnlyList<JsonObject> Units => Copy(units);

    public IReadOnlyList<JsonObject> UnitGrowthParameters => Copy(unitGrowthParameters);

    public IReadOnlyList<JsonObject> Skills => Copy(skills);

    public IReadOnlyList<JsonObject> BossBerserks => Copy(bossBerserks);

    /// <summary>
    /// The raw drop_boxes table. Its rows are identical to
    /// <see cref="EffectiveDropBoxes"/> apart from the id column, so every roll
    /// reads the effective table; this one is exposed only for parity with the
    /// snapshot.
    /// </summary>
    public IReadOnlyList<JsonObject> DropBoxes => Copy(dropBoxes);

    public IReadOnlyList<JsonObject> EffectiveDropBoxes => Copy(effectiveDropBoxes);

    public IReadOnlyList<JsonObject> DropSuccessGroups => Copy(dropSuccessGroups);

    public IReadOnlyList<JsonObject> JackpotSettings => Copy(jackpotSettings);

    public IReadOnlyList<JsonObject> PieceElements => Copy(pieceElements);

    public IReadOnlyList<JsonObject> PieceEffects => Copy(pieceEffects);

    public IReadOnlyList<JsonObject> PieceCombinations => Copy(pieceCombinations);

    public IReadOnlyList<JsonObject> PieceFixedGenerators => Copy(pieceFixedGenerators);

    public IReadOnlyList<JsonObject> PieceRandomGenerators => Copy(pieceRandomGenerators);

    /// <summary>Ships zero rows in the recovered snapshot. See the class remarks.</summary>
    public IReadOnlyList<JsonObject> KaleidoscopeAssessments => Copy(kaleidoscopeAssessments);

    public IReadOnlyList<JsonObject> SourceTables => Copy(sourceTables);

    public IReadOnlyList<int> RaidIds =>
        RecoveredSnapshotReader.ReadOnly<int>(raidsById.Keys.OrderBy(id => id));

    public bool TryGetRaid(int raidId, out RaidDefinition definition)
    {
        if (raidsById.TryGetValue(raidId, out var row))
        {
            definition = ReadRaid(row);
            return true;
        }

        definition = null!;
        return false;
    }

    public RaidDefinition Raid(int raidId) =>
        TryGetRaid(raidId, out var definition)
            ? definition
            : throw new InvalidOperationException($"The recovered raid snapshot has no raid {raidId}.");

    public JsonObject? Jackpot(int raidId) =>
        jackpotByRaid.TryGetValue(raidId, out var row) ? RecoveredSnapshotReader.Clone(row) : null;

    public RaidUnit Unit(int unitId) =>
        unitsById.TryGetValue(unitId, out var row)
            ? ReadUnit(row)
            : throw new InvalidOperationException($"The recovered raid snapshot has no unit {unitId}.");

    public RaidUnitGrowth Growth(int growthGroupId) =>
        growthByGroup.TryGetValue(growthGroupId, out var row)
            ? ReadGrowth(row)
            : throw new InvalidOperationException(
                $"The recovered raid snapshot has no unit growth group {growthGroupId}.");

    public IReadOnlyList<RaidSkill> SkillGroup(int skillGroupId) =>
        skillsByGroup.TryGetValue(skillGroupId, out var rows)
            ? RecoveredSnapshotReader.ReadOnly(rows.Select(ReadSkill))
            : throw new InvalidOperationException(
                $"The recovered raid snapshot has no skill group {skillGroupId}.");

    public IReadOnlyList<RaidBerserk> BerserkGroup(int berserkGroupId) =>
        berserksByGroup.TryGetValue(berserkGroupId, out var rows)
            ? RecoveredSnapshotReader.ReadOnly(rows.Select(ReadBerserk))
            : throw new InvalidOperationException(
                $"The recovered raid snapshot has no berserk group {berserkGroupId}.");

    /// <summary>
    /// Resolves the level zone a challenge level falls into, together with the
    /// phases that zone actually runs.
    ///
    /// Four zones (raids 15 and 16) carry phase rows beyond their max_phase_no,
    /// so the phase list is filtered rather than trusted wholesale: Master
    /// publishes max_phase_no as the authority and leaves the extra rows behind
    /// from an earlier balance pass.
    /// </summary>
    public RaidChallenge Resolve(int raidId, int level)
    {
        var raid = Raid(raidId);
        if (!zonesByRaid.TryGetValue(raidId, out var zoneRows))
        {
            throw new InvalidOperationException($"The recovered raid {raidId} has no level zones.");
        }

        var zoneRow = zoneRows.FirstOrDefault(row =>
            RecoveredSnapshotReader.ReadInt(row, "level_start", "raid level zone") <= level &&
            level <= RecoveredSnapshotReader.ReadInt(row, "level_end", "raid level zone"));
        if (zoneRow is null)
        {
            throw new InvalidOperationException(
                $"The recovered raid {raidId} has no level zone covering level {level}.");
        }

        var zone = ReadZone(zoneRow);
        var phaseRows = phasesByZone.TryGetValue((raidId, zone.LevelZoneId), out var found)
            ? found
            : throw new InvalidOperationException(
                $"The recovered raid {raidId} level zone {zone.LevelZoneId} has no phases.");

        var phases = RecoveredSnapshotReader.ReadOnly(phaseRows
            .Where(row =>
                RecoveredSnapshotReader.ReadInt(row, "phase_no", "raid level zone phase") <= zone.MaxPhaseNo)
            .Select(ReadPhase));

        return new RaidChallenge(raid, zone, level, phases);
    }

    /// <summary>
    /// How many drop rolls a phase awards. drop_success_groups has no level_end
    /// column: each row opens at its level_start and stays in force until the
    /// next row, so the row in force is the one with the greatest level_start at
    /// or below the challenge level. Every raid has a row starting at level 1, so
    /// a lookup can only miss when the raid id itself is unknown.
    ///
    /// Phases 2 and 3 legitimately award 0 picks in the low level bands.
    /// </summary>
    public int PickCount(int raidId, int level, int phaseNo)
    {
        RequirePhaseNo(phaseNo);
        if (!successGroupsByRaid.TryGetValue(raidId, out var rows))
        {
            throw new InvalidOperationException($"The recovered raid {raidId} has no drop success groups.");
        }

        JsonObject? inForce = null;
        foreach (var row in rows)
        {
            if (RecoveredSnapshotReader.ReadInt(row, "level_start", "raid drop success group") > level)
            {
                break;
            }

            inForce = row;
        }

        if (inForce is null)
        {
            throw new InvalidOperationException(
                $"The recovered raid {raidId} has no drop success group covering level {level}.");
        }

        return RecoveredSnapshotReader.ReadInt(
            inForce, $"phase_{phaseNo}_pick_num", "raid drop success group");
    }

    /// <summary>
    /// Rolls the drops a cleared phase awards.
    ///
    /// Non-piece rewards come back as <see cref="PlayerAssetMutation"/> triples
    /// exactly as Master states them; piece rewards come back as
    /// piece_random_generators ids for the caller to feed to
    /// <see cref="CreatePiece"/>.
    ///
    /// Unlike <see cref="RecoveredRuinExplorationCatalog"/> this catalog does not
    /// run rewards through <see cref="PlayerAssetPolicy.IsSupported"/>. Piece
    /// rewards use reward_type 7012, which the policy does not recognise, so
    /// copying the ruin check would throw while the catalog is being constructed
    /// and stop the server from starting. The non-piece rows were checked
    /// against the policy off-line instead and all pass: the snapshot only ever
    /// pays (1101, 0), (2501, 32001) and (2201, 3000003). Enforcement belongs to
    /// the flow that spends the result, where a rejection fails one request
    /// rather than the whole process.
    ///
    /// Picks are independent draws from the same table, matching the ruin roll
    /// loop; Master publishes no without-replacement marker.
    /// </summary>
    public RaidDropPlan RollDrops(int raidId, int level, int phaseNo, Func<int, int>? choose = null,
        int? numberOfRolls = null)
    {
        var pickCount = numberOfRolls ?? PickCount(raidId, level, phaseNo);
        if (pickCount is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(numberOfRolls));
        var candidates = DropCandidates(raidId, level, phaseNo);

        var assets = new List<PlayerAssetMutation>();
        var pieces = new List<int>();
        if (pickCount <= 0)
        {
            return new RaidDropPlan(
                pickCount,
                RecoveredSnapshotReader.ReadOnly(assets),
                RecoveredSnapshotReader.ReadOnly(pieces));
        }

        var total = RecoveredSnapshotReader.TotalWeight(candidates, "raid drop box");
        for (var pick = 0; pick < pickCount; pick++)
        {
            var selected = Choose(choose, total, "raid drop");
            var row = RecoveredSnapshotReader.SelectWeighted(candidates, selected, "raid drop box");

            var rewardType = RecoveredSnapshotReader.ReadInt(row, "reward_type", "raid drop box");
            var rewardId = RecoveredSnapshotReader.ReadLong(row, "reward_id", "raid drop box");
            var rewardNum = RecoveredSnapshotReader.ReadLong(row, "reward_num", "raid drop box");

            if (rewardType == PieceRewardType)
            {
                // reward_num is always 1 on piece rows, but honour it anyway so a
                // future snapshot that pays two pieces does not silently drop one.
                for (var copy = 0L; copy < rewardNum; copy++)
                {
                    pieces.Add(checked((int)rewardId));
                }

                continue;
            }

            assets.Add(new PlayerAssetMutation(rewardType, rewardId, rewardNum));
        }

        return new RaidDropPlan(
            pickCount,
            RecoveredSnapshotReader.ReadOnly(assets),
            RecoveredSnapshotReader.ReadOnly(pieces));
    }

    /// <summary>
    /// Previews the drop table behind a phase without rolling it, for the
    /// client's drop list panel. Weights are the post-reduction values the roll
    /// actually uses.
    /// </summary>
    public IReadOnlyList<RaidDropCandidate> DropPreview(int raidId, int level, int phaseNo) =>
        RecoveredSnapshotReader.ReadOnly(DropCandidates(raidId, level, phaseNo).Select(entry =>
            new RaidDropCandidate(
                RecoveredSnapshotReader.ReadInt(entry.Row, "id", "raid drop box"),
                RecoveredSnapshotReader.ReadInt(entry.Row, "reward_type", "raid drop box"),
                RecoveredSnapshotReader.ReadLong(entry.Row, "reward_id", "raid drop box"),
                RecoveredSnapshotReader.ReadLong(entry.Row, "reward_num", "raid drop box"),
                entry.Weight,
                RecoveredSnapshotReader.Clone(entry.Row))));

    /// <summary>
    /// Uses a matching fixed profile when one exists. The native fixed-profile
    /// detail preview computes effect_value as cost * effect_size
    /// (RaidPieceDetailWindow.Init, RVA 0x20cfe60, both mode branches).
    /// Fixed rows do not recover the random profile pool or its probabilities.
    /// By default a missing profile has effect_id=0 for offline diagnostics.
    /// Explicit compatibility uses native pure-stat samples of the same rarity,
    /// preserving the generator's element/rarity and HasOfficialProfile=false.
    /// The official random pool and its probabilities remain unknown.
    /// </summary>
    public RaidPieceGrant CreatePiece(
        int generatorId, Func<int, int>? choose = null, bool useCompatibleProfile = false)
    {
        if (!randomGeneratorsById.TryGetValue(generatorId, out var generator))
        {
            throw new InvalidOperationException(
                $"The recovered raid snapshot has no piece random generator {generatorId}.");
        }

        var raidId = RecoveredSnapshotReader.ReadInt(generator, "raid_id", "raid piece random generator");
        var elementId = RecoveredSnapshotReader.ReadInt(
            generator, "raid_piece_element_id", "raid piece random generator");
        var rarity = RecoveredSnapshotReader.ReadInt(generator, "rarity", "raid piece random generator");

        if (fixedByTriple.TryGetValue((raidId, elementId, rarity), out var official) && official.Count > 0)
        {
            // Six triples publish more than one fixed row (five with two, one
            // with three). Master gives no tie-break, so one is drawn uniformly.
            var row = official.Count == 1
                ? official[0]
                : official[Choose(choose, official.Count, "raid piece fixed generator")];

            var effectSize = RecoveredSnapshotReader.ReadInt(row, "effect_size", "raid piece fixed generator");
            var fixedCost = RecoveredSnapshotReader.ReadInt(row, "cost", "raid piece fixed generator");
            return new RaidPieceGrant(
                raidId,
                generatorId,
                elementId,
                rarity,
                fixedCost,
                RecoveredSnapshotReader.ReadInt(row, "raid_piece_effect_id", "raid piece fixed generator"),
                effectSize,
                checked(fixedCost * effectSize),
                HasOfficialProfile: true);
        }

        if (useCompatibleProfile)
        {
            if (!TryCreateCompatibleProfile(rarity, choose, out var compatible))
                throw new InvalidOperationException($"The raid compatibility profile has no native stat sample for rarity {rarity}.");
            return new RaidPieceGrant(raidId, generatorId, elementId, rarity, compatible.Cost,
                compatible.RaidEffectId, compatible.EffectSize, checked(compatible.Cost * compatible.EffectSize),
                HasOfficialProfile: false);
        }

        var cost = fallbackPieceCost;
        if (fixedCostsByRarity.TryGetValue(rarity, out var sample) && sample.Count > 0)
        {
            cost = sample.Count == 1
                ? sample[0]
                : sample[Choose(choose, sample.Count, "raid piece cost")];
        }

        return new RaidPieceGrant(
            raidId,
            generatorId,
            elementId,
            rarity,
            cost,
            EffectId: 0,
            EffectSize: 0,
            EffectValue: 0,
            HasOfficialProfile: false);
    }

    internal bool TryCreateCompatibleProfile(
        int rarity, Func<int, int>? choose, out CompatiblePieceProfile profile) =>
        compatibleProfiles.TryResolve(rarity, choose, out profile);

    /// <summary>
    /// Scores a kaleidoscope board. Pieces are grouped by element; for each
    /// element the highest-priority combination row whose condition the held
    /// pieces satisfy fires, contributing its assessment score and up to three
    /// effects. All of this is official piece_combinations data — 681 rows, three
    /// per (raid, element) pair, priorities 1..3 unique within a pair.
    ///
    /// A condition reads "at least condition_set_num pieces of this element at
    /// rarity condition_rarity_min or better".
    /// </summary>
    public RaidKaleidoscopeAssessment EvaluateKaleidoscope(
        int raidId,
        IEnumerable<RaidPieceSlot> pieces)
    {
        ArgumentNullException.ThrowIfNull(pieces);
        if (!raidsById.ContainsKey(raidId))
        {
            throw new InvalidOperationException($"The recovered raid snapshot has no raid {raidId}.");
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

        var results = new List<RaidKaleidoscopeCombination>();
        var total = 0;
        foreach (var (elementId, rarities) in byElement.OrderBy(pair => pair.Key))
        {
            if (!combinationsByElement.TryGetValue((raidId, elementId), out var rows))
            {
                continue;
            }

            foreach (var row in rows)
            {
                var minimumRarity = RecoveredSnapshotReader.ReadInt(
                    row, "condition_rarity_min", "raid piece combination");
                var required = RecoveredSnapshotReader.ReadInt(
                    row, "condition_set_num", "raid piece combination");
                if (rarities.Count(rarity => rarity >= minimumRarity) < required)
                {
                    continue;
                }

                var score = RecoveredSnapshotReader.ReadInt(
                    row, "assessment_score", "raid piece combination");
                var effects = new List<RaidKaleidoscopeEffect>();
                for (var slot = 1; slot <= 3; slot++)
                {
                    var effectId = RecoveredSnapshotReader.ReadOptionalInt(
                        row, $"raid_piece_effect_id_{slot}", "raid piece combination");
                    if (effectId == 0)
                    {
                        continue;
                    }

                    effects.Add(new RaidKaleidoscopeEffect(
                        effectId,
                        RecoveredSnapshotReader.ReadOptionalInt(
                            row, $"effect_value_{slot}", "raid piece combination")));
                }

                results.Add(new RaidKaleidoscopeCombination(
                    elementId,
                    RecoveredSnapshotReader.ReadInt(row, "priority", "raid piece combination"),
                    score,
                    RecoveredSnapshotReader.ReadOnly(effects),
                    RecoveredSnapshotReader.Clone(row)));
                total = checked(total + score);
                break;
            }
        }

        return new RaidKaleidoscopeAssessment(total, RecoveredSnapshotReader.ReadOnly(results));
    }

    /// <summary>
    /// Builds the weighted drop candidates for a phase.
    ///
    /// The interpolation is the one <see cref="RecoveredRuinExplorationCatalog"/>
    /// uses: keep the segment width as a shared denominator in every candidate
    /// instead of rounding each interpolated weight down to zero before the draw.
    /// The phase multiplier is then folded in, which is what pushes the raw
    /// totals past Int32 — up to 8.8e12 across the snapshot. Dividing the whole
    /// candidate set by its greatest common divisor brings the largest total down
    /// to 8.78e8, inside the range
    /// <see cref="RecoveredSnapshotReader.TotalWeight"/> accepts, and cannot
    /// change the distribution because every weight is scaled by the same exact
    /// factor. All 50961 (raid, level, phase) combinations were checked off-line:
    /// none is negative, none totals zero, and none overflows after reduction.
    /// </summary>
    private IReadOnlyList<(JsonObject Row, long Weight)> DropCandidates(int raidId, int level, int phaseNo)
    {
        RequirePhaseNo(phaseNo);
        if (!dropsByRaid.TryGetValue(raidId, out var rows))
        {
            throw new InvalidOperationException($"The recovered raid {raidId} has no drop boxes.");
        }

        var column = $"phase_{phaseNo}_weight_additional_value";
        var candidates = new List<(JsonObject Row, long Weight)>();
        foreach (var row in rows)
        {
            var start = RecoveredSnapshotReader.ReadInt(row, "level_start", "raid drop box");
            var end = RecoveredSnapshotReader.ReadInt(row, "level_end", "raid drop box");
            if (level < start || level > end)
            {
                continue;
            }

            var denominator = Math.Max(1, end - start);
            var offset = level - start;
            var weightStart = RecoveredSnapshotReader.ReadLong(row, "weight_start", "raid drop box");
            var weightEnd = RecoveredSnapshotReader.ReadLong(row, "weight_end", "raid drop box");
            var interpolated = checked((weightStart * denominator) + ((weightEnd - weightStart) * offset));
            if (interpolated < 0)
            {
                throw new InvalidOperationException(
                    "The recovered raid interpolation produced a negative weight.");
            }

            var additional = RecoveredSnapshotReader.ReadLong(row, column, "raid drop box");
            if (additional < 0)
            {
                throw new InvalidOperationException(
                    "The recovered raid drop boxes contain a negative phase weight multiplier.");
            }

            candidates.Add((row, checked(interpolated * additional)));
        }

        if (candidates.Count == 0)
        {
            throw new InvalidOperationException(
                $"The recovered raid {raidId} has no drop boxes covering level {level}.");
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

    private static void RequirePhaseNo(int phaseNo)
    {
        if (phaseNo is < 1 or > MaxPhaseNo)
        {
            throw new InvalidOperationException(
                $"Raid phase {phaseNo} is outside the supported range 1..{MaxPhaseNo}.");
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

    private static RaidDefinition ReadRaid(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "raid"),
        RecoveredSnapshotReader.ReadInt(row, "raid_event_group_id", "raid"),
        RecoveredSnapshotReader.ReadLong(row, "battle_ticket_item_id", "raid"),
        RecoveredSnapshotReader.ReadInt(row, "raid_boss_character_variation_id", "raid"),
        RecoveredSnapshotReader.ReadText(row, "assessment_end_time"),
        RecoveredSnapshotReader.Clone(row));

    private static RaidLevelZone ReadZone(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "level_zone_id", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "level_start", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "level_end", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "internal_level", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "max_phase_no", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "raid_boss_strength_min", "raid level zone"),
        RecoveredSnapshotReader.ReadInt(row, "raid_boss_strength_max", "raid level zone"),
        new RaidZoneReward(
            RecoveredSnapshotReader.ReadInt(row, "all_phase_achieve_reward_type", "raid level zone"),
            RecoveredSnapshotReader.ReadOptionalLong(row, "all_phase_achieve_reward_id", "raid level zone"),
            RecoveredSnapshotReader.ReadLong(row, "all_phase_achieve_reward_num_min", "raid level zone"),
            RecoveredSnapshotReader.ReadLong(row, "all_phase_achieve_reward_num_max", "raid level zone")),
        RecoveredSnapshotReader.ReadText(row, "period_start_time"),
        RecoveredSnapshotReader.ReadText(row, "period_end_time"),
        RecoveredSnapshotReader.Clone(row));

    private static RaidPhase ReadPhase(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "level_zone_id", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "phase_no", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "raid_unit_id", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "raid_skill_group_id", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "reward_event_point", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "reward_ordinary_coin", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "reward_skill_point", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "reward_unit_exp", "raid level zone phase"),
        RecoveredSnapshotReader.ReadInt(row, "reward_user_exp", "raid level zone phase"),
        RecoveredSnapshotReader.Clone(row));

    private static RaidUnit ReadUnit(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "raid unit"),
        RecoveredSnapshotReader.ReadLong(row, "unit_id", "raid unit"),
        RecoveredSnapshotReader.ReadInt(row, "enemy_type", "raid unit"),
        RecoveredSnapshotReader.ReadInt(row, "raid_unit_growth_group_id", "raid unit"),
        RecoveredSnapshotReader.ReadInt(row, "berserk_group_id", "raid unit"),
        RecoveredSnapshotReader.ReadOnly<int>(Enumerable.Range(1, 4)
            .Select(slot => RecoveredSnapshotReader.ReadOptionalInt(
                row, $"weak_attribute_{slot}", "raid unit"))
            .Where(attribute => attribute != 0)),
        RecoveredSnapshotReader.Clone(row));

    private static RaidUnitGrowth ReadGrowth(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "raid unit growth parameter"),
        RecoveredSnapshotReader.ReadInt(row, "raid_unit_growth_group_id", "raid unit growth parameter"),
        RecoveredSnapshotReader.ReadInt(row, "raid_unit_level_start", "raid unit growth parameter"),
        RecoveredSnapshotReader.ReadInt(row, "raid_unit_level_end", "raid unit growth parameter"),
        RecoveredSnapshotReader.ReadLong(row, "growth_max_hp_value", "raid unit growth parameter"),
        RecoveredSnapshotReader.ReadLong(row, "growth_attack_value", "raid unit growth parameter"),
        RecoveredSnapshotReader.ReadLong(row, "growth_defense_value", "raid unit growth parameter"),
        RecoveredSnapshotReader.Clone(row));

    private static RaidSkill ReadSkill(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "raid skill"),
        RecoveredSnapshotReader.ReadInt(row, "raid_skill_group_id", "raid skill"),
        RecoveredSnapshotReader.ReadLong(row, "skill_id", "raid skill"),
        RecoveredSnapshotReader.ReadInt(row, "skill_level", "raid skill"),
        RecoveredSnapshotReader.ReadInt(row, "skill_step_max", "raid skill"),
        RecoveredSnapshotReader.Clone(row));

    private static RaidBerserk ReadBerserk(JsonObject row) => new(
        RecoveredSnapshotReader.ReadInt(row, "id", "raid boss berserk"),
        RecoveredSnapshotReader.ReadInt(row, "berserk_group_id", "raid boss berserk"),
        RecoveredSnapshotReader.ReadInt(row, "berserk_level", "raid boss berserk"),
        RecoveredSnapshotReader.ReadInt(row, "raid_skill_group_id", "raid boss berserk"),
        RecoveredSnapshotReader.ReadInt(row, "trigger_time", "raid boss berserk"),
        RecoveredSnapshotReader.ReadInt(row, "attack_cool_time", "raid boss berserk"),
        RecoveredSnapshotReader.ReadInt(row, "attack_motion_speed", "raid boss berserk"),
        RecoveredSnapshotReader.ReadText(row, "text"),
        RecoveredSnapshotReader.Clone(row));

    /// <summary>
    /// Every assertion below was run against the shipped snapshot before it was
    /// written, so construction cannot fail on the recovered data. Three of them
    /// are deliberately looser than they first look, because the data says so:
    /// phases are a SUPERSET of 1..max_phase_no (four zones in raids 15 and 16
    /// carry leftovers), jackpot_settings is allowed to skip a raid (raid 1 has
    /// no row), and kaleidoscope_assessments is allowed to be empty.
    /// </summary>
    private void Validate()
    {
        if (raids.Count == 0)
        {
            throw new InvalidOperationException("The recovered raid snapshot publishes no raids.");
        }

        ValidateZonesAndPhases();
        ValidateUnits();
        ValidateDrops();
        ValidatePieces();
    }

    private void ValidateZonesAndPhases()
    {
        foreach (var (raidId, zoneRows) in zonesByRaid)
        {
            RequireRaid(raidId, "level zone");

            var expected = 1;
            foreach (var row in zoneRows)
            {
                var start = RecoveredSnapshotReader.ReadInt(row, "level_start", "raid level zone");
                var end = RecoveredSnapshotReader.ReadInt(row, "level_end", "raid level zone");
                if (start != expected || end < start)
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} level zones are not contiguous at level {start}.");
                }

                expected = end + 1;

                var zoneId = RecoveredSnapshotReader.ReadInt(row, "level_zone_id", "raid level zone");
                var maxPhaseNo = RecoveredSnapshotReader.ReadInt(row, "max_phase_no", "raid level zone");
                if (maxPhaseNo is < 1 or > MaxPhaseNo)
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} level zone {zoneId} declares max_phase_no {maxPhaseNo}.");
                }

                if (!phasesByZone.TryGetValue((raidId, zoneId), out var phaseRows))
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} level zone {zoneId} has no phases.");
                }

                var present = phaseRows
                    .Select(phase => RecoveredSnapshotReader.ReadInt(phase, "phase_no", "raid level zone phase"))
                    .ToHashSet();
                for (var phaseNo = 1; phaseNo <= maxPhaseNo; phaseNo++)
                {
                    if (!present.Contains(phaseNo))
                    {
                        throw new InvalidOperationException(
                            $"The recovered raid {raidId} level zone {zoneId} is missing phase {phaseNo}.");
                    }
                }

                if (present.Count != phaseRows.Count)
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} level zone {zoneId} repeats a phase number.");
                }
            }
        }

        foreach (var row in levelZonePhases)
        {
            var raidId = RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid level zone phase");
            var zoneId = RecoveredSnapshotReader.ReadInt(row, "level_zone_id", "raid level zone phase");
            if (!phasesByZone.ContainsKey((raidId, zoneId)) ||
                !zonesByRaid.TryGetValue(raidId, out var zoneRows) ||
                !zoneRows.Any(zone =>
                    RecoveredSnapshotReader.ReadInt(zone, "level_zone_id", "raid level zone") == zoneId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid level zone phase references unknown zone {raidId}/{zoneId}.");
            }

            var unitId = RecoveredSnapshotReader.ReadInt(row, "raid_unit_id", "raid level zone phase");
            if (!unitsById.ContainsKey(unitId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid level zone phase references unknown unit {unitId}.");
            }

            var skillGroupId = RecoveredSnapshotReader.ReadInt(
                row, "raid_skill_group_id", "raid level zone phase");
            if (!skillsByGroup.ContainsKey(skillGroupId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid level zone phase references unknown skill group {skillGroupId}.");
            }
        }
    }

    private void ValidateUnits()
    {
        foreach (var row in units)
        {
            var unitId = RecoveredSnapshotReader.ReadInt(row, "id", "raid unit");

            var growthGroupId = RecoveredSnapshotReader.ReadInt(
                row, "raid_unit_growth_group_id", "raid unit");
            if (!growthByGroup.ContainsKey(growthGroupId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid unit {unitId} references unknown growth group {growthGroupId}.");
            }

            // Unlike the total war enemy tables, which use 0 as a "not a boss"
            // sentinel, every raid unit carries a real berserk group.
            var berserkGroupId = RecoveredSnapshotReader.ReadInt(row, "berserk_group_id", "raid unit");
            if (!berserksByGroup.TryGetValue(berserkGroupId, out var berserkRows))
            {
                throw new InvalidOperationException(
                    $"The recovered raid unit {unitId} references unknown berserk group {berserkGroupId}.");
            }

            var levels = berserkRows
                .Select(berserk => RecoveredSnapshotReader.ReadInt(
                    berserk, "berserk_level", "raid boss berserk"))
                .ToHashSet();
            if (levels.Count != berserkRows.Count)
            {
                throw new InvalidOperationException(
                    $"The recovered raid berserk group {berserkGroupId} repeats a berserk level.");
            }
        }

        foreach (var row in bossBerserks)
        {
            var skillGroupId = RecoveredSnapshotReader.ReadInt(
                row, "raid_skill_group_id", "raid boss berserk");
            if (!skillsByGroup.ContainsKey(skillGroupId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid boss berserk references unknown skill group {skillGroupId}.");
            }
        }
    }

    private void ValidateDrops()
    {
        if (dropBoxes.Count != effectiveDropBoxes.Count)
        {
            throw new InvalidOperationException(
                "The recovered raid drop_boxes and effective_drop_boxes tables differ in size.");
        }

        foreach (var row in effectiveDropBoxes)
        {
            var raidId = RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid drop box");
            RequireRaid(raidId, "drop box");

            var start = RecoveredSnapshotReader.ReadInt(row, "level_start", "raid drop box");
            var end = RecoveredSnapshotReader.ReadInt(row, "level_end", "raid drop box");
            if (start > end)
            {
                throw new InvalidOperationException(
                    $"The recovered raid {raidId} drop box covers an empty level range {start}..{end}.");
            }

            if (RecoveredSnapshotReader.ReadLong(row, "weight_start", "raid drop box") < 0 ||
                RecoveredSnapshotReader.ReadLong(row, "weight_end", "raid drop box") < 0)
            {
                throw new InvalidOperationException(
                    $"The recovered raid {raidId} drop boxes contain a negative weight.");
            }

            for (var phaseNo = 1; phaseNo <= MaxPhaseNo; phaseNo++)
            {
                var additional = RecoveredSnapshotReader.ReadLong(
                    row, $"phase_{phaseNo}_weight_additional_value", "raid drop box");
                if (additional <= 0)
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} drop boxes contain a non-positive phase " +
                        $"{phaseNo} weight multiplier.");
                }
            }

            if (RecoveredSnapshotReader.ReadInt(row, "reward_type", "raid drop box") != PieceRewardType)
            {
                continue;
            }

            var generatorId = RecoveredSnapshotReader.ReadInt(row, "reward_id", "raid drop box");
            if (!randomGeneratorsById.ContainsKey(generatorId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid drop box awards unknown piece generator {generatorId}.");
            }
        }

        // The drop table and the zone table are published with matching level
        // ceilings per raid (999 for raids 1..15, 1000 for raids 16 and 17), so
        // any level Resolve accepts also has a drop segment.
        foreach (var (raidId, zoneRows) in zonesByRaid)
        {
            if (!dropsByRaid.TryGetValue(raidId, out var dropRows))
            {
                throw new InvalidOperationException($"The recovered raid {raidId} has no drop boxes.");
            }

            var zoneCeiling = zoneRows.Max(row =>
                RecoveredSnapshotReader.ReadInt(row, "level_end", "raid level zone"));
            var dropCeiling = dropRows.Max(row =>
                RecoveredSnapshotReader.ReadInt(row, "level_end", "raid drop box"));
            if (dropCeiling < zoneCeiling)
            {
                throw new InvalidOperationException(
                    $"The recovered raid {raidId} drop boxes stop at level {dropCeiling} but its " +
                    $"level zones reach {zoneCeiling}.");
            }
        }

        foreach (var (raidId, rows) in successGroupsByRaid)
        {
            RequireRaid(raidId, "drop success group");

            if (RecoveredSnapshotReader.ReadInt(rows[0], "level_start", "raid drop success group") != 1)
            {
                throw new InvalidOperationException(
                    $"The recovered raid {raidId} has no drop success group starting at level 1.");
            }

            var seen = new HashSet<int>();
            foreach (var row in rows)
            {
                if (!seen.Add(RecoveredSnapshotReader.ReadInt(
                        row, "level_start", "raid drop success group")))
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} drop success groups repeat a level_start.");
                }

                for (var phaseNo = 1; phaseNo <= MaxPhaseNo; phaseNo++)
                {
                    if (RecoveredSnapshotReader.ReadInt(
                            row, $"phase_{phaseNo}_pick_num", "raid drop success group") < 0)
                    {
                        throw new InvalidOperationException(
                            $"The recovered raid {raidId} drop success groups contain a negative pick count.");
                    }
                }
            }
        }

        foreach (var raidId in zonesByRaid.Keys)
        {
            if (!successGroupsByRaid.ContainsKey(raidId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid {raidId} has no drop success groups.");
            }
        }

        foreach (var raidId in jackpotByRaid.Keys)
        {
            RequireRaid(raidId, "jackpot setting");
        }
    }

    private void ValidatePieces()
    {
        foreach (var row in pieceRandomGenerators)
        {
            var id = RecoveredSnapshotReader.ReadInt(row, "id", "raid piece random generator");
            RequireRaid(
                RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid piece random generator"),
                "piece random generator");

            var elementId = RecoveredSnapshotReader.ReadInt(
                row, "raid_piece_element_id", "raid piece random generator");
            if (!elementsById.ContainsKey(elementId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid piece random generator {id} references unknown element {elementId}.");
            }

            if (RecoveredSnapshotReader.ReadInt(row, "rarity", "raid piece random generator") < 1)
            {
                throw new InvalidOperationException(
                    $"The recovered raid piece random generator {id} declares a non-positive rarity.");
            }
        }

        foreach (var row in pieceFixedGenerators)
        {
            var id = RecoveredSnapshotReader.ReadInt(row, "id", "raid piece fixed generator");
            RequireRaid(
                RecoveredSnapshotReader.ReadInt(row, "raid_id", "raid piece fixed generator"),
                "piece fixed generator");

            var elementId = RecoveredSnapshotReader.ReadInt(
                row, "raid_piece_element_id", "raid piece fixed generator");
            if (!elementsById.ContainsKey(elementId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid piece fixed generator {id} references unknown element {elementId}.");
            }

            var effectId = RecoveredSnapshotReader.ReadInt(
                row, "raid_piece_effect_id", "raid piece fixed generator");
            if (!effectsById.ContainsKey(effectId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid piece fixed generator {id} references unknown effect {effectId}.");
            }

            if (RecoveredSnapshotReader.ReadInt(row, "cost", "raid piece fixed generator") < 0 ||
                RecoveredSnapshotReader.ReadInt(row, "effect_size", "raid piece fixed generator") < 0)
            {
                throw new InvalidOperationException(
                    $"The recovered raid piece fixed generator {id} declares a negative cost or effect size.");
            }
        }

        foreach (var ((raidId, elementId), rows) in combinationsByElement)
        {
            RequireRaid(raidId, "piece combination");
            if (!elementsById.ContainsKey(elementId))
            {
                throw new InvalidOperationException(
                    $"The recovered raid piece combinations reference unknown element {elementId}.");
            }

            var priorities = new HashSet<int>();
            foreach (var row in rows)
            {
                if (!priorities.Add(RecoveredSnapshotReader.ReadInt(
                        row, "priority", "raid piece combination")))
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} element {elementId} combinations repeat a priority.");
                }

                if (RecoveredSnapshotReader.ReadInt(
                        row, "condition_set_num", "raid piece combination") < 1)
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} element {elementId} combination requires no pieces.");
                }

                if (RecoveredSnapshotReader.ReadInt(
                        row, "assessment_score", "raid piece combination") < 0)
                {
                    throw new InvalidOperationException(
                        $"The recovered raid {raidId} element {elementId} combination scores negative.");
                }

                for (var slot = 1; slot <= 3; slot++)
                {
                    var effectId = RecoveredSnapshotReader.ReadOptionalInt(
                        row, $"raid_piece_effect_id_{slot}", "raid piece combination");
                    if (effectId != 0 && !effectsById.ContainsKey(effectId))
                    {
                        throw new InvalidOperationException(
                            $"The recovered raid {raidId} element {elementId} combination references " +
                            $"unknown effect {effectId}.");
                    }
                }
            }
        }
    }

    private void RequireRaid(int raidId, string rowKind)
    {
        if (!raidsById.ContainsKey(raidId))
        {
            throw new InvalidOperationException(
                $"The recovered raid {rowKind} references unknown raid {raidId}.");
        }
    }
}

internal sealed record RaidDefinition(
    int Id,
    int EventGroupId,
    long BattleTicketItemId,
    int BossCharacterVariationId,
    string AssessmentEndTime,
    JsonObject Row);

internal sealed record RaidZoneReward(
    int AssortmentType,
    long AssetId,
    long NumMin,
    long NumMax);

internal sealed record RaidLevelZone(
    int Id,
    int RaidId,
    int LevelZoneId,
    int LevelStart,
    int LevelEnd,
    int InternalLevel,
    int MaxPhaseNo,
    int BossStrengthMin,
    int BossStrengthMax,
    RaidZoneReward AllPhaseAchieveReward,
    string PeriodStartTime,
    string PeriodEndTime,
    JsonObject Row);

internal sealed record RaidPhase(
    int Id,
    int RaidId,
    int LevelZoneId,
    int PhaseNo,
    int UnitId,
    int SkillGroupId,
    int RewardEventPoint,
    int RewardOrdinaryCoin,
    int RewardSkillPoint,
    int RewardUnitExp,
    int RewardUserExp,
    JsonObject Row);

internal sealed record RaidChallenge(
    RaidDefinition Raid,
    RaidLevelZone Zone,
    int Level,
    IReadOnlyList<RaidPhase> Phases);

internal sealed record RaidUnit(
    int Id,
    long UnitId,
    int EnemyType,
    int GrowthGroupId,
    int BerserkGroupId,
    IReadOnlyList<int> WeakAttributes,
    JsonObject Row);

internal sealed record RaidUnitGrowth(
    int Id,
    int GroupId,
    int LevelStart,
    int LevelEnd,
    long GrowthMaxHpValue,
    long GrowthAttackValue,
    long GrowthDefenseValue,
    JsonObject Row);

internal sealed record RaidSkill(
    int Id,
    int GroupId,
    long SkillId,
    int SkillLevel,
    int SkillStepMax,
    JsonObject Row);

internal sealed record RaidBerserk(
    int Id,
    int GroupId,
    int BerserkLevel,
    int SkillGroupId,
    int TriggerTime,
    int AttackCoolTime,
    int AttackMotionSpeed,
    string Text,
    JsonObject Row);

internal sealed record RaidDropCandidate(
    int Id,
    int RewardType,
    long RewardId,
    long RewardNum,
    long Weight,
    JsonObject Row);

internal sealed record RaidDropPlan(
    int PickCount,
    IReadOnlyList<PlayerAssetMutation> Assets,
    IReadOnlyList<int> PieceGeneratorIds);

/// <summary>
/// A rolled piece. <paramref name="HasOfficialProfile"/> records whether cost and
/// effect came from a piece_fixed_generators row (official) or from the rarity
/// fallback described on <see cref="RecoveredRaidCatalog.CreatePiece"/>.
/// </summary>
internal sealed record RaidPieceGrant(
    int RaidId,
    int GeneratorId,
    int ElementId,
    int Rarity,
    int Cost,
    int EffectId,
    int EffectSize,
    int EffectValue,
    bool HasOfficialProfile);

internal sealed record RaidPieceSlot(int ElementId, int Rarity);

internal sealed record RaidKaleidoscopeEffect(int EffectId, int EffectValue);

internal sealed record RaidKaleidoscopeCombination(
    int ElementId,
    int Priority,
    int AssessmentScore,
    IReadOnlyList<RaidKaleidoscopeEffect> Effects,
    JsonObject Row);

internal sealed record RaidKaleidoscopeAssessment(
    int TotalScore,
    IReadOnlyList<RaidKaleidoscopeCombination> Combinations);
