using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Storage;

public sealed record PlayerEquipmentRecord(
    int AuthId,
    int EquipmentId,
    int Status,
    int Level,
    int Exp,
    int ExtendedCount,
    DateTimeOffset GotAtUtc,
    int? WarehouseId = null);

public sealed record PlayerEquipmentLockCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int AuthId,
    bool IsLocked,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    Func<PlayerEquipmentRecord, string> ResponseFactory,
    string? OperationId);

public enum PlayerEquipmentLockStatus
{
    Completed,
    Replayed,
    Unauthorized,
    NotOwned,
    InWarehouse,
    Conflict,
    OperationInProgress
}

public sealed record PlayerEquipmentLockResult(
    PlayerEquipmentLockStatus Status,
    PlayerEquipmentRecord? Equipment,
    string? ResponseJson);

public interface IPlayerEquipmentReader
{
    Task<IReadOnlyList<PlayerEquipmentRecord>> GetEquipmentsAsync(
        long userId,
        CancellationToken cancellationToken);
}

public interface IPlayerEquipmentLockStore : IPlayerEquipmentReader
{
    Task<PlayerEquipmentLockResult> SetLockAsync(
        PlayerEquipmentLockCommand command,
        CancellationToken cancellationToken);
}

public sealed record PlayerEquipmentSalePrice(
    int EquipmentId,
    int EquipmentType,
    int SaleOrdinaryCoin,
    int Rarity = 0);

// 客户端出售界面把「普通装备实例」和「成长素材」放在同一次提交里：前者按实例
// ID 走 auth_ids，后者没有实例、按数量走 growth_equipment_info。两边都可以单独
// 为空，但不能同时为空。
public sealed record PlayerGrowthEquipmentSaleRequest(
    int EquipmentId,
    int Num);

public sealed record PlayerEquipmentSaleGrowthLine(
    int EquipmentId,
    int BeforeNum,
    int SoldNum,
    int AfterNum,
    long OrdinaryCoin);

public sealed record PlayerEquipmentSaleSettlement(
    Guid SaleId,
    long UserId,
    IReadOnlyList<PlayerEquipmentRecord> SoldEquipments,
    IReadOnlyList<PlayerEquipmentRecord> RemainingEquipments,
    long TotalOrdinaryCoin,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    DateTimeOffset SoldAtUtc)
{
    // 走 init 属性而不是主构造器参数，纯装备出售的既有构造点因此一行都不用动。
    public IReadOnlyList<PlayerEquipmentSaleGrowthLine> SoldGrowthEquipments { get; init; } = [];

    public IReadOnlyList<PlayerGrowthEquipmentRecord> RemainingGrowthEquipments { get; init; } = [];

    public long MikujiPoint { get; init; }
}

public sealed record PlayerEquipmentSaleCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    IReadOnlyList<int> AuthIds,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    Func<int, PlayerEquipmentSalePrice?> PriceResolver,
    Func<PlayerEquipmentSaleSettlement, string> ResponseFactory,
    string? OperationId)
{
    public IReadOnlyList<PlayerGrowthEquipmentSaleRequest> GrowthEquipments { get; init; } = [];
}

public enum PlayerEquipmentSaleStatus
{
    Completed,
    Replayed,
    Unauthorized,
    NotOwned,
    InWarehouse,
    Locked,
    Equipped,
    UnsupportedState,
    UnsupportedEquipment,
    UnsupportedGrowthEquipment,
    InsufficientGrowthEquipment,
    Conflict,
    OperationInProgress
}

public sealed record PlayerEquipmentSaleResult(
    PlayerEquipmentSaleStatus Status,
    PlayerEquipmentSaleSettlement? Settlement,
    string? ResponseJson);

public interface IPlayerEquipmentSaleStore
{
    Task<PlayerEquipmentSaleResult> SellAsync(
        PlayerEquipmentSaleCommand command,
        CancellationToken cancellationToken);
}

public sealed record PlayerEquipmentWarehouseSnapshot(
    long UserId,
    int WarehouseId,
    IReadOnlyList<PlayerEquipmentRecord> WarehouseEquipments,
    IReadOnlyList<PlayerEquipmentRecord> UserEquipments);

public sealed record PlayerEquipmentWarehouseCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int WarehouseId,
    IReadOnlyList<int> AuthIds,
    bool TakeOut,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    Func<PlayerEquipmentWarehouseSnapshot, string> ResponseFactory,
    string? OperationId);

public enum PlayerEquipmentWarehouseStatus
{
    Completed,
    Replayed,
    Unauthorized,
    NotOwned,
    AlreadyStored,
    NotStored,
    Equipped,
    Conflict,
    OperationInProgress,
    PersistenceUnavailable
}

public sealed record PlayerEquipmentWarehouseResult(
    PlayerEquipmentWarehouseStatus Status,
    string? ResponseJson);

public interface IPlayerEquipmentWarehouseStore
{
    Task<IReadOnlyList<PlayerEquipmentRecord>> GetWarehouseEquipmentsAsync(
        long userId,
        int warehouseId,
        CancellationToken cancellationToken);

    Task<PlayerEquipmentWarehouseResult> MoveAsync(
        PlayerEquipmentWarehouseCommand command,
        CancellationToken cancellationToken);
}

internal class PlayerEquipmentUnavailableException : Exception
{
    public PlayerEquipmentUnavailableException()
        : base("A selected equipment instance is no longer available.")
    {
    }
}

internal sealed class PlayerEquipmentInWarehouseException : PlayerEquipmentUnavailableException
{
}

internal sealed record PlayerEquipmentSaleFailure(
    string Code,
    string Message);

// One stored instance delta stays below 256 KiB at maximum native field widths.
// Quantity-based growth equipment is independent of this response-entry bound.
internal static class PlayerEquipmentBatchLimits
{
    public const int MaximumInstances = 500;
}

internal static class PlayerEquipmentSalePolicy
{
    public const string LocalRuleRevision = "lostflag-equipment-sale-master-57701/v1";
    public const string SourceKind = "equipment_sale_master_57701_local_v1";
    public const int OrdinaryEquipmentType = 1;
    public const int OrdinaryCoinAssortmentType = 1101;
    public const long OrdinaryCoinAssetId = 0;
    public const int MaximumSelection = PlayerEquipmentBatchLimits.MaximumInstances;
    public static readonly TimeSpan TransportReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(PlayerEquipmentSaleCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        // 这里抛的是 ArgumentException，会一路变成 HTTP 500 的空 body，所以放开
        // 「auth_ids 必须非空」时必须同时在这一层放开，只改上面的协议层不够。
        var growthEquipments = command.GrowthEquipments;
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            command.AuthIds is not { Count: <= MaximumSelection } ||
            growthEquipments is not { Count: <= MaximumSelection } ||
            command.AuthIds.Count + growthEquipments.Count == 0 ||
            command.AuthIds.Any(authId => authId <= 0) ||
            command.AuthIds.Distinct().Count() != command.AuthIds.Count ||
            !command.AuthIds.SequenceEqual(command.AuthIds.Order()) ||
            growthEquipments.Any(item => item.EquipmentId <= 0 || item.Num <= 0) ||
            growthEquipments.Select(item => item.EquipmentId).Distinct().Count() !=
                growthEquipments.Count ||
            !growthEquipments
                .Select(item => item.EquipmentId)
                .SequenceEqual(growthEquipments.Select(item => item.EquipmentId).Order()) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default ||
            command.PriceResolver is null ||
            command.ResponseFactory is null ||
            command.OperationId is not null &&
            !PlayerOperationIdPolicy.IsValid(command.OperationId))
        {
            throw new ArgumentException("Invalid equipment sale command.", nameof(command));
        }
    }

    public static bool IsSaleableState(PlayerEquipmentRecord equipment) =>
        equipment.Level >= 1 && equipment.Exp >= 0 && equipment.ExtendedCount >= 0;

    public static bool IsSupported(PlayerEquipmentSalePrice price) =>
        price.EquipmentId > 0 &&
        price.EquipmentType == OrdinaryEquipmentType &&
        price.SaleOrdinaryCoin > 0;

    // 成长素材的准入判据来自资产层已有的 2501 白名单，不在这里再抄一份 ID 列表：
    // 白名单将来增删只改一处。EquipmentType 再兜一道，挡掉普通装备被当素材提交。
    public static bool IsSupportedGrowth(PlayerEquipmentSalePrice price) =>
        price.EquipmentId > 0 &&
        price.EquipmentType != OrdinaryEquipmentType &&
        price.SaleOrdinaryCoin > 0 &&
        PlayerAssetPolicy.IsSupported(
            PlayerAssetPolicy.GrowthEquipmentAssortmentType,
            price.EquipmentId);

    public static string BuildRequestFingerprint(
        IReadOnlyList<int> authIds,
        IReadOnlyList<PlayerGrowthEquipmentSaleRequest>? growthEquipments = null)
    {
        ArgumentNullException.ThrowIfNull(authIds);
        var canonical = string.Join(',', authIds.Order());
        // 没有成长素材时保持和旧版逐字节一致，15 秒重放窗口里的历史单据继续命中。
        if (growthEquipments is { Count: > 0 })
        {
            var canonicalGrowth = string.Join(
                ',',
                growthEquipments
                    .OrderBy(item => item.EquipmentId)
                    .Select(item => $"{item.EquipmentId}x{item.Num}"));
            canonical = $"{canonical}|{canonicalGrowth}";
        }

        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.ASCII.GetBytes(canonical))).ToLowerInvariant();
        return $"{LocalRuleRevision}:auth:{digest}";
    }

    public static string BuildAssetOperationKey(Guid saleId) =>
        $"equipment_sale:{saleId:N}";

    public static PlayerEquipmentSaleFailure GetFailure(PlayerEquipmentSaleStatus status) =>
        status switch
        {
            PlayerEquipmentSaleStatus.NotOwned => new(
                "equipment_sale_not_owned",
                "未找到要出售的装备，可能已被处理或不属于当前账号。"),
            PlayerEquipmentSaleStatus.InWarehouse => new(
                "equipment_sale_in_warehouse",
                "仓库中的装备不能出售，请先取出。"),
            PlayerEquipmentSaleStatus.Locked => new(
                "equipment_sale_locked",
                "已锁定的装备不能出售，请先解除锁定。"),
            PlayerEquipmentSaleStatus.Equipped => new(
                "equipment_sale_equipped",
                "编队或支援中正在使用的装备不能出售，请先卸下。"),
            PlayerEquipmentSaleStatus.UnsupportedState => new(
                "equipment_sale_state_unsupported",
                "装备状态不合法，不能出售。"),
            PlayerEquipmentSaleStatus.UnsupportedEquipment => new(
                "equipment_sale_master_unsupported",
                "该装备缺少可核验的出售规则，暂时不能出售。"),
            PlayerEquipmentSaleStatus.UnsupportedGrowthEquipment => new(
                "equipment_sale_growth_unsupported",
                "该成长素材缺少可核验的出售规则，暂时不能出售。"),
            PlayerEquipmentSaleStatus.InsufficientGrowthEquipment => new(
                "equipment_sale_growth_insufficient",
                "成长素材数量不足，请调整出售数量。"),
            PlayerEquipmentSaleStatus.Conflict => new(
                "equipment_sale_request_conflict",
                "装备出售请求与已保存的操作不一致。"),
            PlayerEquipmentSaleStatus.OperationInProgress => new(
                "equipment_sale_operation_in_progress",
                "装备出售请求正在处理中，请稍后重试。"),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };

    public static bool TryGetFailureStatus(
        string? code,
        out PlayerEquipmentSaleStatus status)
    {
        foreach (var candidate in new[]
                 {
                     PlayerEquipmentSaleStatus.NotOwned,
                     PlayerEquipmentSaleStatus.InWarehouse,
                     PlayerEquipmentSaleStatus.Locked,
                     PlayerEquipmentSaleStatus.Equipped,
                     PlayerEquipmentSaleStatus.UnsupportedState,
                     PlayerEquipmentSaleStatus.UnsupportedEquipment,
                     PlayerEquipmentSaleStatus.UnsupportedGrowthEquipment,
                     PlayerEquipmentSaleStatus.InsufficientGrowthEquipment
                 })
        {
            if (string.Equals(GetFailure(candidate).Code, code, StringComparison.Ordinal))
            {
                status = candidate;
                return true;
            }
        }

        status = default;
        return false;
    }

    public static string BuildFailureResponse(PlayerEquipmentSaleStatus status)
    {
        var failure = GetFailure(status);
        return new JsonObject
        {
            ["code"] = failure.Code,
            ["mes"] = failure.Message
        }.ToJsonString();
    }
    public const int GoldMirrorMikujiPoint = 10;

    public static int MikujiPointForMirror(int equipmentType, int rarity) => equipmentType != 1 ? 0 : rarity switch
    {
        1 => 1,
        2 => 2,
        3 => GoldMirrorMikujiPoint,
        _ => 0
    };
}

internal static class PlayerEquipmentLockPolicy
{
    public const string LocalRuleRevision = "lostflag-equipment-lock-local/v1";
    public const int UnlockedStatus = 0;
    public const int LockedStatus = 1;
    public const string NotOwnedErrorCode = "equipment_not_owned";
    public const string NotOwnedErrorMessage = "未找到该装备，可能已被处理或不属于当前账号。";
    public const string InWarehouseErrorCode = "equipment_in_warehouse";
    public const string InWarehouseErrorMessage = "仓库中的装备不能锁定，请先取出。";

    public static void Validate(PlayerEquipmentLockCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            command.AuthId <= 0 ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default ||
            command.ResponseFactory is null ||
            command.OperationId is not null &&
            !PlayerOperationIdPolicy.IsValid(command.OperationId))
        {
            throw new ArgumentException("Invalid equipment lock command.", nameof(command));
        }
    }

    public static int ToStatus(bool isLocked) => isLocked ? LockedStatus : UnlockedStatus;

    public static string BuildNotOwnedFailureResponse() =>
        new JsonObject
        {
            ["code"] = NotOwnedErrorCode,
            ["mes"] = NotOwnedErrorMessage
        }.ToJsonString();

    public static string BuildInWarehouseFailureResponse() =>
        new JsonObject
        {
            ["code"] = InWarehouseErrorCode,
            ["mes"] = InWarehouseErrorMessage
        }.ToJsonString();
}

internal static class PlayerEquipmentWarehousePolicy
{
    public const string LocalRuleRevision = "lostflag-equipment-warehouse-local/v1";
    public const int DefaultWarehouseId = 1;
    public const int MaximumSelection = PlayerEquipmentBatchLimits.MaximumInstances;
    public static readonly TimeSpan TransportReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(PlayerEquipmentWarehouseCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            command.WarehouseId != DefaultWarehouseId ||
            command.AuthIds is not { Count: > 0 and <= MaximumSelection } ||
            command.AuthIds.Any(authId => authId <= 0) ||
            command.AuthIds.Distinct().Count() != command.AuthIds.Count ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default ||
            command.ResponseFactory is null ||
            command.OperationId is not null &&
            !PlayerOperationIdPolicy.IsValid(command.OperationId))
        {
            throw new ArgumentException("Invalid equipment warehouse command.", nameof(command));
        }
    }

    public static string BuildRequestFingerprint(
        int warehouseId,
        IReadOnlyList<int> authIds,
        bool takeOut)
    {
        ArgumentNullException.ThrowIfNull(authIds);
        var canonical = string.Join(',', authIds.Order());
        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.ASCII.GetBytes(canonical))).ToLowerInvariant();
        return $"{LocalRuleRevision}:w:{warehouseId}:a:{(takeOut ? 1 : 0)}:{digest}";
    }

    public static PlayerEquipmentSaleFailure GetFailure(PlayerEquipmentWarehouseStatus status) =>
        status switch
        {
            PlayerEquipmentWarehouseStatus.NotOwned => new(
                "warehouse_equipment_not_owned",
                "未找到要操作的装备，可能已被处理或不属于当前账号。"),
            PlayerEquipmentWarehouseStatus.AlreadyStored => new(
                "warehouse_equipment_already_stored",
                "所选装备已在仓库中。"),
            PlayerEquipmentWarehouseStatus.NotStored => new(
                "warehouse_equipment_not_stored",
                "所选装备不在仓库中，不能取出。"),
            PlayerEquipmentWarehouseStatus.Equipped => new(
                "warehouse_equipment_equipped",
                "编队或支援中正在使用的装备不能入库，请先卸下。"),
            PlayerEquipmentWarehouseStatus.Conflict => new(
                "warehouse_request_conflict",
                "仓库操作请求与已保存的操作不一致。"),
            PlayerEquipmentWarehouseStatus.OperationInProgress => new(
                "warehouse_operation_in_progress",
                "仓库操作正在处理中，请稍后重试。"),
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };

    public static bool TryGetFailureStatus(
        string? code,
        out PlayerEquipmentWarehouseStatus status)
    {
        foreach (var candidate in new[]
                 {
                     PlayerEquipmentWarehouseStatus.NotOwned,
                     PlayerEquipmentWarehouseStatus.AlreadyStored,
                     PlayerEquipmentWarehouseStatus.NotStored,
                     PlayerEquipmentWarehouseStatus.Equipped
                 })
        {
            if (string.Equals(GetFailure(candidate).Code, code, StringComparison.Ordinal))
            {
                status = candidate;
                return true;
            }
        }

        status = default;
        return false;
    }

    public static string BuildFailureResponse(PlayerEquipmentWarehouseStatus status)
    {
        var failure = GetFailure(status);
        return new JsonObject
        {
            ["code"] = failure.Code,
            ["mes"] = failure.Message
        }.ToJsonString();
    }
}

internal static class PlayerEquipmentProtocolProjection
{
    public static JsonObject Build(
        PlayerEquipmentRecord equipment,
        Func<PlayerEquipmentRecord, JsonArray>? skillProjection = null,
        Func<PlayerEquipmentRecord, JsonObject>? parameterProjection = null)
    {
        ArgumentNullException.ThrowIfNull(equipment);
        return new JsonObject
        {
            ["auth_id"] = equipment.AuthId.ToString(CultureInfo.InvariantCulture),
            ["status"] = NativeStatus(equipment.Status),
            ["equipment_id"] = equipment.EquipmentId.ToString(CultureInfo.InvariantCulture),
            ["level"] = equipment.Level.ToString(CultureInfo.InvariantCulture),
            ["exp"] = equipment.Exp.ToString(CultureInfo.InvariantCulture),
            ["extended_count"] = equipment.ExtendedCount.ToString(CultureInfo.InvariantCulture),
            ["ornaments"] = new JsonArray(),
            ["additional_parameters"] = parameterProjection?.Invoke(equipment) ?? ZeroAdditionalParameters(),
            ["equipment_additional_parameters"] = ZeroAdditionalParameters(),
            ["skills"] = skillProjection?.Invoke(equipment) ?? new JsonArray()
        };
    }

    public static JsonArray Build(
        IReadOnlyList<PlayerEquipmentRecord> equipments,
        Func<PlayerEquipmentRecord, JsonArray>? skillProjection = null,
        Func<PlayerEquipmentRecord, JsonObject>? parameterProjection = null)
    {
        ArgumentNullException.ThrowIfNull(equipments);
        var result = new JsonArray();
        foreach (var equipment in equipments.Where(item => item.WarehouseId is null).OrderBy(item => item.AuthId))
        {
            result.Add(Build(equipment, skillProjection, parameterProjection));
        }

        return result;
    }

    public static JsonArray BuildWarehouse(
        long userId,
        int warehouseId,
        IReadOnlyList<PlayerEquipmentRecord> equipments,
        Func<PlayerEquipmentRecord, JsonArray>? skillProjection = null,
        Func<PlayerEquipmentRecord, JsonObject>? parameterProjection = null)
    {
        ArgumentNullException.ThrowIfNull(equipments);
        var result = new JsonArray();
        foreach (var equipment in equipments.OrderBy(item => item.AuthId))
        {
            result.Add(
                new JsonObject
                {
                    ["user_id"] = userId,
                    ["warehouse_id"] = warehouseId.ToString(CultureInfo.InvariantCulture),
                    ["auth_id"] = equipment.AuthId.ToString(CultureInfo.InvariantCulture),
                    ["equipment_id"] = equipment.EquipmentId.ToString(CultureInfo.InvariantCulture),
                    ["status"] = NativeStatus(equipment.Status),
                    ["level"] = equipment.Level.ToString(CultureInfo.InvariantCulture),
                    ["exp"] = equipment.Exp.ToString(CultureInfo.InvariantCulture),
                    ["extended_count"] = equipment.ExtendedCount.ToString(CultureInfo.InvariantCulture),
                    ["additional_parameters"] = parameterProjection?.Invoke(equipment) ?? ZeroAdditionalParameters(),
                    ["skills"] = skillProjection?.Invoke(equipment) ?? new JsonArray()
                });
        }

        return result;
    }

    public static JsonArray BuildDelta(
        IReadOnlyList<PlayerEquipmentRecord> remaining,
        IEnumerable<PlayerEquipmentRecord> removed,
        Func<PlayerEquipmentRecord, JsonArray>? skillProjection = null,
        Func<PlayerEquipmentRecord, JsonObject>? parameterProjection = null)
    {
        var result = Build(remaining, skillProjection, parameterProjection);
        AppendRemoved(result, removed, skillProjection, parameterProjection);
        return result;
    }

    public static JsonArray BuildDelta(
        PlayerEquipmentRecord updated,
        IEnumerable<PlayerEquipmentRecord> removed,
        Func<PlayerEquipmentRecord, JsonArray>? skillProjection = null,
        Func<PlayerEquipmentRecord, JsonObject>? parameterProjection = null)
    {
        ArgumentNullException.ThrowIfNull(updated);
        var result = Build([updated], skillProjection, parameterProjection);
        AppendRemoved(result, removed, skillProjection, parameterProjection);
        return result;
    }

    private static void AppendRemoved(
        JsonArray result,
        IEnumerable<PlayerEquipmentRecord> removed,
        Func<PlayerEquipmentRecord, JsonArray>? skillProjection,
        Func<PlayerEquipmentRecord, JsonObject>? parameterProjection)
    {
        // Native UpdateEquipmentData applies changes by auth_id. Omitting a
        // consumed or sold mirror leaves its old entry selectable on the client.
        foreach (var equipment in removed.OrderBy(item => item.AuthId))
        {
            var deleted = Build(equipment, skillProjection, parameterProjection);
            deleted["status"] = "0";
            result.Add(deleted);
        }
    }

    // Native 7.4.0 removes status 0 entries; 1 is usable and 2 is protected.
    // Persisted status is the separate, historical 0/1 lock flag.
    private static string NativeStatus(int status) => status switch
    {
        PlayerEquipmentLockPolicy.UnlockedStatus => "1",
        PlayerEquipmentLockPolicy.LockedStatus => "2",
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown equipment lock state.")
    };

    private static JsonObject ZeroAdditionalParameters() =>
        new()
        {
            ["max_hp"] = "0",
            ["attack"] = "0"
        };
}
