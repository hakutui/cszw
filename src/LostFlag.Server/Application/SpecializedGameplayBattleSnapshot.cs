using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private void RequirePublishedId(string mode, int id, DateTimeOffset now, bool allowGrace = false)
    {
        var options = configuration.GetSection(GameplayPublicationOptions.SectionName).Get<GameplayPublicationOptions>()
            ?? new GameplayPublicationOptions();
        if (mode == "raid" && options.EnforceWindow && options.EnableRaidMonthlyCalendar)
        {
            if (id is < 1 or > RaidCalendar.PeriodCount)
                throw Error("invalid_raid_id", "调伏战期数不正确。");
            var window = RaidCalendar.Window(options, id);
            if (!options.EnableRaid || !(allowGrace ? window.IsVisible(now) : window.IsCombat(now)))
                throw Error("specialized_event_unpublished", "该调伏战不在当前操作的开放期限内。");
            return;
        }
        if (mode == "totalwar" && options.EnforceWindow && options.EnableTotalWarMonthlyCalendar)
        {
            if (id is < 1 or > TotalWarCalendar.PeriodCount)
                throw Error("invalid_totalwar_id", "封灭战期数不正确。");
            var window = TotalWarCalendar.Window(options, id);
            if (!options.EnableTotalWar || !(allowGrace ? window.IsVisible(now) : window.IsCombat(now)))
                throw Error("specialized_event_unpublished", "该封灭战不在当前操作的开放期限内。");
            return;
        }
        var current = mode == "raid"
            ? SpecializedGameplayPublicationResolver.CurrentRaidId(options, now, raidCatalog.RaidIds)
            : SpecializedGameplayPublicationResolver.CurrentTotalWarId(options, now, totalWarCatalog.ChronologicalTotalWarIds);
        if (options.EnforceWindow && id != current)
            throw Error("specialized_event_unpublished", "该玩法活动未开放。");
    }

    private async Task<JsonArray> NormalizeBattleDecksAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonNode? node, DateTimeOffset now, CancellationToken ct, bool allowRuinExplorationEquipment = false,
        bool allowRaidRuinExplorationEquipment = false)
    {
        var input = node?.DeepClone() as JsonArray;
        var guests = new Dictionary<int, MercenaryBattleSelection>();
        if (input is not null)
            foreach (var deck in input.OfType<JsonObject>())
            {
                if (!deck.ContainsKey("ruin_id")) deck["ruin_id"] = 0;
                if (deck["positions"] is not JsonArray positions) throw GameplayMercenarySelection.Invalid("guest_positions_shape");
                var selections = GameplayMercenarySelection.Nested(positions, user);
                if (selections.Count > 1) throw GameplayMercenarySelection.Invalid("guest_nested_count");
                if (selections.SingleOrDefault() is { } guest)
                {
                    var occupied = positions.OfType<JsonObject>().Count(p => Number(p, "unit_id") > 0);
                    if (positions.OfType<JsonObject>().Any(p => p["mercenary"] is null && Number(p, "unit_id") == guest.UnitId))
                        throw GameplayMercenarySelection.Invalid("guest_owned_unit");
                    if (occupied > (allowRuinExplorationEquipment || allowRaidRuinExplorationEquipment
                        ? PermanentExpeditionPolicy.MaxParticipants : PermanentExpeditionPolicy.MaxParticipants - 1))
                        throw GameplayMercenarySelection.Invalid("guest_owned_count");
                    if (positions.OfType<JsonObject>().Count(p => Number(p, "pos") == guest.Position) > 1)
                        throw GameplayMercenarySelection.Invalid("guest_position_duplicate");
                    if (!guests.TryAdd(Number(deck, "deck_id"), guest)) throw GameplayMercenarySelection.Invalid("guest_deck_duplicate");
                }
                foreach (var position in positions.OfType<JsonObject>()) position.Remove("mercenary");
            }
        var decks = SpecializedDeckPolicy.Parse(input);
        if (guests.Count > 1) throw GameplayMercenarySelection.Invalid("guest_deck_count");
        if (decks.Any(d => guests.ContainsKey(d.DeckId) && d.Positions.Count == 0))
            throw GameplayMercenarySelection.Invalid("guest_owned_empty");
        if (guests.Any(g => decks.All(d => d.DeckId != g.Key))) throw GameplayMercenarySelection.Invalid("guest_deck_missing");
        var frozenGuests = new Dictionary<int, JsonObject>();
        foreach (var entry in guests)
            frozenGuests.Add(entry.Key, await FreezeMercenaryAsync(c, t, user, entry.Value, ct));
        await PostgresDeckOwnershipValidator.ValidateAsync(c, t, user, decks,
            services.GetRequiredService<AlphaPlayableUnitCatalog>(), ct, verifiedGuests:
            frozenGuests.ToDictionary(entry => entry.Key, entry => Number(entry.Value["mercenary_info"]!.AsObject(), "unit_id")));
        var normalized = DeckFlowService.BuildUserDecks(decks);
        await EnsureEquipmentAvailableAsync(c, t, user, normalized, now, ct,
            allowRuinExplorationEquipment || allowRaidRuinExplorationEquipment);
        foreach (var deck in normalized.OfType<JsonObject>())
            if (guests.TryGetValue(Number(deck, "deck_id"), out var guest))
                deck["positions"]!.AsArray().Add(new JsonObject
                {
                    ["pos"] = PieceText(guest.Position), ["unit_id"] = "0", ["equipments"] = new JsonArray(),
                    ["mercenary"] = frozenGuests[Number(deck, "deck_id")]
                });
        foreach (var deck in normalized.OfType<JsonObject>())
            await BattleMechanismSnapshot.FreezeAsync(c, t, user, deck, null, ct, services.GetRequiredService<AlphaPlayableUnitCatalog>());
        return normalized;
    }

    private static void RequireBattleDeck(JsonNode decks, int id)
    {
        if (decks is not JsonArray list || list.OfType<JsonObject>().SingleOrDefault(d => Number(d, "deck_id") == id)
            is not { } deck || deck["positions"] is not JsonArray positions ||
            !positions.OfType<JsonObject>().Any(p => Number(p, "unit_id") > 0 || p["mercenary"] is JsonObject))
            throw Error("specialized_deck_empty", "开战编队没有角色。");
    }

    private static async Task EnsureTotalWarStageResourcesAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int eventId, int phase, int stage, JsonObject deck, CancellationToken ct)
    {
        var current = SpecializedDeckPolicy.Parse(new JsonArray(CanonicalizeStoredDeck(deck))).Single();
        var units = current.Positions.Select(position => position.UnitId).ToHashSet();
        var mirrors = current.Positions.SelectMany(position => position.Equipments).Select(gear => gear.AuthId)
            .Where(auth => auth > 0).ToHashSet();
        var candidateGuest = deck["positions"]!.AsArray().OfType<JsonObject>().SingleOrDefault(p => p["mercenary"] is not null)?["mercenary"];
        await using var command = new NpgsqlCommand("""
            SELECT DISTINCT ON(d.stage_id) d.deck_json::text FROM player_totalwar_stage_deck_infos d
            JOIN player_totalwar_stages s ON s.user_id=d.user_id AND s.totalwar_id=d.totalwar_id
                AND s.event_phase=d.event_phase AND s.stage_id=d.stage_id AND s.status=50
            WHERE d.user_id=@user AND d.totalwar_id=@event AND d.event_phase=@phase AND d.stage_id<>@stage
                AND d.deck_type=1
            ORDER BY d.stage_id,d.updated_at DESC;
            """, c, t);
        command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("event", eventId);
        command.Parameters.AddWithValue("phase", phase); command.Parameters.AddWithValue("stage", stage);
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var otherDeck = JsonNode.Parse(reader.GetString(0))!.AsObject();
            if (candidateGuest is not null &&
                otherDeck["positions"]!.AsArray().OfType<JsonObject>().Any(p => p["mercenary"] is not null))
                throw Error("totalwar_stage_mercenary_used", "本次封灭战的支援已在其他战场出战。");
            var otherPositions = otherDeck["positions"]!.AsArray().OfType<JsonObject>().ToArray();
            if (otherPositions.Any(position => position["mercenary"] is null && units.Contains(Number(position, "unit_id"))) ||
                otherPositions.SelectMany(position => position["equipments"]!.AsArray().OfType<JsonObject>())
                    .Any(gear => gear["auth_id"] is not null && mirrors.Contains(Number(gear, "auth_id"))))
                throw Error("totalwar_stage_resource_used", "封灭战各战场不能重复使用角色或镜子。");
        }
    }

    private async Task AddRaidAttemptAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, RaidBattleRow battle, int deckId, DateTimeOffset now, CancellationToken ct)
    {
        RequireBattleDeck(battle.Deck, deckId);
        var selected = battle.Deck.AsArray().OfType<JsonObject>().Single(d => Number(d, "deck_id") == deckId);
        if (selected["positions"]!.AsArray().OfType<JsonObject>().SingleOrDefault(p => p["mercenary"] is not null)?["mercenary"] is JsonObject guest)
            await PostgresGameplayMercenaryUses.RecordAsync(c, t, user, "raid", battle.BattleId, guest, now, ct,
                enableDailyBorrowLimit);
        var json = (string?)await ScalarAsync(c, t,
            "SELECT sorted_out_decks_info_json::text FROM player_raid_boss_battles WHERE battle_id=@battle;",
            ct, ("battle", battle.BattleId));
        var attempts = JsonNode.Parse(json ?? "[]")!.AsArray();
        if (attempts.OfType<JsonObject>().Any(a => Number(a, "deck_id") == deckId))
            throw Error("raid_deck_already_used", "该调伏队已经出战，请选择其他队伍。");
        var snapshot = await ReadRaidSnapshotAsync(c, t, battle.BattleId, ct);
        if (snapshot["revision"]?.ToString() == RaidSnapshotRevision && deckId != attempts.Count + 1)
            throw Error("raid_deck_out_of_order", "调伏战必须从第一队开始顺次出阵。");
        attempts.Add(new JsonObject
        {
            ["out_no"] = (attempts.Count + 1).ToString(CultureInfo.InvariantCulture),
            ["phase_no"] = battle.PhaseNo.ToString(CultureInfo.InvariantCulture),
            ["deck_id"] = deckId.ToString(CultureInfo.InvariantCulture), ["is_committed"] = "0"
        });
        await ExecuteAsync(c, t, """
            UPDATE player_raid_boss_battles SET status=10,sorted_out_decks_info_json=@attempts,updated_at=@now
            WHERE battle_id=@battle AND completed_at IS NULL;
            """, ct, ("attempts", attempts), ("now", now), ("battle", battle.BattleId));
    }

    private static async Task<JsonArray> BuildRaidDropsAsync(NpgsqlConnection c, NpgsqlTransaction t,
        Guid battleId, JsonArray rewards, JsonArray pieces, CancellationToken ct)
    {
        var json = (string?)await ScalarAsync(c, t,
            "SELECT drop_info_json::text FROM player_raid_boss_battles WHERE battle_id=@battle;", ct, ("battle", battleId));
        var accumulated = JsonNode.Parse(json ?? "[]") as JsonArray ?? new JsonArray();
        foreach (var reward in rewards.OfType<JsonObject>())
            accumulated.Add(new JsonObject
            {
                ["reward_type"] = reward["any_type"]!.DeepClone(), ["reward_id"] = reward["any_id"]!.DeepClone(),
                ["reward_num"] = reward["any_num"]!.DeepClone(), ["is_effective"] = "1", ["is_add_skill"] = "0"
            });
        foreach (var piece in pieces.OfType<JsonObject>())
            accumulated.Add(new JsonObject
            {
                ["reward_type"] = "7012", ["reward_id"] = piece["auth_id"]!.DeepClone(),
                ["reward_num"] = "1", ["is_effective"] = "1", ["is_add_skill"] = "0"
            });
        return accumulated;
    }
}
