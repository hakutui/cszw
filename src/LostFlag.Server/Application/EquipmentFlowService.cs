using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed partial class EquipmentFlowService(
    IPlayerEquipmentLockStore equipmentStore,
    IPlayerEquipmentSaleStore saleStore,
    IPlayerEquipmentEnhancementStore enhancementStore,
    IPlayerEquipmentExtensionStore extensionStore,
    EquipmentCatalogService catalog,
    EquipmentProgressionCatalog equipmentProgression,
    EquipmentProtocolProjection equipmentProjection,
    TimeProvider timeProvider,
    IPlayerStaminaReader? staminaReader = null,
    IOptions<LostFlagOptions>? lostFlagOptions = null,
    CompatibilityClock? compatibilityClock = null)
{
    // Domain keys only. WebApiHelper injects user_id and uuid into every body, so
    // ProtocolBodyGuard excludes both from the shape check; user_id is still read
    // back below as an identity receipt, which keeps it effectively required.
    private static readonly HashSet<string> LockRequestKeys =
        ["auth_id", "is_lock"];
    private static readonly HashSet<string> SaleRequestKeys =
        ["auth_ids", "growth_equipment_info"];
    private static readonly HashSet<string> EnhancementRequestKeys =
        ["base_auth_id", "material_auth_ids", "growth_equipment_info"];
    private static readonly HashSet<string> ExtensionRequestKeys =
    [
        "base_auth_id",
        "material_auth_ids",
        "extended_count",
        "growth_equipment_info"
    ];

    public async Task<FlowResponse> EnhanceAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = request.Player is not null &&
                     !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player
            : throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != EnhancementRequestKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, EnhancementRequestKeys.Contains))
        {
            throw InvalidEnhancementRequest();
        }

        var userId = RequireEnhancementInt(request.Body, "user_id");
        if (userId != player.UserId)
        {
            throw new ProtocolException("equipment_user_mismatch", "不能处理其他玩家的装备。");
        }

        var baseAuthId = RequireEnhancementInt(request.Body, "base_auth_id");
        var materialAuthIds = RequireEnhancementIntArray(
            request.Body,
            "material_auth_ids")
            .Order()
            .ToArray();
        var growthMaterials = ReadGrowthMaterialPairs(
                request.Body,
                "growth_equipment_info",
                InvalidEnhancementRequest)
            .Select(item => new PlayerEquipmentEnhancementGrowthRequest(
                item.EquipmentId,
                item.Num))
            .OrderBy(item => item.EquipmentId)
            .ToArray();
        var totalMaterialCount = materialAuthIds.Length +
            growthMaterials.Sum(item => (long)item.Num);
        if (materialAuthIds.Length > PlayerEquipmentEnhancementPolicy.MaximumMaterialCount ||
            materialAuthIds.Contains(baseAuthId) ||
            materialAuthIds.Distinct().Count() != materialAuthIds.Length ||
            growthMaterials.Length >
                PlayerEquipmentEnhancementPolicy.MaximumGrowthMaterialKinds ||
            totalMaterialCount < PlayerEquipmentEnhancementPolicy.MinimumMaterialCount)
        {
            throw InvalidEnhancementRequest();
        }

        var result = await enhancementStore.EnhanceAsync(
            new PlayerEquipmentEnhancementCommand(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                player.DeviceUuid,
                baseAuthId,
                materialAuthIds,
                PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
                    baseAuthId,
                    materialAuthIds,
                    growthMaterials),
                timeProvider.GetUtcNow(),
                ResolveEnhancementMaster,
                (target, master, offeredExp) => equipmentProgression.Resolve(
                    target.EquipmentId,
                    master.Rarity,
                    target.Level,
                    target.Exp,
                    target.ExtendedCount,
                    offeredExp),
                settlement => BuildEnhancementResponse(settlement).ToJsonString(),
                request.OperationId)
            {
                GrowthMaterials = growthMaterials
            },
            cancellationToken);
        return result.Status switch
        {
            PlayerEquipmentEnhancementStatus.Completed or
            PlayerEquipmentEnhancementStatus.Replayed =>
                new FlowResponse(ParseEnhancementResponse(result.ResponseJson), player),
            PlayerEquipmentEnhancementStatus.Unauthorized =>
                throw new ProtocolException("unauthorized", "登录会话已失效，请重新登录。"),
            PlayerEquipmentEnhancementStatus.NotOwned or
            PlayerEquipmentEnhancementStatus.StoredFailure or
            PlayerEquipmentEnhancementStatus.InWarehouse or
            PlayerEquipmentEnhancementStatus.MaterialLocked or
            PlayerEquipmentEnhancementStatus.MaterialEquipped or
            PlayerEquipmentEnhancementStatus.UnsupportedTargetState or
            PlayerEquipmentEnhancementStatus.TargetAtLevelCap or
            PlayerEquipmentEnhancementStatus.UnsupportedMaterialState or
            PlayerEquipmentEnhancementStatus.UnsupportedEquipment or
            PlayerEquipmentEnhancementStatus.UnsupportedGrowthEquipment or
            PlayerEquipmentEnhancementStatus.InsufficientGrowthEquipment or
            PlayerEquipmentEnhancementStatus.Conflict or
            PlayerEquipmentEnhancementStatus.OperationInProgress =>
                throw EnhancementFailure(result),
            _ => throw new InvalidOperationException("Unknown equipment enhancement result.")
        };
    }

    public async Task<FlowResponse> ExtendAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = request.Player is not null &&
                     !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player
            : throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != ExtensionRequestKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, ExtensionRequestKeys.Contains))
        {
            throw InvalidExtensionRequest();
        }

        var userId = RequireExtensionLong(request.Body, "user_id");
        if (userId != player.UserId)
        {
            throw new ProtocolException("equipment_user_mismatch", "不能处理其他玩家的装备。");
        }

        var baseAuthId = RequireExtensionInt(request.Body, "base_auth_id");
        var materialAuthIds = RequireExtensionIntArray(
                request.Body,
                "material_auth_ids")
            .Order()
            .ToArray();
        var targetExtendedCount = RequireExtensionInt(request.Body, "extended_count");
        var growthMaterials = RequireExtensionGrowthMaterials(
                request.Body,
                "growth_equipment_info")
            .OrderBy(item => item.EquipmentId)
            .ToArray();
        if (materialAuthIds.Length > PlayerEquipmentExtensionPolicy.MaximumMaterialCount ||
            materialAuthIds.Contains(baseAuthId) ||
            materialAuthIds.Distinct().Count() != materialAuthIds.Length ||
            growthMaterials.Length >
                PlayerEquipmentExtensionPolicy.MaximumGrowthMaterialKinds ||
            materialAuthIds.Length + growthMaterials.Sum(item => item.Num) is
                < 1 or > PlayerEquipmentExtensionPolicy.MaximumMaterialCount)
        {
            throw InvalidExtensionRequest();
        }

        var result = await extensionStore.ExtendAsync(
            new PlayerEquipmentExtensionCommand(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                player.DeviceUuid,
                baseAuthId,
                materialAuthIds,
                targetExtendedCount,
                growthMaterials,
                PlayerEquipmentExtensionPolicy.BuildRequestFingerprint(
                    baseAuthId,
                    materialAuthIds,
                    targetExtendedCount,
                    growthMaterials),
                timeProvider.GetUtcNow(),
                ResolveExtensionMaster,
                (target, master, requestedCount, normalCount, growthCount) =>
                    equipmentProgression.ResolveExtension(
                        target.EquipmentId,
                        master.Rarity,
                        target.Level,
                        target.Exp,
                        target.ExtendedCount,
                        requestedCount,
                        normalCount,
                        growthCount),
                settlement => BuildExtensionResponse(settlement).ToJsonString(),
                request.OperationId),
            cancellationToken);
        return result.Status switch
        {
            PlayerEquipmentExtensionStatus.Completed or
            PlayerEquipmentExtensionStatus.Replayed =>
                new FlowResponse(ParseExtensionResponse(result.ResponseJson), player),
            PlayerEquipmentExtensionStatus.Unauthorized =>
                throw new ProtocolException("unauthorized", "登录会话已失效，请重新登录。"),
            PlayerEquipmentExtensionStatus.NotOwned or
            PlayerEquipmentExtensionStatus.StoredFailure or
            PlayerEquipmentExtensionStatus.InWarehouse or
            PlayerEquipmentExtensionStatus.MaterialLocked or
            PlayerEquipmentExtensionStatus.MaterialEquipped or
            PlayerEquipmentExtensionStatus.UnsupportedTargetState or
            PlayerEquipmentExtensionStatus.TargetAtExtendCap or
            PlayerEquipmentExtensionStatus.InvalidTargetExtendedCount or
            PlayerEquipmentExtensionStatus.UnsupportedMaterialState or
            PlayerEquipmentExtensionStatus.UnsupportedEquipment or
            PlayerEquipmentExtensionStatus.WrongNormalMaterial or
            PlayerEquipmentExtensionStatus.GrowthMaterialMismatch or
            PlayerEquipmentExtensionStatus.GrowthMaterialInsufficient or
            PlayerEquipmentExtensionStatus.MaterialCountMismatch or
            PlayerEquipmentExtensionStatus.GrowthMaterialRequired or
            PlayerEquipmentExtensionStatus.Conflict or
            PlayerEquipmentExtensionStatus.OperationInProgress =>
                throw ExtensionFailure(result),
            _ => throw new InvalidOperationException("Unknown equipment extension result.")
        };
    }

    public async Task<FlowResponse> SetLockAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = request.Player is not null &&
                     !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player
            : throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != LockRequestKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, LockRequestKeys.Contains))
        {
            throw InvalidRequest();
        }

        var userId = RequireLong(request.Body, "user_id");
        if (userId != player.UserId)
        {
            throw new ProtocolException("equipment_user_mismatch", "不能修改其他玩家的装备。");
        }

        var authId = RequireInt(request.Body, "auth_id");
        if (authId <= 0 || !TryGetBoolean(request.Body["is_lock"], out var isLocked))
        {
            throw InvalidRequest();
        }

        var result = await equipmentStore.SetLockAsync(
            new PlayerEquipmentLockCommand(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                player.DeviceUuid,
                authId,
                isLocked,
                BuildFingerprint(authId, isLocked),
                timeProvider.GetUtcNow(),
                equipment => BuildResponse(equipment).ToJsonString(),
                request.OperationId),
            cancellationToken);
        return result.Status switch
        {
            PlayerEquipmentLockStatus.Completed or PlayerEquipmentLockStatus.Replayed =>
                new FlowResponse(ParseResponse(result.ResponseJson), player),
            PlayerEquipmentLockStatus.Unauthorized =>
                throw new ProtocolException("unauthorized", "登录会话已失效，请重新登录。"),
            PlayerEquipmentLockStatus.NotOwned =>
                throw new ProtocolException(
                    PlayerEquipmentLockPolicy.NotOwnedErrorCode,
                    PlayerEquipmentLockPolicy.NotOwnedErrorMessage),
            PlayerEquipmentLockStatus.InWarehouse =>
                throw new ProtocolException(
                    PlayerEquipmentLockPolicy.InWarehouseErrorCode,
                    PlayerEquipmentLockPolicy.InWarehouseErrorMessage),
            PlayerEquipmentLockStatus.Conflict =>
                throw new ProtocolException(
                    "equipment_lock_request_conflict",
                    "装备锁定请求与已保存的操作不一致。"),
            PlayerEquipmentLockStatus.OperationInProgress =>
                throw new ProtocolException(
                    "equipment_lock_operation_in_progress",
                    "装备锁定请求正在处理中，请稍后重试。"),
            _ => throw new InvalidOperationException("Unknown equipment lock result.")
        };
    }

    public async Task<FlowResponse> SellAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = request.Player is not null &&
                     !string.IsNullOrWhiteSpace(request.Header.SessionId)
            ? request.Player
            : throw new ProtocolException("unauthorized", "需要有效的登录会话。");
        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != SaleRequestKeys.Count ||
            ProtocolBodyGuard.HasUnexpectedKey(request.Body, SaleRequestKeys.Contains))
        {
            throw InvalidSaleRequest();
        }

        var userId = RequireLong(request.Body, "user_id");
        if (userId != player.UserId)
        {
            throw new ProtocolException("equipment_user_mismatch", "不能处理其他玩家的装备。");
        }

        var authIds = RequireIntArray(request.Body, "auth_ids")
            .Order()
            .ToArray();
        // 出售界面允许「只勾普通装备」「只勾成长素材」「两者混选」三种提交：勾素材
        // 时 auth_ids 就是空数组，数量放在 growth_equipment_info 里。唯一不允许的是
        // 两边都空。
        var growthEquipments = ReadGrowthMaterialPairs(
                request.Body,
                "growth_equipment_info",
                InvalidSaleRequest)
            .Select(item => new PlayerGrowthEquipmentSaleRequest(item.EquipmentId, item.Num))
            .OrderBy(item => item.EquipmentId)
            .ToArray();
        if (authIds.Length > PlayerEquipmentSalePolicy.MaximumSelection ||
            growthEquipments.Length > PlayerEquipmentSalePolicy.MaximumSelection ||
            authIds.Length + growthEquipments.Length == 0 ||
            authIds.Distinct().Count() != authIds.Length)
        {
            throw InvalidSaleRequest();
        }

        var stamina = staminaReader is null ? null : await staminaReader.GetStaminaAsync(player.UserId, cancellationToken);
        var result = await saleStore.SellAsync(
            new PlayerEquipmentSaleCommand(
                player.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                player.DeviceUuid,
                authIds,
                PlayerEquipmentSalePolicy.BuildRequestFingerprint(authIds, growthEquipments),
                timeProvider.GetUtcNow(),
                ResolveSalePrice,
                settlement => BuildSaleResponse(settlement, player, stamina).ToJsonString(),
                request.OperationId)
            {
                GrowthEquipments = growthEquipments
            },
            cancellationToken);
        return result.Status switch
        {
            PlayerEquipmentSaleStatus.Completed or PlayerEquipmentSaleStatus.Replayed =>
                new FlowResponse(ParseSaleResponse(result.ResponseJson, result.Status == PlayerEquipmentSaleStatus.Replayed), player),
            PlayerEquipmentSaleStatus.Unauthorized =>
                throw new ProtocolException("unauthorized", "登录会话已失效，请重新登录。"),
            PlayerEquipmentSaleStatus.NotOwned or
            PlayerEquipmentSaleStatus.InWarehouse or
            PlayerEquipmentSaleStatus.Locked or
            PlayerEquipmentSaleStatus.Equipped or
            PlayerEquipmentSaleStatus.UnsupportedState or
            PlayerEquipmentSaleStatus.UnsupportedEquipment or
            PlayerEquipmentSaleStatus.UnsupportedGrowthEquipment or
            PlayerEquipmentSaleStatus.InsufficientGrowthEquipment or
            PlayerEquipmentSaleStatus.Conflict or
            PlayerEquipmentSaleStatus.OperationInProgress =>
                throw SaleFailure(result.Status),
            _ => throw new InvalidOperationException("Unknown equipment sale result.")
        };
    }

    private JsonObject BuildResponse(PlayerEquipmentRecord equipment) =>
        new() { ["user_equipment"] = equipmentProjection.Build(equipment) };

    private PlayerEquipmentSalePrice? ResolveSalePrice(int equipmentId)
    {
        var item = catalog.FindEconomyItem(equipmentId);
        return item is null
            ? null
            : new PlayerEquipmentSalePrice(
                item.Id,
                item.EquipmentType,
                item.SaleOrdinaryCoin,
                item.Rarity);
    }

    private PlayerEquipmentEnhancementMasterItem? ResolveEnhancementMaster(int equipmentId)
    {
        var item = catalog.FindEconomyItem(equipmentId);
        return item is null
            ? null
            : new PlayerEquipmentEnhancementMasterItem(
                item.Id,
                item.EquipmentType,
                item.Rarity,
                item.ExpAsMaterial);
    }

    private PlayerEquipmentExtensionMasterItem? ResolveExtensionMaster(int equipmentId)
    {
        var item = catalog.FindEconomyItem(equipmentId);
        return item is null
            ? null
            : new PlayerEquipmentExtensionMasterItem(
                item.Id,
                item.EquipmentType,
                item.Rarity);
    }

    private JsonObject BuildEnhancementResponse(
        PlayerEquipmentEnhancementSettlement settlement) =>
        new()
        {
            ["user_equipments"] = equipmentProjection.BuildDelta(
                settlement.AfterTarget,
                settlement.Materials.Select(material => material.Equipment)),
            ["user_ornaments"] = new JsonArray(),
            ["user_growth_equipments"] = settlement.GrowthMaterials.Count == 0
                ? new JsonArray()
                : PlayerGrowthEquipmentProtocolProjection.Build(
                    settlement.RemainingGrowthEquipments)
        };

    private JsonObject BuildExtensionResponse(
        PlayerEquipmentExtensionSettlement settlement) =>
        new()
        {
            ["user_equipments"] = equipmentProjection.BuildDelta(
                settlement.AfterTarget,
                settlement.Materials.Select(material => material.Equipment)),
            ["user_ornaments"] = new JsonArray(),
            ["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(
                settlement.RemainingGrowthEquipments)
        };

    private JsonObject BuildSaleResponse(PlayerEquipmentSaleSettlement settlement, PlayerRecord player, BattleStaminaState? stamina)
    {
        var actualCoin = settlement.AfterAssets.OrdinaryCoin - settlement.BeforeAssets.OrdinaryCoin;
        var actualDust = settlement.AfterAssets.Dust - settlement.BeforeAssets.Dust;
        var response = new JsonObject
        {
            ["sales"] = new JsonArray
            {
                new JsonObject
                {
                    ["any_type"] = PlayerEquipmentSalePolicy.OrdinaryCoinAssortmentType
                        .ToString(CultureInfo.InvariantCulture),
                    ["any_id"] = PlayerEquipmentSalePolicy.OrdinaryCoinAssetId
                        .ToString(CultureInfo.InvariantCulture),
                    ["any_num"] = actualCoin.ToString(CultureInfo.InvariantCulture),
                    ["added_num"] = "0",
                    ["posted_num"] = "0",
                    ["discarded_num"] = (settlement.TotalOrdinaryCoin - actualCoin).ToString(CultureInfo.InvariantCulture)
                }
            },
            ["user_equipments"] = equipmentProjection.BuildDelta(
                Array.Empty<PlayerEquipmentRecord>(),
                settlement.SoldEquipments),
            ["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(
                settlement.RemainingGrowthEquipments),
            ["user_ornaments"] = new JsonArray()
        };
        if (settlement.MikujiPoint > 0)
            response["sales"]!.AsArray().Add(new JsonObject
            {
                ["any_type"] = PlayerAssetPolicy.DustAssortmentType.ToString(CultureInfo.InvariantCulture),
                ["any_id"] = "0", ["any_num"] = actualDust.ToString(CultureInfo.InvariantCulture),
                ["added_num"] = "0", ["posted_num"] = "0",
                ["discarded_num"] = (settlement.MikujiPoint - actualDust).ToString(CultureInfo.InvariantCulture)
            });
        if (stamina is not null && settlement.MikujiPoint > 0)
            response["user_status"] = PlayerProtocolProjection.BuildUserStatus(player,
                compatibilityClock?.Now ?? lostFlagOptions?.Value.CompatibilityServerTime ?? timeProvider.GetUtcNow(),
                stamina: stamina, assets: settlement.AfterAssets,
                playerRank: lostFlagOptions?.Value.CompatibilityPlayerRank);
        return response;
    }

    private static JsonObject ParseResponse(string? responseJson) =>
        JsonNode.Parse(responseJson
            ?? throw new InvalidOperationException("Equipment lock lost its response snapshot."))
        ?.AsObject()
        ?? throw new InvalidOperationException("Equipment lock stored an invalid response snapshot.");

    private static JsonObject ParseSaleResponse(string? responseJson, bool replayed)
    {
        var response = JsonNode.Parse(responseJson
            ?? throw new InvalidOperationException("Equipment sale lost its response snapshot."))
        ?.AsObject()
        ?? throw new InvalidOperationException("Equipment sale stored an invalid response snapshot.");
        if (replayed) response.Remove("user_status");
        return response;
    }

    private static JsonObject ParseEnhancementResponse(string? responseJson) =>
        JsonNode.Parse(responseJson
            ?? throw new InvalidOperationException(
                "Equipment enhancement lost its response snapshot."))
        ?.AsObject()
        ?? throw new InvalidOperationException(
            "Equipment enhancement stored an invalid response snapshot.");

    private static JsonObject ParseExtensionResponse(string? responseJson) =>
        JsonNode.Parse(responseJson
            ?? throw new InvalidOperationException(
                "Equipment extension lost its response snapshot."))
        ?.AsObject()
        ?? throw new InvalidOperationException(
            "Equipment extension stored an invalid response snapshot.");

    private static string BuildFingerprint(int authId, bool isLocked) =>
        $"{PlayerEquipmentLockPolicy.LocalRuleRevision}:auth:{authId}:locked:{(isLocked ? 1 : 0)}";

    private static int RequireInt(JsonObject body, string propertyName)
    {
        var value = RequireLong(body, propertyName);
        if (value is < int.MinValue or > int.MaxValue)
        {
            throw InvalidRequest();
        }

        return (int)value;
    }

    private static IReadOnlyList<int> RequireIntArray(JsonObject body, string propertyName)
    {
        var array = RequireArray(body, propertyName);
        var result = new List<int>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonValue value ||
                !value.TryGetValue<long>(out var integer) ||
                integer is <= 0 or > int.MaxValue)
            {
                throw InvalidSaleRequest();
            }

            result.Add((int)integer);
        }

        return result;
    }

    private static int RequireEnhancementInt(JsonObject body, string propertyName)
    {
        if (body[propertyName] is JsonValue value &&
            ((value.TryGetValue<long>(out var integer) &&
              integer is > 0 and <= int.MaxValue) ||
             (value.TryGetValue<string>(out var text) &&
              long.TryParse(
                  text,
                  NumberStyles.None,
                  CultureInfo.InvariantCulture,
                  out integer) &&
              integer is > 0 and <= int.MaxValue)))
        {
            return (int)integer;
        }

        throw InvalidEnhancementRequest();
    }

    private static IReadOnlyList<int> RequireEnhancementIntArray(
        JsonObject body,
        string propertyName)
    {
        var array = body[propertyName] as JsonArray ?? throw InvalidEnhancementRequest();
        var result = new List<int>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonValue value ||
                !value.TryGetValue<long>(out var integer) ||
                integer is <= 0 or > int.MaxValue)
            {
                throw InvalidEnhancementRequest();
            }

            result.Add((int)integer);
        }

        return result;
    }

    private static long RequireExtensionLong(JsonObject body, string propertyName)
    {
        if (body[propertyName] is JsonValue value &&
            ((value.TryGetValue<long>(out var integer) && integer > 0) ||
             (value.TryGetValue<string>(out var text) &&
              long.TryParse(
                  text,
                  NumberStyles.None,
                  CultureInfo.InvariantCulture,
                  out integer) &&
              integer > 0)))
        {
            return integer;
        }

        throw InvalidExtensionRequest();
    }

    private static int RequireExtensionInt(JsonObject body, string propertyName)
    {
        var value = RequireExtensionLong(body, propertyName);
        if (value > int.MaxValue)
        {
            throw InvalidExtensionRequest();
        }

        return (int)value;
    }

    private static IReadOnlyList<int> RequireExtensionIntArray(
        JsonObject body,
        string propertyName)
    {
        var array = body[propertyName] as JsonArray ?? throw InvalidExtensionRequest();
        var result = new List<int>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonValue value ||
                !TryReadPositiveInt(value, out var integer))
            {
                throw InvalidExtensionRequest();
            }

            result.Add(integer);
        }

        return result;
    }

    private static IReadOnlyList<PlayerEquipmentExtensionGrowthRequest>
        RequireExtensionGrowthMaterials(JsonObject body, string propertyName) =>
        ReadGrowthMaterialPairs(body, propertyName, InvalidExtensionRequest)
            .Select(item => new PlayerEquipmentExtensionGrowthRequest(
                item.EquipmentId,
                item.Num))
            .ToArray();

    // growth_equipment_info 在突破和出售两条路上是同一种形状，只是格式不合法时要
    // 报各自的错误码，所以解析共用、异常工厂由调用方传入。
    private static IReadOnlyList<(int EquipmentId, int Num)> ReadGrowthMaterialPairs(
        JsonObject body,
        string propertyName,
        Func<ProtocolException> onInvalid)
    {
        var array = body[propertyName] as JsonArray ?? throw onInvalid();
        var result = new List<(int EquipmentId, int Num)>(array.Count);
        foreach (var item in array)
        {
            if (item is not JsonObject growth ||
                growth.Count != 2 ||
                growth.Any(property => property.Key is not ("equipment_id" or "num")) ||
                growth["equipment_id"] is not JsonValue equipmentIdValue ||
                growth["num"] is not JsonValue numValue ||
                !TryReadPositiveInt(equipmentIdValue, out var equipmentId) ||
                !TryReadPositiveInt(numValue, out var num))
            {
                throw onInvalid();
            }

            result.Add((equipmentId, num));
        }

        if (result.Select(item => item.EquipmentId).Distinct().Count() != result.Count)
        {
            throw onInvalid();
        }

        return result;
    }

    private static bool TryReadPositiveInt(JsonValue value, out int result)
    {
        if ((value.TryGetValue<long>(out var integer) ||
             value.TryGetValue<string>(out var text) &&
             long.TryParse(
                 text,
                 NumberStyles.None,
                 CultureInfo.InvariantCulture,
                 out integer)) &&
            integer is > 0 and <= int.MaxValue)
        {
            result = (int)integer;
            return true;
        }

        result = default;
        return false;
    }

    private static JsonArray RequireArray(JsonObject body, string propertyName) =>
        body[propertyName] as JsonArray ?? throw InvalidSaleRequest();

    private static long RequireLong(JsonObject body, string propertyName)
    {
        if (body[propertyName] is JsonValue value)
        {
            if (value.TryGetValue<long>(out var integer))
            {
                return integer;
            }

            if (value.TryGetValue<string>(out var text) &&
                long.TryParse(
                    text,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out integer))
            {
                return integer;
            }
        }

        throw InvalidRequest();
    }

    private static bool TryGetBoolean(JsonNode? node, out bool result)
    {
        if (node is JsonValue value && value.TryGetValue<bool>(out result))
        {
            return true;
        }

        // WebApiHelper.EquipmentLock serializes the native flag as integer 0/1.
        if (node is JsonValue numeric && numeric.TryGetValue<int>(out var flag) &&
            flag is 0 or 1)
        {
            result = flag == 1;
            return true;
        }

        result = false;
        return false;
    }

    private static ProtocolException InvalidRequest() =>
        new("invalid_equipment_lock", "装备锁定请求格式不正确。");

    private static ProtocolException InvalidSaleRequest() =>
        new("invalid_equipment_sale", "装备出售请求格式不正确。");

    private static ProtocolException InvalidEnhancementRequest() =>
        new("invalid_equipment_enhance", "装备强化请求格式不正确。");

    private static ProtocolException InvalidExtensionRequest() =>
        new("invalid_equipment_extend", "装备突破请求格式不正确。");

    private static ProtocolException SaleFailure(PlayerEquipmentSaleStatus status)
    {
        var failure = PlayerEquipmentSalePolicy.GetFailure(status);
        return new ProtocolException(failure.Code, failure.Message);
    }

    internal static ProtocolException EnhancementFailure(
        PlayerEquipmentEnhancementResult result)
    {
        string expectedCode;
        string? fallbackMessage;
        if (result.Status == PlayerEquipmentEnhancementStatus.StoredFailure)
        {
            expectedCode = result.ErrorCode ?? throw new InvalidOperationException(
                "The stored equipment enhancement failure has no error code.");
            fallbackMessage = null;
        }
        else
        {
            var failure = PlayerEquipmentEnhancementPolicy.GetFailure(result.Status);
            expectedCode = failure.Code;
            fallbackMessage = failure.Message;
        }

        if (result.ResponseJson is null)
        {
            return fallbackMessage is not null
                ? new ProtocolException(expectedCode, fallbackMessage)
                : throw new InvalidOperationException(
                    "The stored equipment enhancement failure has no response snapshot.");
        }

        JsonObject? snapshot;
        try
        {
            snapshot = JsonNode.Parse(result.ResponseJson) as JsonObject;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "The equipment enhancement failure snapshot is invalid.",
                exception);
        }

        if (snapshot is null ||
            snapshot["code"] is not JsonValue codeValue ||
            !codeValue.TryGetValue<string>(out var code) ||
            snapshot["mes"] is not JsonValue messageValue ||
            !messageValue.TryGetValue<string>(out var message) ||
            !string.Equals(code, expectedCode, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(message))
        {
            throw new InvalidOperationException(
                "The equipment enhancement failure snapshot is inconsistent.");
        }

        return new ProtocolException(code, message);
    }

    internal static ProtocolException ExtensionFailure(
        PlayerEquipmentExtensionResult result)
    {
        string expectedCode;
        string? fallbackMessage;
        if (result.Status == PlayerEquipmentExtensionStatus.StoredFailure)
        {
            expectedCode = result.ErrorCode ?? throw new InvalidOperationException(
                "The stored equipment extension failure has no error code.");
            fallbackMessage = null;
        }
        else
        {
            var failure = PlayerEquipmentExtensionPolicy.GetFailure(result.Status);
            expectedCode = failure.Code;
            fallbackMessage = failure.Message;
        }

        if (result.ResponseJson is null)
        {
            return fallbackMessage is not null
                ? new ProtocolException(expectedCode, fallbackMessage)
                : throw new InvalidOperationException(
                    "The stored equipment extension failure has no response snapshot.");
        }

        JsonObject? snapshot;
        try
        {
            snapshot = JsonNode.Parse(result.ResponseJson) as JsonObject;
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "The equipment extension failure snapshot is invalid.",
                exception);
        }

        if (snapshot is null ||
            snapshot["code"] is not JsonValue codeValue ||
            !codeValue.TryGetValue<string>(out var code) ||
            snapshot["mes"] is not JsonValue messageValue ||
            !messageValue.TryGetValue<string>(out var message) ||
            !string.Equals(code, expectedCode, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(message))
        {
            throw new InvalidOperationException(
                "The equipment extension failure snapshot is inconsistent.");
        }

        return new ProtocolException(code, message);
    }
}
