using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed record PlayerGrowthEquipmentRecord(
    int EquipmentId,
    int Num);

public sealed record PlayerEquipmentExtensionGrowthRequest(
    int EquipmentId,
    int Num);

public sealed record PlayerEquipmentExtensionMasterItem(
    int EquipmentId,
    int EquipmentType,
    int Rarity);

public sealed record PlayerEquipmentExtensionMaterialLine(
    PlayerEquipmentRecord Equipment);

public sealed record PlayerEquipmentExtensionGrowthMaterialLine(
    int EquipmentId,
    int BeforeNum,
    int ConsumedNum,
    int AfterNum);

public sealed record PlayerEquipmentExtensionSettlement(
    Guid ExtensionId,
    long UserId,
    string? GrowthAssetOperationKey,
    PlayerEquipmentRecord BeforeTarget,
    PlayerEquipmentRecord AfterTarget,
    IReadOnlyList<PlayerEquipmentExtensionMaterialLine> Materials,
    IReadOnlyList<PlayerEquipmentExtensionGrowthMaterialLine> GrowthMaterials,
    IReadOnlyList<PlayerEquipmentRecord> RemainingEquipments,
    IReadOnlyList<PlayerGrowthEquipmentRecord> RemainingGrowthEquipments,
    EquipmentExtensionRule Rule,
    DateTimeOffset CompletedAtUtc);

public sealed record PlayerEquipmentExtensionCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int BaseAuthId,
    IReadOnlyList<int> MaterialAuthIds,
    int TargetExtendedCount,
    IReadOnlyList<PlayerEquipmentExtensionGrowthRequest> GrowthMaterials,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    Func<int, PlayerEquipmentExtensionMasterItem?> MasterResolver,
    Func<PlayerEquipmentRecord, PlayerEquipmentExtensionMasterItem, int, int, int,
        EquipmentExtensionRuleResolution> RuleResolver,
    Func<PlayerEquipmentExtensionSettlement, string> ResponseFactory,
    string? OperationId);

public enum PlayerEquipmentExtensionStatus
{
    Completed,
    Replayed,
    StoredFailure,
    Unauthorized,
    NotOwned,
    InWarehouse,
    MaterialLocked,
    MaterialEquipped,
    UnsupportedTargetState,
    TargetAtExtendCap,
    InvalidTargetExtendedCount,
    UnsupportedMaterialState,
    UnsupportedEquipment,
    WrongNormalMaterial,
    GrowthMaterialMismatch,
    GrowthMaterialInsufficient,
    MaterialCountMismatch,
    GrowthMaterialRequired,
    Conflict,
    OperationInProgress
}

public sealed record PlayerEquipmentExtensionResult(
    PlayerEquipmentExtensionStatus Status,
    PlayerEquipmentExtensionSettlement? Settlement,
    string? ResponseJson,
    string? ErrorCode = null);

public interface IPlayerGrowthEquipmentReader
{
    Task<IReadOnlyList<PlayerGrowthEquipmentRecord>> GetGrowthEquipmentsAsync(
        long userId,
        CancellationToken cancellationToken);
}

public interface IPlayerEquipmentExtensionStore : IPlayerGrowthEquipmentReader
{
    Task<PlayerEquipmentExtensionResult> ExtendAsync(
        PlayerEquipmentExtensionCommand command,
        CancellationToken cancellationToken);
}

internal sealed record PlayerEquipmentExtensionFailure(
    string Code,
    string Message);

internal static class PlayerEquipmentExtensionPolicy
{
    public const string LocalRuleRevision = "lostflag-equipment-extend-local/v1";
    public const int OrdinaryEquipmentType = 1;
    public const int GrowthExtensionEquipmentType = 3;
    public const int MaximumMaterialCount = 100;
    public const int MaximumGrowthMaterialKinds = 1;
    public static readonly TimeSpan TransportReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(PlayerEquipmentExtensionCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            command.BaseAuthId <= 0 ||
            command.MaterialAuthIds is not { Count: <= MaximumMaterialCount } ||
            command.MaterialAuthIds.Any(authId => authId <= 0) ||
            command.MaterialAuthIds.Contains(command.BaseAuthId) ||
            command.MaterialAuthIds.Distinct().Count() != command.MaterialAuthIds.Count ||
            !command.MaterialAuthIds.SequenceEqual(command.MaterialAuthIds.Order()) ||
            command.TargetExtendedCount <= 0 ||
            command.GrowthMaterials is not
            { Count: <= MaximumGrowthMaterialKinds } ||
            command.GrowthMaterials.Any(item =>
                item.EquipmentId <= 0 || item.Num <= 0 || item.Num > MaximumMaterialCount) ||
            command.GrowthMaterials.Select(item => item.EquipmentId).Distinct().Count() !=
                command.GrowthMaterials.Count ||
            !command.GrowthMaterials.SequenceEqual(
                command.GrowthMaterials.OrderBy(item => item.EquipmentId)) ||
            command.MaterialAuthIds.Count + command.GrowthMaterials.Sum(item => item.Num) is
                < 1 or > MaximumMaterialCount ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default ||
            command.MasterResolver is null ||
            command.RuleResolver is null ||
            command.ResponseFactory is null ||
            command.OperationId is not null &&
            !PlayerOperationIdPolicy.IsValid(command.OperationId))
        {
            throw new ArgumentException(
                "Invalid equipment extension command.",
                nameof(command));
        }
    }

    public static bool IsSupportedTarget(PlayerEquipmentExtensionMasterItem item) =>
        item.EquipmentId > 0 &&
        item.EquipmentType == OrdinaryEquipmentType &&
        item.Rarity is >= 1 and <= 3;

    public static bool IsInitialMaterial(PlayerEquipmentRecord equipment) =>
        equipment.Level == 1 &&
        equipment.Exp == 0 &&
        equipment.ExtendedCount == 0;

    public static bool IsSameEquipmentMaterial(
        PlayerEquipmentExtensionMasterItem target,
        PlayerEquipmentExtensionMasterItem material) =>
        material.EquipmentType == OrdinaryEquipmentType &&
        material.EquipmentId == target.EquipmentId &&
        material.Rarity == target.Rarity;

    public static bool IsCompatibleGrowthMaterial(
        PlayerEquipmentExtensionMasterItem target,
        PlayerEquipmentExtensionMasterItem growthMaterial) =>
        growthMaterial.EquipmentType == GrowthExtensionEquipmentType &&
        growthMaterial.Rarity == target.Rarity &&
        growthMaterial.EquipmentId == ExpectedGrowthMaterialId(target.Rarity);

    public static int ExpectedGrowthMaterialId(int rarity) =>
        rarity switch
        {
            1 => 13_001,
            2 => 23_001,
            3 => 33_001,
            _ => throw new ArgumentOutOfRangeException(nameof(rarity))
        };

    public static string BuildRequestFingerprint(
        int baseAuthId,
        IReadOnlyList<int> materialAuthIds,
        int targetExtendedCount,
        IReadOnlyList<PlayerEquipmentExtensionGrowthRequest> growthMaterials)
    {
        ArgumentNullException.ThrowIfNull(materialAuthIds);
        ArgumentNullException.ThrowIfNull(growthMaterials);
        var ordinary = string.Join(',', materialAuthIds.Order());
        var growth = string.Join(
            ',',
            growthMaterials
                .OrderBy(item => item.EquipmentId)
                .Select(item => $"{item.EquipmentId}={item.Num}"));
        var canonical = $"{baseAuthId}:{targetExtendedCount}:{ordinary}:{growth}";
        var digest = Convert.ToHexString(
            SHA256.HashData(Encoding.ASCII.GetBytes(canonical))).ToLowerInvariant();
        return $"{LocalRuleRevision}:auth:{digest}";
    }

    public static PlayerEquipmentExtensionFailure GetFailure(
        PlayerEquipmentExtensionStatus status) =>
        status switch
        {
            PlayerEquipmentExtensionStatus.NotOwned => new(
                "equipment_extend_not_owned",
                "未找到目标装备或普通素材，可能已被处理或不属于当前账号。"),
            PlayerEquipmentExtensionStatus.InWarehouse => new(
                "equipment_extend_in_warehouse",
                "仓库中的装备不能用于突破，请先取出。"),
            PlayerEquipmentExtensionStatus.MaterialLocked => new(
                "equipment_extend_material_locked",
                "已锁定的装备不能作为突破素材，请先解除锁定。"),
            PlayerEquipmentExtensionStatus.MaterialEquipped => new(
                "equipment_extend_material_equipped",
                "编队或支援中正在使用的装备不能作为突破素材，请先卸下。"),
            PlayerEquipmentExtensionStatus.UnsupportedTargetState => new(
                "equipment_extend_target_state_unsupported",
                "目标装备的等级、经验或突破状态与当前规则不一致。"),
            PlayerEquipmentExtensionStatus.TargetAtExtendCap => new(
                "equipment_extend_target_at_cap",
                "目标装备已达到最大突破次数。"),
            PlayerEquipmentExtensionStatus.InvalidTargetExtendedCount => new(
                "equipment_extend_count_invalid",
                "目标突破次数无效，请重新选择。"),
            PlayerEquipmentExtensionStatus.UnsupportedMaterialState => new(
                "equipment_extend_material_state_unsupported",
                "普通突破素材必须为1级、0经验、未突破、未锁定且未装配的同名装备。"),
            PlayerEquipmentExtensionStatus.UnsupportedEquipment => new(
                "equipment_extend_master_unsupported",
                "当前装备没有可核验的突破规则。"),
            PlayerEquipmentExtensionStatus.WrongNormalMaterial => new(
                "equipment_extend_material_mismatch",
                "普通突破素材必须与目标装备相同。"),
            PlayerEquipmentExtensionStatus.GrowthMaterialMismatch => new(
                "equipment_extend_growth_mismatch",
                "写镜稀有度与目标装备不一致。"),
            PlayerEquipmentExtensionStatus.GrowthMaterialInsufficient => new(
                "equipment_extend_growth_insufficient",
                "写镜数量不足。"),
            PlayerEquipmentExtensionStatus.MaterialCountMismatch => new(
                "equipment_extend_material_count_mismatch",
                "突破素材数量与目标突破阶段不一致。"),
            PlayerEquipmentExtensionStatus.GrowthMaterialRequired => new(
                "equipment_extend_growth_required",
                "该突破阶段必须使用对应稀有度的写镜。"),
            PlayerEquipmentExtensionStatus.Conflict => new(
                "equipment_extend_request_conflict",
                "装备突破请求与已保存的操作不一致。"),
            PlayerEquipmentExtensionStatus.OperationInProgress => new(
                "equipment_extend_operation_in_progress",
                "装备突破请求正在处理中，请稍后重试。"),
            _ => throw new InvalidOperationException(
                "The equipment extension status is not a persistent failure.")
        };

    public static bool TryGetFailureStatus(
        string code,
        out PlayerEquipmentExtensionStatus status)
    {
        foreach (var candidate in new[]
                 {
                     PlayerEquipmentExtensionStatus.NotOwned,
                     PlayerEquipmentExtensionStatus.InWarehouse,
                     PlayerEquipmentExtensionStatus.MaterialLocked,
                     PlayerEquipmentExtensionStatus.MaterialEquipped,
                     PlayerEquipmentExtensionStatus.UnsupportedTargetState,
                     PlayerEquipmentExtensionStatus.TargetAtExtendCap,
                     PlayerEquipmentExtensionStatus.InvalidTargetExtendedCount,
                     PlayerEquipmentExtensionStatus.UnsupportedMaterialState,
                     PlayerEquipmentExtensionStatus.UnsupportedEquipment,
                     PlayerEquipmentExtensionStatus.WrongNormalMaterial,
                     PlayerEquipmentExtensionStatus.GrowthMaterialMismatch,
                     PlayerEquipmentExtensionStatus.GrowthMaterialInsufficient,
                     PlayerEquipmentExtensionStatus.MaterialCountMismatch,
                     PlayerEquipmentExtensionStatus.GrowthMaterialRequired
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

    public static string BuildFailureResponse(PlayerEquipmentExtensionStatus status)
    {
        var failure = GetFailure(status);
        return new JsonObject
        {
            ["code"] = failure.Code,
            ["mes"] = failure.Message
        }.ToJsonString();
    }
}

internal static class PlayerGrowthEquipmentProtocolProjection
{
    public static JsonArray Build(IReadOnlyList<PlayerGrowthEquipmentRecord> equipments)
    {
        ArgumentNullException.ThrowIfNull(equipments);
        var result = new JsonArray();
        foreach (var equipment in equipments
                     .OrderBy(item => item.EquipmentId))
        {
            result.Add(new JsonObject
            {
                ["equipment_id"] = equipment.EquipmentId.ToString(
                    System.Globalization.CultureInfo.InvariantCulture),
                ["num"] = equipment.Num.ToString(
                    System.Globalization.CultureInfo.InvariantCulture)
            });
        }

        return result;
    }
}
