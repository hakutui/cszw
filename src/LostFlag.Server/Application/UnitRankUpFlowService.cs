using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Versioned local Rank/awakening flow for all resource-complete playable units.
/// The immutable catalog carries 7.4.0 Rank rows; material totals are explicitly
/// identified as local compatibility rules.
/// </summary>
internal sealed class UnitRankUpFlowService(
    IPlayerStore playerStore,
    IUnitRankUpStore rankUpStore,
    UnitRankUpCatalog rankUpCatalog,
    UnitCaptureFlowService captureFlow,
    IOptions<UnitOptions> unitOptionsAccessor,
    IOptions<QuestOptions> questOptionsAccessor,
    TimeProvider timeProvider)
{
    private static readonly IReadOnlySet<string> RequiredTopLevelKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "unit_id",
            "rank"
        };
    private static readonly IReadOnlySet<string> AllowedTopLevelKeys =
        new HashSet<string>(RequiredTopLevelKeys, StringComparer.Ordinal)
        {
            "user_id",
            "uuid"
        };

    /// <summary>
    /// CharacterExchangeRankUpMaterialRequestData — character_id is the unit id,
    /// rank is the rank being awakened into, and exchange_num is how many generic
    /// shards the player wants converted into that unit's exclusive ones.
    /// </summary>
    private static readonly IReadOnlySet<string> RequiredExchangeKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "character_id",
            "rank",
            "exchange_num"
        };
    private static readonly IReadOnlySet<string> AllowedExchangeKeys =
        new HashSet<string>(RequiredExchangeKeys, StringComparer.Ordinal)
        {
            "user_id",
            "uuid"
        };

    private const string ExchangeBodyErrorCode =
        "invalid_unit_exchange_rank_up_material_body";
    private const string ExchangeIdentityErrorCode =
        "invalid_unit_exchange_rank_up_material_identity";
    private const string RankUpBodyErrorCode = "invalid_unit_rank_up_body";
    private const string RankUpIdentityErrorCode = "invalid_unit_rank_up_identity";

    private readonly UnitOptions unitOptions = unitOptionsAccessor.Value;
    private readonly QuestOptions questOptions = questOptionsAccessor.Value;

    public async Task<FlowResponse> RankUpAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!unitOptions.EnableRankUp)
        {
            return await captureFlow.CaptureRankUpAsync(request, cancellationToken);
        }

        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "unit_rank_up_requires_encryption",
                "角色觉醒需要加密请求。");
        }

        var player = await RequireCurrentSessionAsync(request, cancellationToken);
        var command = ParseCommand(request.Body, request, player);
        var result = await rankUpStore.RankUpAsync(
            command,
            (rule, skills, beforeUnit, afterUnit, beforeAssets, afterAssets) => BuildResponse(
                rule,
                skills,
                beforeUnit,
                afterUnit,
                beforeAssets,
                afterAssets).ToJsonString(),
            cancellationToken);

        return MapResult(result, player);
    }

    /// <summary>
    /// unit/exchange_rank_up_material — the route the awakening window uses when
    /// the player is short on the unit's exclusive shards. It trades generic
    /// material for those shards and awakens in the same call, which is why the
    /// response carries a rank_up block alongside the two exchange blocks.
    /// </summary>
    public async Task<FlowResponse> ExchangeRankUpMaterialAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (!unitOptions.EnableRankUp)
        {
            // Unlike unit/rank_up there is no captured native recording to replay
            // for this route, so it has to refuse rather than fall back.
            throw new ProtocolException(
                "unsupported_unit_rank_up",
                "该角色暂不支持觉醒。");
        }

        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "unit_rank_up_requires_encryption",
                "角色觉醒需要加密请求。");
        }

        var player = await RequireCurrentSessionAsync(request, cancellationToken);
        var (command, exchangeCount) = ParseExchangeCommand(request.Body, request, player);
        var result = await rankUpStore.RankUpAsync(
            command,
            (rule, skills, beforeUnit, afterUnit, beforeAssets, afterAssets) =>
                BuildExchangeResponse(
                    exchangeCount,
                    rule,
                    skills,
                    beforeUnit,
                    afterUnit,
                    beforeAssets,
                    afterAssets).ToJsonString(),
            cancellationToken);

        return MapResult(result, player);
    }

    private static FlowResponse MapResult(UnitRankUpResult result, PlayerRecord player) =>
        result.Status switch
        {
            UnitRankUpStatus.Completed or UnitRankUpStatus.Replayed =>
                new FlowResponse(ParseStoredResponse(result.StoredResponseJson), player),
            UnitRankUpStatus.Conflict => throw new ProtocolException(
                "unit_rank_up_operation_conflict",
                "同一个操作编号不能用于不同的觉醒请求。"),
            UnitRankUpStatus.Unauthorized => throw new ProtocolException(
                "unauthorized",
                "登录状态已变化，请重新登录后再进行觉醒。"),
            UnitRankUpStatus.UnitNotOwned => throw new ProtocolException(
                "unit_not_owned",
                "尚未拥有该角色。"),
            UnitRankUpStatus.InsufficientMaterials => throw new ProtocolException(
                "insufficient_rank_up_materials",
                "觉醒所需御魂不足。"),
            UnitRankUpStatus.RankCapReached => throw new ProtocolException(
                "unit_rank_up_cap_reached",
                "该角色已达到最高觉醒星级。"),
            UnitRankUpStatus.UnitStateConflict => throw new ProtocolException(
                "unit_rank_up_state_conflict",
                "角色觉醒状态已变化，请重新进入角色页面。"),
            UnitRankUpStatus.Unsupported => throw new ProtocolException(
                "unsupported_unit_rank_up",
                "该角色暂不支持觉醒。"),
            _ => throw new InvalidOperationException(
                $"Unsupported unit Rank-up result status {result.Status}.")
        };

    private async Task<PlayerRecord> RequireCurrentSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null ||
            string.IsNullOrWhiteSpace(request.Header.SessionId) ||
            !long.TryParse(
                request.Header.UserId,
                NumberStyles.Integer,
                CultureInfo.InvariantCulture,
                out var userId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required for unit Rank-up.");
        }

        return await playerStore.GetAuthorizedAsync(
            userId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken)
            ?? throw new ProtocolException(
                "unauthorized",
                "The unit Rank-up session is not valid.");
    }

    private UnitRankUpCommand ParseCommand(
        JsonObject body,
        ProtocolRequest request,
        PlayerRecord player)
    {
        RequireTopLevelShape(
            body,
            RequiredTopLevelKeys,
            AllowedTopLevelKeys,
            RankUpBodyErrorCode);
        RequireBodyIdentity(body, player, RankUpBodyErrorCode, RankUpIdentityErrorCode);

        var unitId = RequireInt(body, "unit_id", RankUpBodyErrorCode);
        var requestedRank = RequireInt(body, "rank", RankUpBodyErrorCode);
        return BuildCommand(
            request,
            player,
            unitId,
            requestedRank,
            UnitRankUpProgressionPolicy.BuildRequestFingerprint(unitId, requestedRank),
            RankUpBodyErrorCode);
    }

    private (UnitRankUpCommand Command, int ExchangeCount) ParseExchangeCommand(
        JsonObject body,
        ProtocolRequest request,
        PlayerRecord player)
    {
        RequireTopLevelShape(
            body,
            RequiredExchangeKeys,
            AllowedExchangeKeys,
            ExchangeBodyErrorCode);
        RequireBodyIdentity(body, player, ExchangeBodyErrorCode, ExchangeIdentityErrorCode);

        var unitId = RequireInt(body, "character_id", ExchangeBodyErrorCode);
        var requestedRank = RequireInt(body, "rank", ExchangeBodyErrorCode);
        var exchangeCount = RequireInt(body, "exchange_num", ExchangeBodyErrorCode);
        if (exchangeCount <= 0 ||
            exchangeCount > UnitRankUpProgressionPolicy.MaxExchangeCount)
        {
            throw new ProtocolException(
                ExchangeBodyErrorCode,
                "兑换数量必须是正整数且不超过单次上限。");
        }

        var command = BuildCommand(
            request,
            player,
            unitId,
            requestedRank,
            UnitRankUpProgressionPolicy.BuildExchangeRequestFingerprint(
                unitId,
                requestedRank,
                exchangeCount),
            ExchangeBodyErrorCode);
        return (command, exchangeCount);
    }

    private UnitRankUpCommand BuildCommand(
        ProtocolRequest request,
        PlayerRecord player,
        int unitId,
        int requestedRank,
        string requestFingerprint,
        string bodyErrorCode)
    {
        rankUpCatalog.TryGetUnit(unitId, out var catalogUnit);
        var currentUnit = player.Units.SingleOrDefault(unit => unit.UnitId == unitId);
        RequireAwakenableRequest(unitId, requestedRank, currentUnit, bodyErrorCode);
        UnitRankUpRule? rule = null;
        if (currentUnit is not null && requestedRank == currentUnit.UnitRank + 1)
        {
            rankUpCatalog.TryResolve(unitId, currentUnit.UnitRank, out rule);
        }

        var isLegacyOperation = request.OperationId is null;
        var command = new UnitRankUpCommand(
            player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            player.DeviceUuid,
            unitId,
            requestedRank,
            request.OperationId ?? UnitRankUpProgressionPolicy.BuildLegacyOperationId(),
            requestFingerprint,
            timeProvider.GetUtcNow(),
            isLegacyOperation,
            catalogUnit?.MaximumRank,
            rule);
        UnitRankUpProgressionPolicy.Validate(command);
        return command;
    }

    /// <summary>
    /// <see cref="UnitRankUpProgressionPolicy.Validate"/> guards the same bounds,
    /// but it throws <see cref="ArgumentException"/>, which the protocol pipeline
    /// does not recognise — the route answered HTTP 500 with an empty body instead
    /// of an error the awakening window can display. The out-of-range case is not
    /// hypothetical: the client asks for <c>current + 1</c>, so a unit already at
    /// the top rank sends 6 the moment the player taps 觉醒.
    /// </summary>
    private static void RequireAwakenableRequest(
        int unitId,
        int requestedRank,
        PlayerUnitRecord? currentUnit,
        string bodyErrorCode)
    {
        if (unitId <= 0)
        {
            throw new ProtocolException(bodyErrorCode, "角色编号无效。");
        }

        if (requestedRank is >= UnitRankUpProgressionPolicy.MinimumAwakenedRank
            and <= UnitRankUpProgressionPolicy.MaximumAwakenedRank)
        {
            return;
        }

        if (currentUnit is not null && requestedRank == currentUnit.UnitRank + 1)
        {
            throw new ProtocolException(
                "unit_rank_up_cap_reached",
                "该角色已达到最高觉醒星级。");
        }

        throw new ProtocolException(bodyErrorCode, "觉醒星级超出可用范围。");
    }

    private static void RequireBodyIdentity(
        JsonObject body,
        PlayerRecord player,
        string bodyErrorCode,
        string identityErrorCode)
    {
        var hasBodyUserId = body.ContainsKey("user_id");
        var hasBodyUuid = body.ContainsKey("uuid");
        if (hasBodyUserId != hasBodyUuid)
        {
            throw new ProtocolException(
                bodyErrorCode,
                "The request body identity must include both user_id and uuid when present.");
        }

        if (!hasBodyUserId)
        {
            return;
        }

        var bodyUserId = RequireLong(body, "user_id", bodyErrorCode);
        var bodyUuid = RequireString(body, "uuid", bodyErrorCode);
        if (bodyUserId != player.UserId ||
            !string.Equals(bodyUuid, player.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                identityErrorCode,
                "The request body identity must match the authorized player.");
        }
    }

    private JsonObject BuildResponse(
        UnitRankUpRule rule,
        IReadOnlyList<PlayerUnitSkillRecord> skills,
        PlayerUnitRecord beforeUnit,
        PlayerUnitRecord afterUnit,
        PlayerAssetBalances beforeAssets,
        PlayerAssetBalances afterAssets) =>
        new()
        {
            ["before_user_unit"] = PlayerProtocolProjection.BuildUserUnit(
                beforeUnit,
                questOptions.EnableStarterSkillCompatibilityProjection,
                skills),
            ["user_unit"] = PlayerProtocolProjection.BuildUserUnit(
                afterUnit,
                questOptions.EnableStarterSkillCompatibilityProjection,
                skills),
            ["before_user_items"] = BuildRankItems(rule, beforeAssets),
            ["user_items"] = BuildRankItems(rule, afterAssets)
        };

    private static JsonArray BuildRankItems(
        UnitRankUpRule rule,
        PlayerAssetBalances assets) =>
        new(
            new[] { rule.SegmentItemId, rule.CommonMaterialItemId }
                .Distinct()
                .Order()
                .Select(
                    itemId => (JsonNode)new JsonObject
                    {
                        ["item_id"] = itemId.ToString(CultureInfo.InvariantCulture),
                        ["item_num"] = assets.Items
                            .Where(item => item.ItemId == itemId)
                            .Sum(item => item.Amount)
                            .ToString(CultureInfo.InvariantCulture)
                    })
                .ToArray());

    /// <summary>
    /// Projects the awakening as "exchange, then awaken".
    ///
    /// The exchange itself moves nothing: <see
    /// cref="UnitRankUpProgressionPolicy.TryAllocateMaterials"/> already spends
    /// generic material for whatever the exclusive shards do not cover, so
    /// converting N generic into N exclusive and then spending them leaves exactly
    /// the same balances — and has exactly the same precondition — as awakening
    /// straight away. Running it as a real transfer would add a second write path
    /// and a pair of ledger rows that net to zero, which would double-count the
    /// same material in any audit of the journal. So the transfer lives here, in
    /// the response, and the store performs one ordinary awakening.
    ///
    /// The exchanged amount is clamped to what the awakening actually needs: the
    /// client sends the number the player picked in the window, but honouring a
    /// larger one would mint exclusive shards that survive the awakening.
    /// </summary>
    private JsonObject BuildExchangeResponse(
        int requestedExchangeCount,
        UnitRankUpRule rule,
        IReadOnlyList<PlayerUnitSkillRecord> skills,
        PlayerUnitRecord beforeUnit,
        PlayerUnitRecord afterUnit,
        PlayerAssetBalances beforeAssets,
        PlayerAssetBalances afterAssets)
    {
        var segmentBefore = CountItem(beforeAssets, rule.SegmentItemId);
        var commonBefore = CountItem(beforeAssets, rule.CommonMaterialItemId);
        var shortfall = Math.Max(0L, rule.TotalMaterialCost - segmentBefore);
        var exchanged = Math.Min(Math.Min((long)requestedExchangeCount, shortfall), commonBefore);

        return new JsonObject
        {
            ["exchanged_from"] = new JsonObject
            {
                ["before_user_items"] = BuildItemAmounts(
                    [(rule.CommonMaterialItemId, commonBefore)]),
                ["user_items"] = BuildItemAmounts(
                    [(rule.CommonMaterialItemId, commonBefore - exchanged)])
            },
            ["exchanged_to"] = new JsonObject
            {
                ["before_user_items"] = BuildItemAmounts(
                    [(rule.SegmentItemId, segmentBefore)]),
                ["user_items"] = BuildItemAmounts(
                    [(rule.SegmentItemId, segmentBefore + exchanged)])
            },
            ["rank_up"] = new JsonObject
            {
                ["before_user_unit"] = PlayerProtocolProjection.BuildUserUnit(
                    beforeUnit,
                    questOptions.EnableStarterSkillCompatibilityProjection,
                    skills),
                ["user_unit"] = PlayerProtocolProjection.BuildUserUnit(
                    afterUnit,
                    questOptions.EnableStarterSkillCompatibilityProjection,
                    skills),

                // The awakening starts from the post-exchange balances, not the
                // ones the request arrived with, so the client's two blocks line
                // up end to end.
                ["before_user_items"] = BuildItemAmounts(
                [
                    (rule.SegmentItemId, segmentBefore + exchanged),
                    (rule.CommonMaterialItemId, commonBefore - exchanged)
                ]),
                ["user_items"] = BuildRankItems(rule, afterAssets)
            }
        };
    }

    private static long CountItem(PlayerAssetBalances assets, int itemId) =>
        assets.Items
            .Where(item => item.ItemId == itemId)
            .Sum(item => item.Amount);

    private static JsonArray BuildItemAmounts(
        IReadOnlyList<(int ItemId, long Amount)> items) =>
        new(
            items
                .DistinctBy(item => item.ItemId)
                .OrderBy(item => item.ItemId)
                .Select(
                    item => (JsonNode)new JsonObject
                    {
                        ["item_id"] = item.ItemId.ToString(CultureInfo.InvariantCulture),
                        ["item_num"] = item.Amount.ToString(CultureInfo.InvariantCulture)
                    })
                .ToArray());

    private static JsonObject ParseStoredResponse(string? storedResponseJson) =>
        JsonNode.Parse(storedResponseJson ?? string.Empty) as JsonObject
        ?? throw new InvalidOperationException(
            "A completed unit Rank-up transaction has no stored response object.");

    private static void RequireTopLevelShape(
        JsonObject body,
        IReadOnlySet<string> requiredKeys,
        IReadOnlySet<string> allowedKeys,
        string errorCode)
    {
        if (body.Any(property => !allowedKeys.Contains(property.Key)) ||
            requiredKeys.Any(key => !body.ContainsKey(key)))
        {
            throw new ProtocolException(
                errorCode,
                "The unit Rank-up request has an unsupported shape.");
        }
    }

    private static int RequireInt(JsonObject objectNode, string propertyName, string errorCode)
    {
        if (objectNode[propertyName] is JsonValue value)
        {
            if (value.TryGetValue<int>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<string>(out var text) &&
                int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
            {
                return integer;
            }
        }

        throw new ProtocolException(errorCode, $"Invalid integer {propertyName}.");
    }

    private static long RequireLong(JsonObject objectNode, string propertyName, string errorCode)
    {
        if (objectNode[propertyName] is JsonValue value)
        {
            if (value.TryGetValue<long>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<string>(out var text) &&
                long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out integer))
            {
                return integer;
            }
        }

        throw new ProtocolException(errorCode, $"Invalid integer {propertyName}.");
    }

    private static string RequireString(JsonObject objectNode, string propertyName, string errorCode)
    {
        if (objectNode[propertyName] is JsonValue value &&
            value.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        throw new ProtocolException(errorCode, $"Missing string {propertyName}.");
    }
}
