using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed class DeckFlowService(
    IPlayerStore playerStore,
    IPlayerEquipmentReader equipmentReader,
    IPlayerEquipmentWarehouseStore warehouseStore,
    AlphaPlayableUnitCatalog unitCatalog,
    ILogger<DeckFlowService> logger)
{
    private const int MaxNormalDecks = 7;
    private const int MaxNormalPositions = 9;
    private const int MaxNativeEquipmentPlaceholders = 4;
    private const int MaxAutoTimelineEntries = 24;
    private const int MinAutoSetting = 10;
    private const int MaxAutoSetting = 14;

    public async Task<FlowResponse> SaveDecksAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = RequireSessionPlayer(request);
        IReadOnlyList<PlayerDeckRecord> decks;
        try
        {
            var equipments = await equipmentReader.GetEquipmentsAsync(
                player.UserId,
                cancellationToken);
            var warehouseAuthIds = (await warehouseStore.GetWarehouseEquipmentsAsync(
                    player.UserId,
                    PlayerEquipmentWarehousePolicy.DefaultWarehouseId,
                    cancellationToken))
                .Select(equipment => equipment.AuthId)
                .ToHashSet();
            decks = ParseDecks(
                request.Body,
                player,
                equipments,
                warehouseAuthIds,
                unitCatalog);
        }
        catch (ProtocolException exception)
        {
            logger.LogWarning(
                "Rejected deck save user={UserId} code={Code} assignments={Assignments} body_shape={BodyShape} auto_settings={AutoSettings}",
                player.UserId,
                exception.Code,
                DescribeAssignments(request.Body, player),
                DescribeBodyShape(request.Body),
                DescribeAutoSettings(request.Body));
            throw;
        }

        PlayerRecord? updated;
        try
        {
            updated = await playerStore.ReplaceNormalDecksAsync(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                decks,
                cancellationToken);
        }
        catch (PlayerEquipmentInWarehouseException)
        {
            throw new ProtocolException(
                "deck_equipment_in_warehouse",
                "仓库中的装备不能编入队伍，请先取出。");
        }
        catch (PlayerEquipmentUnavailableException)
        {
            throw new ProtocolException(
                "deck_equipment_not_owned",
                "所选装备已不存在或已被出售，请重新选择编队装备。");
        }
        if (updated is null)
        {
            throw new ProtocolException("unauthorized", "The account session is not valid.");
        }

        return new FlowResponse(
            new JsonObject { ["user_decks"] = BuildUserDecks(updated) },
            updated);
    }

    public static JsonArray BuildUserDecks(PlayerRecord player) => BuildUserDecks(player.Decks);

    public static JsonArray BuildUserDecks(IReadOnlyList<PlayerDeckRecord> source)
    {
        var decks = new JsonArray();
        foreach (var deck in source.OrderBy(entry => entry.DeckId))
        {
            var positions = new JsonArray();
            foreach (var position in deck.Positions.OrderBy(entry => entry.Pos))
            {
                positions.Add(
                    new JsonObject
                    {
                        ["pos"] = position.Pos.ToString(CultureInfo.InvariantCulture),
                        ["unit_id"] = position.UnitId.ToString(CultureInfo.InvariantCulture),
                        ["equipments"] = BuildEquipments(position.Equipments),
                        ["mercenary"] = null
                    });
            }

            decks.Add(
                new JsonObject
                {
                    ["deck_id"] = deck.DeckId.ToString(CultureInfo.InvariantCulture),
                    ["positions"] = positions,
                    // No synthetic all-zero settings: keep legacy null and return
                    // only actual validated native settings saved by the player.
                    ["auto_settings"] = BuildAutoSettings(deck)
                });
        }

        return decks;
    }

    private static JsonObject? BuildAutoSettings(PlayerDeckRecord deck) => deck.AutoSettings is not { } settings
        ? null
        : new JsonObject
        {
            ["deck_id"] = deck.DeckId.ToString(CultureInfo.InvariantCulture),
            ["ruin_id"] = "0", ["deck_group_id"] = "0",
            ["auto_loop_start"] = settings.LoopStart.ToString(CultureInfo.InvariantCulture),
            ["auto_loop_end"] = settings.LoopEnd.ToString(CultureInfo.InvariantCulture),
            ["auto_timeline_skip_setting"] = settings.SkipSetting.ToString(CultureInfo.InvariantCulture),
            ["auto_timeline"] = new JsonArray(settings.Timeline.Select(entry => new JsonObject
            {
                ["id"] = entry.Id.ToString(CultureInfo.InvariantCulture),
                ["pos"] = entry.Pos.ToString(CultureInfo.InvariantCulture),
                ["auto_setting"] = entry.AutoSetting.ToString(CultureInfo.InvariantCulture)
            }).ToArray())
        };

    private static IReadOnlyList<PlayerDeckRecord> ParseDecks(
        JsonObject body,
        PlayerRecord player,
        IReadOnlyList<PlayerEquipmentRecord> equipments,
        IReadOnlySet<int> warehouseAuthIds,
        AlphaPlayableUnitCatalog unitCatalog)
    {
        var values = GetDeckValues(body);
        if (values.Count > MaxNormalDecks)
        {
            throw new ProtocolException(
                "invalid_decks",
                "The request body must include at most seven normal user_decks.");
        }

        var ownedUnits = player.Units.ToDictionary(unit => unit.UnitId);
        var ownedEquipmentAuthIds = equipments.Select(equipment => equipment.AuthId).ToHashSet();
        var deckIds = new HashSet<int>();
        var decks = new List<PlayerDeckRecord>();
        foreach (var node in values)
        {
            if (node is not JsonObject deck)
            {
                throw InvalidDecks();
            }

            var deckId = RequireInt(deck, "deck_id", "invalid_deck_id");
            if (deckId is < 1 or > MaxNormalDecks || !deckIds.Add(deckId))
            {
                throw new ProtocolException(
                    "invalid_deck_id",
                    "Normal deck IDs must be unique integers from 1 through 7.");
            }

            RequireZero(deck, "ruin_id", "unsupported_deck_ruin");
            var autoSettings = ParseAutoSettings(deck["auto_settings"], deckId);

            if (deck["positions"] is not JsonArray positionValues ||
                positionValues.Count > MaxNormalPositions)
            {
                throw new ProtocolException(
                    "invalid_deck_positions",
                    "A normal deck must include at most nine positions.");
            }

            var positions = new List<PlayerDeckPositionRecord>();
            var positionIds = new HashSet<int>();
            var unitIds = new HashSet<int>();
            var equipmentAuthIds = new HashSet<int>();
            var participants = positionValues.OfType<JsonObject>()
                .Select(position => RequireInt(position, "unit_id", "invalid_deck_unit"))
                .Where(ownedUnits.ContainsKey).ToArray();
            foreach (var positionNode in positionValues)
            {
                if (positionNode is not JsonObject position)
                {
                    throw InvalidDeckPositions();
                }

                var pos = RequireInt(position, "pos", "invalid_deck_position");
                if (pos is < 1 or > MaxNormalPositions || !positionIds.Add(pos))
                {
                    throw new ProtocolException(
                        "invalid_deck_position",
                        "Deck positions must be unique integers from 1 through 9.");
                }

                var unitId = RequireInt(position, "unit_id", "invalid_deck_unit");
                if (unitId < 0)
                {
                    throw new ProtocolException(
                        "invalid_deck_unit",
                        "A deck position unit_id must be zero or a positive integer.");
                }

                if (unitId == 0)
                {
                    _ = ParseEquipments(
                        position["equipments"],
                        unit: null,
                        ownedEquipmentAuthIds,
                        warehouseAuthIds,
                        equipmentAuthIds,
                        unitCatalog, deckId, pos);
                    continue;
                }

                if (!ownedUnits.TryGetValue(unitId, out var unit))
                {
                    throw new ProtocolException(
                        "deck_unit_not_owned",
                        $"Unit {unitId} is not owned by this player.");
                }

                if (!unitIds.Add(unitId))
                {
                    throw new ProtocolException(
                        "duplicate_deck_unit",
                        "A normal deck cannot contain the same unit more than once.");
                }

                var positionEquipments = ParseEquipments(
                    position["equipments"],
                    unit,
                    ownedEquipmentAuthIds,
                    warehouseAuthIds,
                    equipmentAuthIds,
                    unitCatalog, deckId, pos, BattleStartMechanismPolicy.ReceivesPotential(unitId, participants, unitCatalog));
                positions.Add(new PlayerDeckPositionRecord(pos, unitId, positionEquipments));
            }

            decks.Add(
                new PlayerDeckRecord(
                    deckId,
                    positions.OrderBy(position => position.Pos).ToArray())
                {
                    AutoSettings = autoSettings
                });
        }

        return decks.OrderBy(deck => deck.DeckId).ToArray();
    }

    private static IReadOnlyList<PlayerDeckEquipmentRecord> ParseEquipments(
        JsonNode? node,
        PlayerUnitRecord? unit,
        IReadOnlySet<int> ownedEquipmentAuthIds,
        IReadOnlySet<int> warehouseAuthIds,
        ISet<int> deckEquipmentAuthIds,
        AlphaPlayableUnitCatalog unitCatalog, int deckId, int position, bool releasePotential = false)
    {
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray equipments ||
            equipments.Count > MaxNativeEquipmentPlaceholders)
        {
            throw new ProtocolException(
                "unsupported_deck_equipment",
                "编队装备数据格式不正确。");
        }

        var result = new List<PlayerDeckEquipmentRecord>();
        var seenSlots = new HashSet<int>();
        foreach (var equipmentNode in equipments)
        {
            if (equipmentNode is not JsonObject equipment)
            {
                throw UnsupportedEquipment();
            }

            var slot = RequireInt(equipment, "slot", "unsupported_deck_equipment");
            var authId = RequireInt(equipment, "auth_id", "unsupported_deck_equipment");
            if (slot is < 1 or > MaxNativeEquipmentPlaceholders || authId < 0)
            {
                throw UnsupportedEquipment();
            }

            if (!seenSlots.Add(slot))
            {
                throw new ProtocolException(
                    "duplicate_deck_equipment_slot",
                    "同一角色的装备槽位不能重复。");
            }

            if (authId == 0)
            {
                continue;
            }

            if (unit is null)
            {
                throw new ProtocolException(
                    "deck_equipment_without_unit",
                    $"第{deckId}队位置{position}没有角色，但仍带有镜子。请清除该位置的镜子后重新保存编队。");
            }

            if (!ownedEquipmentAuthIds.Contains(authId))
            {
                if (warehouseAuthIds.Contains(authId))
                {
                    throw new ProtocolException(
                        "deck_equipment_in_warehouse",
                        "仓库中的装备不能编入队伍，请先取出。");
                }

                throw new ProtocolException(
                    "deck_equipment_not_owned",
                    $"装备实例 {authId} 不属于当前玩家。");
            }

            if (!UnitRankEquipmentSlotPolicy.TryGetAllowedSlotCount(
                    unitCatalog,
                    unit.UnitId,
                    unit.UnitRank,
                    out var allowedSlotCount, releasePotential) ||
                slot > allowedSlotCount)
            {
                throw new ProtocolException(
                    "invalid_deck_equipment_slot",
                    $"第{deckId}队位置{position}的角色当前Rank {unit.UnitRank}未开放镜子槽位{slot}。请移除该槽位的镜子后重新保存编队。");
            }

            if (!deckEquipmentAuthIds.Add(authId))
            {
                throw new ProtocolException(
                    "duplicate_deck_equipment",
                    "同一件装备不能在一个编队中重复使用。");
            }

            result.Add(new PlayerDeckEquipmentRecord(slot, authId));
        }

        return result.OrderBy(equipment => equipment.Slot).ToArray();
    }

    private static string DescribeAssignments(JsonObject body, PlayerRecord player)
    {
        // Selected numeric identifiers only: no decrypted body, names, sessions
        // or credentials. Bounds also apply to malformed requests.
        JsonArray decks;
        try { decks = GetDeckValues(body); }
        catch (ProtocolException) { return "unavailable"; }
        static int? Number(JsonNode? value) => int.TryParse(value?.ToString(),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;
        return string.Join(";", decks.Take(MaxNormalDecks).OfType<JsonObject>().SelectMany(deck =>
            (deck["positions"] as JsonArray ?? []).Take(MaxNormalPositions).OfType<JsonObject>().Select(pos =>
                $"deck={Number(deck["deck_id"])} pos={Number(pos["pos"])} unit={Number(pos["unit_id"])} " +
                $"rank={player.Units.SingleOrDefault(u => u.UnitId == Number(pos["unit_id"]))?.UnitRank} " +
                "mirrors=" + string.Join(",", (pos["equipments"] as JsonArray ?? [])
                    .Take(MaxNativeEquipmentPlaceholders).OfType<JsonObject>()
                    .Select(e => $"{Number(e["slot"])}:{Number(e["auth_id"])}")))));
    }

    /// <summary>
    /// Projects the stored deck equipments back into the native wire shape. The
    /// client always sends the four native slots and <see cref="ParseEquipments"/>
    /// drops the zero placeholders instead of storing them, so replaying only the
    /// stored rows returned a short (usually empty) array. Battle start requires
    /// the full four-slot shape, so a player who opened the deck editor — or simply
    /// signed in again — replayed a truncated deck and was rejected with
    /// unsupported_battle_start_equipment before the battle could begin. Rebuild
    /// every slot here so the read path mirrors what the client sent.
    /// </summary>
    private static JsonArray BuildEquipments(
        IReadOnlyList<PlayerDeckEquipmentRecord> equipments)
    {
        var storedBySlot = new Dictionary<int, int>();
        foreach (var equipment in equipments)
        {
            storedBySlot[equipment.Slot] = equipment.AuthId;
        }

        var result = new JsonArray();
        for (var slot = 1; slot <= MaxNativeEquipmentPlaceholders; slot++)
        {
            var authId = storedBySlot.TryGetValue(slot, out var stored) ? stored : 0;
            result.Add(
                new JsonObject
                {
                    ["slot"] = slot.ToString(CultureInfo.InvariantCulture),
                    ["auth_id"] = authId.ToString(CultureInfo.InvariantCulture)
                });
        }

        return result;
    }

    /// <summary>
    /// Parses the per-deck automatic battle settings. The previous
    /// implementation only accepted one hard-coded shape (every one of the six
    /// front timeline rows pinned to auto_setting 14), so a player who changed
    /// any row was rejected with unsupported_deck_auto_settings and bounced out
    /// of the deck editor. Expedition decks already accept the full native
    /// range, so normal decks now use the same bounds
    /// (<see cref="Storage.ExpeditionDeckPolicy"/>): timeline ids 1-24 unique,
    /// pos 0-9, auto_setting 10-14, loop start 1-24, loop end at or after the
    /// start, skip flag 0 or 1.
    /// </summary>
    private static PlayerDeckAutoSettings? ParseAutoSettings(JsonNode? node, int deckId)
    {
        if (node is null)
        {
            return null;
        }

        if (node is not JsonObject settings)
        {
            throw UnsupportedAutoSettings();
        }

        foreach (var property in settings)
        {
            // The client echoes back the identifiers we hand out in
            // BuildAutoSettings. They carry no state of their own, so they are
            // accepted when they either stay zero or repeat this deck's id.
            if (property.Key is "deck_id" or "deck_group_id" or "ruin_id")
            {
                if (!IsZero(property.Value) &&
                    !(property.Key == "deck_id" && IsValue(property.Value, deckId)))
                {
                    throw UnsupportedAutoSettings();
                }

                continue;
            }

            if (property.Key is not (
                "auto_timeline" or
                "auto_loop_start" or
                "auto_loop_end" or
                "auto_timeline_skip_setting"))
            {
                throw UnsupportedAutoSettings();
            }
        }

        if (settings["auto_timeline"] is not JsonArray timeline)
        {
            throw UnsupportedAutoSettings();
        }

        // A cleared timeline is how the client says "no automatic settings".
        if (timeline.Count == 0 &&
            IsZero(settings["auto_loop_start"]) &&
            IsZero(settings["auto_loop_end"]) &&
            IsZero(settings["auto_timeline_skip_setting"]))
        {
            return null;
        }

        if (timeline.Count != MaxAutoTimelineEntries)
        {
            throw UnsupportedAutoSettings();
        }

        var loopStart = RequireAutoInt(settings["auto_loop_start"]);
        var loopEnd = RequireAutoInt(settings["auto_loop_end"]);
        var skipSetting = RequireAutoInt(settings["auto_timeline_skip_setting"]);
        if (loopStart is < 1 or > MaxAutoTimelineEntries ||
            loopEnd < loopStart ||
            loopEnd > MaxAutoTimelineEntries ||
            skipSetting is < 0 or > 1)
        {
            throw UnsupportedAutoSettings();
        }

        var timelineIds = new HashSet<int>();
        var entries = new List<PlayerDeckAutoEntry>(timeline.Count);
        foreach (var timelineNode in timeline)
        {
            if (timelineNode is not JsonObject entry ||
                entry.Any(property => property.Key is not ("id" or "pos" or "auto_setting")))
            {
                throw UnsupportedAutoSettings();
            }

            var timelineId = RequireAutoInt(entry["id"]);
            var pos = RequireAutoInt(entry["pos"]);
            var autoSetting = RequireAutoInt(entry["auto_setting"]);
            if (timelineId is < 1 or > MaxAutoTimelineEntries ||
                !timelineIds.Add(timelineId) ||
                pos is < 0 or > MaxNormalPositions ||
                autoSetting is < MinAutoSetting or > MaxAutoSetting)
            {
                throw UnsupportedAutoSettings();
            }

            entries.Add(new PlayerDeckAutoEntry(timelineId, pos, autoSetting));
        }

        return new PlayerDeckAutoSettings(
            entries.OrderBy(entry => entry.Id).ToArray(),
            loopStart,
            loopEnd,
            skipSetting);
    }

    private static int RequireAutoInt(JsonNode? node)
    {
        if (node is not JsonValue value)
        {
            throw UnsupportedAutoSettings();
        }

        if (value.TryGetValue<int>(out var integer))
        {
            return integer;
        }

        return value.TryGetValue<string>(out var text) &&
               int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer)
            ? integer
            : throw UnsupportedAutoSettings();
    }

    private static bool IsZero(JsonNode? node) =>
        node is null ||
        IsValue(node, 0) ||
        (node is JsonValue value &&
         value.TryGetValue<string>(out var text) &&
         string.Equals(text, string.Empty, StringComparison.Ordinal));

    private static bool IsValue(JsonNode? node, int expected)
    {
        if (node is not JsonValue value)
        {
            return false;
        }

        if (value.TryGetValue<int>(out var integer))
        {
            return integer == expected;
        }

        return value.TryGetValue<string>(out var text) &&
               int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out integer) &&
               integer == expected;
    }

    private static int RequireInt(JsonObject body, string name, string code)
    {
        if (body[name] is JsonValue value && value.TryGetValue<int>(out var result))
        {
            return result;
        }

        throw new ProtocolException(code, $"The request body must include integer '{name}'.");
    }

    private static void RequireZero(JsonObject body, string name, string code)
    {
        if (body[name] is null || IsValue(body[name], 0))
        {
            return;
        }

        throw new ProtocolException(code, $"'{name}' must remain zero in this compatibility slice.");
    }

    private static PlayerRecord RequireSessionPlayer(ProtocolRequest request) =>
        request.Player is not null && !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player
            : throw new ProtocolException("unauthorized", "A valid login session is required.");

    private static ProtocolException InvalidDecks() =>
        new("invalid_decks", "Each user_decks entry must be an object.");

    private static ProtocolException InvalidDeckPositions() =>
        new("invalid_deck_positions", "Each deck position must be an object.");

    private static ProtocolException UnsupportedEquipment() =>
        new("unsupported_deck_equipment", "编队装备数据格式不正确。");

    private static ProtocolException UnsupportedAutoSettings() =>
        new("unsupported_deck_auto_settings", "Non-default automatic deck settings are not supported.");

    private static JsonArray GetDeckValues(JsonObject body)
    {
        if (body["user_decks"] is JsonArray directValues)
        {
            return directValues;
        }

        // The native 7.4.0 client flattens its authenticated save envelope to
        // { user_id, uuid, decks }. Authorization still comes exclusively from
        // the encrypted protocol header and resolved session player.
        if (body["decks"] is JsonArray nativeValues)
        {
            return nativeValues;
        }

        if (body["requestData"] is JsonObject requestData)
        {
            if (requestData["user_decks"] is JsonArray wrappedValues)
            {
                return wrappedValues;
            }

            if (requestData["decks"] is JsonArray wrappedNativeValues)
            {
                return wrappedNativeValues;
            }
        }

        throw new ProtocolException(
            "invalid_decks",
            "The request body must include user_decks, decks, or a supported requestData wrapper.");
    }

    private static string DescribeBodyShape(JsonObject body)
    {
        var description = DescribeObject(body, depth: 4);
        return description.Length <= 512
            ? description
            : string.Concat(description.AsSpan(0, 509), "...");
    }

    private static string DescribeObject(JsonObject body, int depth)
    {
        const int maxProperties = 12;
        var properties = body
            .Take(maxProperties)
            .Select(property =>
                $"{SanitizePropertyName(property.Key)}:{DescribeNode(property.Value, depth - 1)}")
            .ToList();
        if (body.Count > maxProperties)
        {
            properties.Add("...");
        }

        return string.Concat("object{", string.Join('|', properties), "}");
    }

    private static string DescribeNode(JsonNode? node, int depth) =>
        node switch
        {
            null => "null",
            JsonObject value when depth > 0 => DescribeObject(value, depth),
            JsonObject => "object",
            JsonArray value when depth > 0 => DescribeArray(value, depth),
            JsonArray value => $"array[{value.Count}]",
            JsonValue value => value.GetValueKind().ToString(),
            _ => "unknown"
        };

    private static string DescribeArray(JsonArray values, int depth)
    {
        var first = values.FirstOrDefault();
        return first is null
            ? $"array[{values.Count}]"
            : $"array[{values.Count}]<{DescribeNode(first, depth - 1)}>";
    }

    private static string SanitizePropertyName(string name) =>
        new(
            name.Take(48)
                .Select(character =>
                    char.IsLetterOrDigit(character) || character is '_' or '-'
                        ? character
                        : '?')
                .ToArray());

    private static string DescribeAutoSettings(JsonObject body)
    {
        JsonArray decks;
        try
        {
            decks = GetDeckValues(body);
        }
        catch (ProtocolException)
        {
            return "unavailable";
        }

        var descriptions = decks
            .Take(MaxNormalDecks)
            .Select((node, index) =>
                node is JsonObject deck
                    ? $"deck{index + 1}:{DescribeAutoSettingsNode(deck["auto_settings"])}"
                    : $"deck{index + 1}:not-object")
            .ToList();
        var description = string.Join('|', descriptions);
        return description.Length <= 512
            ? description
            : string.Concat(description.AsSpan(0, 509), "...");
    }

    private static string DescribeAutoSettingsNode(JsonNode? node)
    {
        if (node is null)
        {
            return "null";
        }

        if (node is not JsonObject settings)
        {
            return DescribeNode(node, depth: 0);
        }

        var timelineDescription = settings["auto_timeline"] is JsonArray timeline
            ? string.Join(
                ',',
                timeline.Take(24).Select(
                    (entry, index) => entry is JsonObject value
                        ? $"{index + 1}[{DescribeNumeric(value["id"])},{DescribeNumeric(value["pos"])},{DescribeNumeric(value["auto_setting"])}]"
                        : $"{index + 1}[{DescribeNode(entry, depth: 0)}]"))
            : DescribeNode(settings["auto_timeline"], depth: 0);

        return string.Concat(
            "loop=",
            DescribeNumeric(settings["auto_loop_start"]),
            '/',
            DescribeNumeric(settings["auto_loop_end"]),
            '/',
            DescribeNumeric(settings["auto_timeline_skip_setting"]),
            ";timeline=",
            timelineDescription);
    }

    private static string DescribeNumeric(JsonNode? node)
    {
        if (node is JsonValue value && value.TryGetValue<int>(out var integer))
        {
            return integer.ToString(CultureInfo.InvariantCulture);
        }

        return DescribeNode(node, depth: 0);
    }
}
