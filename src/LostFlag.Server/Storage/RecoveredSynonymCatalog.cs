using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;

namespace LostFlag.Server.Storage;

/// <summary>
/// Recovered 7.4.0 synonym (異名) Master rows: the 724 synonyms a unit can
/// equip, their 77 series, the four slots and the 99 slot levels.
///
/// This is an immutable content snapshot plus the local slot-parameter rule; it
/// does not publish a synonym release. Period columns are carried through
/// verbatim and deliberately NOT enforced here — the compatibility clock is
/// pinned well before the 2021-12-01 synonym launch, so gating on them inside
/// the catalog would make every slot permanently unopenable. Publication is the
/// caller's decision, exactly like RecoveredRuinExplorationCatalog.
/// </summary>
internal sealed class RecoveredSynonymCatalog
{
    public const string FileName = "recovered-synonym-740.json";

    private const string Kind = "synonym";

    /// <summary>
    /// Master stores the slot parameter split as basis points that sum to
    /// 10000 (8000 max_hp / 2000 attack on all four rows).
    /// </summary>
    private const int ParameterRateScale = 10000;

    private readonly IReadOnlyList<JsonObject> synonyms;
    private readonly IReadOnlyList<JsonObject> series;
    private readonly IReadOnlyList<JsonObject> slots;
    private readonly IReadOnlyList<JsonObject> slotLevels;
    private readonly IReadOnlyList<JsonObject> slotRerollLots;
    private readonly IReadOnlyDictionary<int, JsonObject> synonymsById;
    private readonly IReadOnlyDictionary<int, JsonObject> seriesById;
    private readonly IReadOnlyDictionary<int, JsonObject> slotsBySlot;
    private readonly IReadOnlyDictionary<int, JsonObject> slotLevelsByLevel;
    private readonly IReadOnlyList<int> synonymIds;

    public RecoveredSynonymCatalog(IWebHostEnvironment env)
        : this(RecoveredSnapshotReader.LoadRoot(env, FileName, Kind))
    {
    }

    internal RecoveredSynonymCatalog(JsonObject root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var snapshot = RecoveredSnapshotReader.Clone(root);

        synonyms = RecoveredSnapshotReader.ReadObjects(snapshot, "synonyms", Kind);
        series = RecoveredSnapshotReader.ReadObjects(snapshot, "series", Kind);
        slots = RecoveredSnapshotReader.ReadObjects(snapshot, "slots", Kind);
        slotLevels = RecoveredSnapshotReader.ReadObjects(snapshot, "slot_levels", Kind);

        // Every recovered row of synonym_slots carries reroll_lot_table_id = 0,
        // so this table ships empty. It is read for shape only; rerolls run off
        // the flat reroll_cost instead.
        slotRerollLots = RecoveredSnapshotReader.ReadObjects(snapshot, "slot_reroll_lots", Kind);

        synonymsById = RecoveredSnapshotReader.Index(synonyms, "id", "synonym");
        seriesById = RecoveredSnapshotReader.Index(series, "id", "synonym series");
        slotsBySlot = RecoveredSnapshotReader.Index(slots, "slot", "synonym slot");
        slotLevelsByLevel = RecoveredSnapshotReader.Index(
            slotLevels,
            "level",
            "synonym slot level");
        synonymIds = RecoveredSnapshotReader.ReadOnly(synonymsById.Keys.OrderBy(id => id));

        Validate();
    }

    public int SlotCount => slots.Count;

    public int MaxSlotLevel => slotLevelsByLevel.Keys.Max();

    public IReadOnlyList<int> SynonymIds => synonymIds;

    public IReadOnlyList<JsonObject> Synonyms =>
        RecoveredSnapshotReader.ReadOnly(synonyms.Select(RecoveredSnapshotReader.Clone));

    public IReadOnlyList<JsonObject> Series =>
        RecoveredSnapshotReader.ReadOnly(series.Select(RecoveredSnapshotReader.Clone));

    public bool HasSynonym(int synonymId) => synonymsById.ContainsKey(synonymId);

    public SynonymDefinition Synonym(int synonymId)
    {
        if (!synonymsById.TryGetValue(synonymId, out var row))
        {
            throw new KeyNotFoundException(
                $"The recovered synonym snapshot has no synonym {synonymId}.");
        }

        return new SynonymDefinition(
            synonymId,
            RecoveredSnapshotReader.ReadText(row, "name"),
            RecoveredSnapshotReader.ReadInt(row, "series_id", "synonym"),
            RecoveredSnapshotReader.ReadInt(row, "no", "synonym"),
            RecoveredSnapshotReader.Clone(row));
    }

    public SynonymSlotDefinition Slot(int slot)
    {
        if (!slotsBySlot.TryGetValue(slot, out var row))
        {
            throw new KeyNotFoundException(
                $"The recovered synonym snapshot has no slot {slot}.");
        }

        return new SynonymSlotDefinition(
            slot,
            RecoveredSnapshotReader.ReadInt(row, "unlock_cost", "synonym slot"),
            RecoveredSnapshotReader.ReadInt(row, "default_param_rate_max_hp", "synonym slot"),
            RecoveredSnapshotReader.ReadInt(row, "default_param_rate_attack", "synonym slot"),
            RecoveredSnapshotReader.ReadInt(row, "reroll_cost", "synonym slot"));
    }

    public SynonymSlotLevelDefinition SlotLevel(int level)
    {
        if (!slotLevelsByLevel.TryGetValue(level, out var row))
        {
            throw new KeyNotFoundException(
                $"The recovered synonym snapshot has no slot level {level}.");
        }

        return new SynonymSlotLevelDefinition(
            level,
            RecoveredSnapshotReader.ReadInt(row, "cost", "synonym slot level"),
            RecoveredSnapshotReader.ReadInt(row, "strength", "synonym slot level"));
    }

    /// <summary>
    /// Splits a slot level's strength into the max_hp / attack pair the client
    /// renders in UserUnitSynonymResponseData.
    ///
    /// The official split rule is not recoverable from the IL2CPP dump (method
    /// bodies are stripped), so this reproduces it from what the dump does
    /// prove: SynonymSlotParameterLotteryResultWindow shows _strengthText next
    /// to before/after pairs for BOTH max_hp and attack, each coloured by
    /// AfterTextColor(before, after) — so a reroll moves both numbers and the
    /// strength stays their shared total. Each point of strength is therefore
    /// awarded independently at the Master basis points (8000 max_hp / 2000
    /// attack), which keeps max_hp + attack == strength exactly and makes the
    /// expected split match Master without inventing a spread constant.
    ///
    /// <paramref name="choose"/> is the same seam RecoveredRuinExplorationCatalog
    /// uses: tests pass a deterministic chooser, production leaves it null.
    /// </summary>
    public SynonymSlotParameters RollParameters(
        int slot,
        int level,
        Func<int, int>? choose = null)
    {
        var definition = Slot(slot);
        var strength = SlotLevel(level).Strength;
        var maxHpRate = definition.DefaultParamRateMaxHp;
        var attackRate = definition.DefaultParamRateAttack;
        var totalRate = checked(maxHpRate + attackRate);
        if (totalRate != ParameterRateScale)
        {
            throw new InvalidOperationException(
                $"Recovered synonym slot {slot} parameter rates sum to {totalRate}, expected {ParameterRateScale}.");
        }

        var maxHp = 0;
        for (var point = 0; point < strength; point++)
        {
            var roll = choose?.Invoke(totalRate) ??
                RandomNumberGenerator.GetInt32(totalRate);
            if (roll is < 0 || roll >= totalRate)
            {
                throw new InvalidOperationException(
                    "The synonym slot parameter chooser returned an out-of-range value.");
            }

            if (roll < maxHpRate)
            {
                maxHp++;
            }
        }

        return new SynonymSlotParameters(maxHp, strength - maxHp);
    }

    /// <summary>
    /// The deterministic split used when a slot is unlocked or levelled and the
    /// player has not paid for a reroll: strength distributed at the Master
    /// basis points, with the rounding remainder going to max_hp so the pair
    /// still totals strength.
    /// </summary>
    public SynonymSlotParameters DefaultParameters(int slot, int level)
    {
        var definition = Slot(slot);
        var strength = SlotLevel(level).Strength;
        var attack = (int)((long)strength * definition.DefaultParamRateAttack / ParameterRateScale);
        return new SynonymSlotParameters(strength - attack, attack);
    }

    private void Validate()
    {
        if (synonyms.Count == 0)
        {
            throw new InvalidOperationException(
                "The recovered synonym snapshot contains no synonyms.");
        }

        if (slots.Count == 0)
        {
            throw new InvalidOperationException(
                "The recovered synonym snapshot contains no slots.");
        }

        if (slotLevels.Count == 0)
        {
            throw new InvalidOperationException(
                "The recovered synonym snapshot contains no slot levels.");
        }

        foreach (var row in synonyms)
        {
            var seriesId = RecoveredSnapshotReader.ReadInt(row, "series_id", "synonym");
            if (!seriesById.ContainsKey(seriesId))
            {
                var id = RecoveredSnapshotReader.ReadInt(row, "id", "synonym");
                throw new InvalidOperationException(
                    $"Recovered synonym {id} references unknown series {seriesId}.");
            }
        }

        var slotNumbers = slotsBySlot.Keys.OrderBy(slot => slot).ToArray();
        for (var index = 0; index < slotNumbers.Length; index++)
        {
            if (slotNumbers[index] != index + 1)
            {
                throw new InvalidOperationException(
                    "The recovered synonym slots are not numbered contiguously from 1.");
            }
        }

        var levels = slotLevelsByLevel.Keys.OrderBy(level => level).ToArray();
        for (var index = 0; index < levels.Length; index++)
        {
            if (levels[index] != index + 1)
            {
                throw new InvalidOperationException(
                    "The recovered synonym slot levels are not numbered contiguously from 1.");
            }
        }

        var previousStrength = 0;
        foreach (var level in levels)
        {
            var strength = RecoveredSnapshotReader.ReadInt(
                slotLevelsByLevel[level],
                "strength",
                "synonym slot level");
            if (strength <= 0)
            {
                throw new InvalidOperationException(
                    $"Recovered synonym slot level {level} has a non-positive strength.");
            }

            if (strength < previousStrength)
            {
                throw new InvalidOperationException(
                    $"Recovered synonym slot level {level} lowers strength below level {level - 1}.");
            }

            previousStrength = strength;
        }

        if (slotRerollLots.Count != 0)
        {
            throw new InvalidOperationException(
                "The recovered synonym snapshot unexpectedly ships reroll lot rows; " +
                "the flat reroll_cost path no longer covers every slot.");
        }
    }
}

internal sealed record SynonymDefinition(
    int Id,
    string Name,
    int SeriesId,
    int No,
    JsonObject Row);

internal sealed record SynonymSlotDefinition(
    int Slot,
    int UnlockCost,
    int DefaultParamRateMaxHp,
    int DefaultParamRateAttack,
    int RerollCost);

internal sealed record SynonymSlotLevelDefinition(
    int Level,
    int Cost,
    int Strength);

internal sealed record SynonymSlotParameters(int MaxHp, int Attack);
