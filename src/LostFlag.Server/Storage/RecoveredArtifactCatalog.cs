using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace LostFlag.Server.Storage;

/// <summary>
/// Recovered 7.4.0 artifact module (神器モジュール) Master rows: 135 modules,
/// their 300 level rows and the 5 rarity rows that price activation.
///
/// This is an immutable content snapshot plus the local level arithmetic; it
/// does not publish an artifact release. Period columns are carried through
/// verbatim and not enforced here, matching RecoveredRuinExplorationCatalog.
/// </summary>
internal sealed class RecoveredArtifactCatalog
{
    public const string FileName = "recovered-artifact-740.json";

    private const string Kind = "artifact";

    private readonly IReadOnlyList<JsonObject> modules;
    private readonly IReadOnlyList<JsonObject> moduleLevels;
    private readonly IReadOnlyList<JsonObject> moduleRarities;
    private readonly IReadOnlyDictionary<long, JsonObject> modulesById;
    private readonly IReadOnlyDictionary<(int LevelGroupId, int Rarity, int Level), JsonObject> levelsByKey;
    private readonly IReadOnlyDictionary<(int RarityGroupId, int Rarity), JsonObject> raritiesByKey;

    public RecoveredArtifactCatalog(IWebHostEnvironment env)
        : this(RecoveredSnapshotReader.LoadRoot(env, FileName, Kind))
    {
    }

    internal RecoveredArtifactCatalog(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var snapshot = RecoveredSnapshotReader.Clone(root);

        modules = RecoveredSnapshotReader.ReadObjects(snapshot, "modules", Kind);
        moduleLevels = RecoveredSnapshotReader.ReadObjects(snapshot, "module_levels", Kind);
        moduleRarities = RecoveredSnapshotReader.ReadObjects(snapshot, "module_rarities", Kind);

        modulesById = RecoveredSnapshotReader.IndexByLong(modules, "id", "artifact module");

        var levels = new Dictionary<(int, int, int), JsonObject>();
        foreach (var row in moduleLevels)
        {
            var key = (
                RecoveredSnapshotReader.ReadInt(row, "level_group_id", "artifact module level"),
                RecoveredSnapshotReader.ReadInt(row, "rarity", "artifact module level"),
                RecoveredSnapshotReader.ReadInt(row, "level", "artifact module level"));
            if (!levels.TryAdd(key, row))
            {
                throw new InvalidOperationException(
                    $"The recovered artifact module levels contain duplicate row {key}.");
            }
        }

        levelsByKey = new ReadOnlyDictionary<(int, int, int), JsonObject>(levels);

        var rarities = new Dictionary<(int, int), JsonObject>();
        foreach (var row in moduleRarities)
        {
            var key = (
                RecoveredSnapshotReader.ReadInt(row, "rarity_group_id", "artifact module rarity"),
                RecoveredSnapshotReader.ReadInt(row, "rarity", "artifact module rarity"));
            if (!rarities.TryAdd(key, row))
            {
                throw new InvalidOperationException(
                    $"The recovered artifact module rarities contain duplicate row {key}.");
            }
        }

        raritiesByKey = new ReadOnlyDictionary<(int, int), JsonObject>(rarities);

        Validate();
    }

    public IReadOnlyList<JsonObject> Modules =>
        RecoveredSnapshotReader.ReadOnly(modules.Select(RecoveredSnapshotReader.Clone));

    public bool HasModule(long moduleId) => modulesById.ContainsKey(moduleId);

    public ArtifactModuleDefinition Resolve(long moduleId)
    {
        if (!modulesById.TryGetValue(moduleId, out var row))
        {
            throw new KeyNotFoundException(
                $"The recovered artifact snapshot has no module {moduleId}.");
        }

        var rarity = RecoveredSnapshotReader.ReadInt(row, "rarity", "artifact module");
        var rarityGroupId = RecoveredSnapshotReader.ReadInt(
            row,
            "rarity_group_id",
            "artifact module");
        if (!raritiesByKey.TryGetValue((rarityGroupId, rarity), out var rarityRow))
        {
            throw new InvalidOperationException(
                $"Recovered artifact module {moduleId} references unknown rarity " +
                $"{rarity} in group {rarityGroupId}.");
        }

        return new ArtifactModuleDefinition(
            moduleId,
            RecoveredSnapshotReader.ReadText(row, "name"),
            RecoveredSnapshotReader.ReadInt(row, "ruin_id", "artifact module"),
            RecoveredSnapshotReader.ReadInt(row, "disable_ruin_point_usage", "artifact module") != 0,
            rarityGroupId,
            RecoveredSnapshotReader.ReadInt(row, "level_group_id", "artifact module"),
            rarity,
            RecoveredSnapshotReader.ReadInt(row, "effect_type", "artifact module"),
            RecoveredSnapshotReader.ReadLong(row, "effect_id", "artifact module"),
            RecoveredSnapshotReader.ReadInt(row, "effect_target_type", "artifact module"),
            RecoveredSnapshotReader.ReadLong(row, "basic_effect_value", "artifact module"),
            RecoveredSnapshotReader.ReadLong(row, "growth_effect_value", "artifact module"),
            RecoveredSnapshotReader.ReadInt(row, "max_level", "artifact module"),
            RecoveredSnapshotReader.ReadLong(rarityRow, "activate_use_point", "artifact module rarity"),
            RecoveredSnapshotReader.ReadLong(rarityRow, "exchange_point", "artifact module rarity"),
            RecoveredSnapshotReader.Clone(row));
    }

    /// <summary>
    /// The effect an activated module contributes at <paramref name="level"/>.
    /// Level 1 is the basic value and every level after it adds one growth
    /// step, which is the only reading consistent with Master: level_group 0
    /// runs 1..max_level with no per-level effect column of its own.
    /// </summary>
    public long EffectValue(ArtifactModuleDefinition definition, int level)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (level < 1 || level > definition.MaxLevel)
        {
            throw new ArgumentOutOfRangeException(
                nameof(level),
                $"Artifact module {definition.Id} levels run 1..{definition.MaxLevel}.");
        }

        return checked(definition.BasicEffectValue + (definition.GrowthEffectValue * (level - 1)));
    }

    /// <summary>
    /// Duplicate modules consumed to reach <paramref name="level"/>.
    /// </summary>
    public long UpgradeCost(ArtifactModuleDefinition definition, int level)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (level < 1 || level > definition.MaxLevel)
        {
            throw new ArgumentOutOfRangeException(
                nameof(level),
                $"Artifact module {definition.Id} levels run 1..{definition.MaxLevel}.");
        }

        var key = (definition.LevelGroupId, definition.Rarity, level);
        if (!levelsByKey.TryGetValue(key, out var row))
        {
            throw new InvalidOperationException(
                $"Recovered artifact module {definition.Id} has no level row for {key}.");
        }

        return RecoveredSnapshotReader.ReadLong(row, "need_module_num", "artifact module level");
    }

    private void Validate()
    {
        if (modules.Count == 0)
        {
            throw new InvalidOperationException(
                "The recovered artifact snapshot contains no modules.");
        }

        foreach (var row in modules)
        {
            var id = RecoveredSnapshotReader.ReadLong(row, "id", "artifact module");
            var maxLevel = RecoveredSnapshotReader.ReadInt(row, "max_level", "artifact module");
            if (maxLevel < 1)
            {
                throw new InvalidOperationException(
                    $"Recovered artifact module {id} has max_level {maxLevel}.");
            }

            var rarity = RecoveredSnapshotReader.ReadInt(row, "rarity", "artifact module");
            var levelGroupId = RecoveredSnapshotReader.ReadInt(
                row,
                "level_group_id",
                "artifact module");
            for (var level = 1; level <= maxLevel; level++)
            {
                if (!levelsByKey.ContainsKey((levelGroupId, rarity, level)))
                {
                    throw new InvalidOperationException(
                        $"Recovered artifact module {id} is missing level {level} " +
                        $"in group {levelGroupId} rarity {rarity}.");
                }
            }

            var rarityGroupId = RecoveredSnapshotReader.ReadInt(
                row,
                "rarity_group_id",
                "artifact module");
            if (!raritiesByKey.ContainsKey((rarityGroupId, rarity)))
            {
                throw new InvalidOperationException(
                    $"Recovered artifact module {id} references unknown rarity " +
                    $"{rarity} in group {rarityGroupId}.");
            }
        }

        foreach (var row in moduleRarities)
        {
            var activateUsePoint = RecoveredSnapshotReader.ReadLong(
                row,
                "activate_use_point",
                "artifact module rarity");
            if (activateUsePoint < 0)
            {
                var id = RecoveredSnapshotReader.ReadInt(row, "id", "artifact module rarity");
                throw new InvalidOperationException(
                    $"Recovered artifact module rarity {id} has a negative activation cost.");
            }
        }
    }
}

internal sealed record ArtifactModuleDefinition(
    long Id,
    string Name,
    int RuinId,
    bool DisableRuinPointUsage,
    int RarityGroupId,
    int LevelGroupId,
    int Rarity,
    int EffectType,
    long EffectId,
    int EffectTargetType,
    long BasicEffectValue,
    long GrowthEffectValue,
    int MaxLevel,
    long ActivateUsePoint,
    long ExchangePoint,
    JsonObject Row);
