using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

// Freezes a native ruin-battle deck inside the caller's player-asset transaction.
// This is a battle input snapshot only; it never reads or writes the saved ruin decks.
internal sealed class PostgresRuinBattleSnapshotLoader
{
    private readonly AlphaPlayableUnitCatalog catalog;
    private readonly NativeUnitParameterCalculator parameters;

    public PostgresRuinBattleSnapshotLoader(
        AlphaPlayableUnitCatalog catalog,
        NativeUnitParameterCalculator parameters)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(parameters);
        this.catalog = catalog;
        this.parameters = parameters;
    }

    internal static PlayerDeckRecord ParseDeck(JsonNode? node)
    {
        if (node is not JsonArray positions || positions.Count == 0)
        {
            throw InvalidDeck();
        }

        var normalizedPositions = new JsonArray();
        foreach (var value in positions)
        {
            // Accept any subset of the four native slots. The deck projection
            // only replays the equipment rows the player still owns, so a deck
            // the server itself handed back can be short, and ExpeditionDeckPolicy
            // below already tolerates that. Demanding the full placeholder set
            // here turned such a deck into a hard ruin-battle failure.
            if (value is not JsonObject position ||
                !HasExactlyKeys(position, "pos", "unit_id", "equipments", "mercenary") ||
                position["equipments"] is not JsonArray equipments || equipments.Count > 4)
            {
                throw InvalidDeck();
            }

            if (position["mercenary"] is not null)
            {
                throw new ProtocolException(
                    "unsupported_ruin_battle_mercenary",
                    "借用角色必须先通过支援快照验证，不能作为自有角色读取。");
            }

            normalizedPositions.Add(
                new JsonObject
                {
                    ["pos"] = position["pos"]?.DeepClone(),
                    ["unit_id"] = position["unit_id"]?.DeepClone(),
                    ["equipments"] = equipments.DeepClone()
                });
        }

        try
        {
            var parsed = ExpeditionDeckPolicy.Parse(
                new JsonArray(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["ruin_id"] = 0,
                        ["auto_settings"] = null,
                        ["positions"] = normalizedPositions
                    }),
                ruinId: 0);
            var deck = parsed.Single();
            return deck.Positions.Count == 0 ? throw InvalidDeck() : deck;
        }
        catch (ProtocolException)
        {
            throw InvalidDeck();
        }
    }

    // The caller holds the player asset lock and owns the enclosing transaction.
    internal async Task<JsonObject> LoadAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        PlayerDeckRecord deck,
        CancellationToken cancellationToken, int? verifiedGuestUnitId = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(deck);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(userId);
        if (deck.Positions.Count == 0)
        {
            throw InvalidDeck();
        }

        await PostgresDeckOwnershipValidator.ValidateAsync(
            connection, transaction, userId, [deck], catalog, cancellationToken, verifiedGuests:
            verifiedGuestUnitId is { } guest ? new Dictionary<int, int> { [deck.DeckId] = guest } : null);

        var unitIds = deck.Positions.Select(position => position.UnitId).Distinct().Order().ToArray();
        var equipmentAuthIds = deck.Positions.SelectMany(position => position.Equipments)
            .Select(equipment => equipment.AuthId).Distinct().Order().ToArray();
        var units = await ReadUnitsAsync(
            connection, transaction, userId, unitIds, cancellationToken);
        if (units.Count != unitIds.Length)
        {
            throw new ProtocolException(
                "deck_unit_not_owned",
                "编队角色不属于当前玩家，请重新编队。");
        }

        var ownedEquipment = await ReadEquipmentRowsAsync(
            connection, transaction, userId, equipmentAuthIds, cancellationToken);
        var skillSnapshot = await ReadSkillRowsAsync(
            connection, transaction, userId, unitIds, cancellationToken);

        var runningUnits = new JsonArray();
        foreach (var position in deck.Positions.OrderBy(position => position.Pos))
        {
            var unit = units[position.UnitId];
            if (!catalog.TryGetUnit(unit.UnitId, out var master) || master is null ||
                !parameters.TryCalculate(unit, out var calculated) || calculated is null)
            {
                throw new ProtocolException(
                    "invalid_ruin_battle_unit_state",
                    "遗迹战斗角色状态不正确，请调整角色后重试。");
            }

            runningUnits.Add(BuildRunningUnit(
                position,
                unit,
                master.BasicStats.Defense,
                calculated,
                ResolveSkills(unit, skillSnapshot.Skills)));
        }

        return new JsonObject
        {
            ["units"] = runningUnits,
            ["owned_units"] = new JsonArray(
                units.Values.OrderBy(unit => unit.UnitId)
                    .Select(unit => JsonSerializer.SerializeToNode(unit)).ToArray()),
            ["owned_equipment"] = ownedEquipment,
            ["unit_skills"] = skillSnapshot.Rows,
            ["additional_reward_slot"] = BattleStartMechanismPolicy.HasAdditionalRewardSlot(
                units.Values.Select(unit => new BattleDeckPositionSnapshot(1, unit.UnitId)
                {
                    UnitState = new(unit.UnitId, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank, unit.SkillMaxStep)
                    { SkillOverrides = ResolveSkills(unit, skillSnapshot.Skills).Select(skill =>
                        new BattleUnitSkillSnapshot(skill.LearningType, skill.SkillSlot, skill.SkillId, skill.SkillLevel)).ToArray() }
                }).ToArray(), catalog)
        };
    }

    internal JsonArray CaptureRescueUnits(PlayerRecord player, IReadOnlyList<PlayerUnitSkillRecord> skills)
    {
        var result = new JsonArray();
        foreach (var unit in player.Units)
        {
            if (!catalog.TryGetUnit(unit.UnitId, out var master) || master is null ||
                !parameters.TryCalculate(unit, out var calculated) || calculated is null) continue;
            var resolved = ResolveSkills(unit, skills);
            var running = BuildRunningUnit(new(1, unit.UnitId, []), unit, master.BasicStats.Defense, calculated, resolved);
            running["additional_reward_slot"] = BattleStartMechanismPolicy.HasAdditionalRewardSlot(
                [new BattleDeckPositionSnapshot(1, unit.UnitId)
                {
                    UnitState = new(unit.UnitId, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank, unit.SkillMaxStep)
                    { SkillOverrides = resolved.Select(skill => new BattleUnitSkillSnapshot(
                        skill.LearningType, skill.SkillSlot, skill.SkillId, skill.SkillLevel)).ToArray() }
                }], catalog);
            result.Add(running);
        }
        return result;
    }

    private static JsonObject BuildRunningUnit(
        PlayerDeckPositionRecord position,
        PlayerUnitRecord unit,
        int baseDefence,
        NativeUnitParameters calculated,
        IReadOnlyList<PlayerUnitSkillRecord> skills) =>
        new()
        {
            ["unit_id"] = Number(unit.UnitId),
            ["level"] = Number(unit.Level),
            ["rank"] = Number(unit.UnitRank),
            ["promotion_level"] = Number(unit.PromotionLevel),
            ["skill_max_step"] = Number(unit.SkillMaxStep),
            ["equipments"] = new JsonArray(position.Equipments.OrderBy(equipment => equipment.Slot)
                .Select(equipment => new JsonObject
                {
                    ["slot"] = Number(equipment.Slot),
                    ["auth_id"] = Number(equipment.AuthId)
                }).ToArray()),
            ["skills"] = new JsonArray(skills.Select(skill => new JsonObject
            {
                ["id"] = Number(skill.SkillId),
                ["level"] = Number(skill.SkillLevel),
                ["max_step"] = Number(unit.SkillMaxStep)
            }).ToArray()),
            ["unit_parameters"] = new JsonObject
            {
                ["max_hp"] = Number(calculated.NetMaxHp),
                ["attack"] = Number(calculated.NetAttack),
                // The frozen unit Master exposes only base defence (currently zero); no mode bonus exists.
                ["defence"] = Number(baseDefence)
            },
            ["pos"] = Number(position.Pos)
        };

    private static IReadOnlyList<PlayerUnitSkillRecord> ResolveSkills(
        PlayerUnitRecord unit,
        IReadOnlyList<PlayerUnitSkillRecord> persisted)
    {
        var resolved = new Dictionary<(int LearningType, int SkillSlot), PlayerUnitSkillRecord>();
        if (CompatibilityPlayerDefaults.StarterUnitSkills.TryGetValue(unit.UnitId, out var starterSkills))
        {
            foreach (var skill in starterSkills)
            {
                resolved[(0, skill.Slot)] = new PlayerUnitSkillRecord(
                    unit.UnitId,
                    LearningType: 0,
                    skill.Slot,
                    skill.SkillId,
                    skill.SkillLevel);
            }
        }

        // Keep every persisted row, including the Rank passive created by its existing persistence policy.
        foreach (var skill in persisted.Where(skill => skill.UnitId == unit.UnitId))
        {
            resolved[(skill.LearningType, skill.SkillSlot)] = skill;
        }

        return resolved.Values.OrderBy(skill => skill.LearningType).ThenBy(skill => skill.SkillSlot).ToArray();
    }

    private static async Task<Dictionary<int, PlayerUnitRecord>> ReadUnitsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int[] unitIds,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT unit_id, got_at, level, exp, promotion_level, unit_rank,
                   skill_max_step, is_view_promotion, synonym_max_hp, synonym_attack
            FROM player_units
            WHERE user_id=@user_id AND unit_id=ANY(@unit_ids)
            ORDER BY unit_id
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("unit_ids", unitIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var units = new Dictionary<int, PlayerUnitRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var unit = new PlayerUnitRecord(
                reader.GetInt32(0),
                reader.GetFieldValue<DateTimeOffset>(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetBoolean(7),
                reader.GetInt32(8),
                reader.GetInt32(9));
            units.Add(unit.UnitId, unit);
        }

        return units;
    }

    private static async Task<JsonArray> ReadEquipmentRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int[] authIds,
        CancellationToken cancellationToken)
    {
        if (authIds.Length == 0)
        {
            return new JsonArray();
        }

        const string sql = """
            SELECT *
            FROM player_equipments
            WHERE user_id=@user_id AND auth_id=ANY(@auth_ids)
            ORDER BY auth_id
            FOR UPDATE;
            """;
        return await ReadSourceRowsAsync(
            connection,
            transaction,
            sql,
            command =>
            {
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("auth_ids", authIds);
            },
            cancellationToken);
    }

    private static async Task<SkillSnapshot> ReadSkillRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int[] unitIds,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT *
            FROM player_unit_skills
            WHERE user_id=@user_id AND unit_id=ANY(@unit_ids)
            ORDER BY unit_id, learning_type, skill_slot
            FOR UPDATE;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("unit_ids", unitIds);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new JsonArray();
        var skills = new List<PlayerUnitSkillRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            skills.Add(
                new PlayerUnitSkillRecord(
                    reader.GetInt32(reader.GetOrdinal("unit_id")),
                    reader.GetInt32(reader.GetOrdinal("learning_type")),
                    reader.GetInt32(reader.GetOrdinal("skill_slot")),
                    reader.GetInt32(reader.GetOrdinal("skill_id")),
                    reader.GetInt32(reader.GetOrdinal("skill_level"))));
            rows.Add(ReadSourceRow(reader));
        }

        return new SkillSnapshot(rows, skills);
    }

    private static async Task<JsonArray> ReadSourceRowsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string sql,
        Action<NpgsqlCommand> configure,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        configure(command);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new JsonArray();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(ReadSourceRow(reader));
        }

        return rows;
    }

    private static JsonObject ReadSourceRow(NpgsqlDataReader reader)
    {
        var row = new JsonObject();
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            row[reader.GetName(ordinal)] = reader.IsDBNull(ordinal)
                ? null
                : JsonSerializer.SerializeToNode(reader.GetValue(ordinal));
        }

        return row;
    }

    private static bool HasExactlyKeys(JsonObject value, params string[] keys) =>
        value.Count == keys.Length && keys.All(value.ContainsKey);

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static ProtocolException InvalidDeck() =>
        new("invalid_ruin_battle_deck", "遗迹战斗编队格式不正确，请重新选择角色和装备。");

    private sealed record SkillSnapshot(
        JsonArray Rows,
        IReadOnlyList<PlayerUnitSkillRecord> Skills);
}
