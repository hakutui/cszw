using System.Text.Json;
using LostFlag.Server.Application;
using Npgsql;
using NpgsqlTypes;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresPlayerEquipmentStore :
    IPlayerEquipmentLockStore,
    IPlayerEquipmentSaleStore,
    IPlayerEquipmentBulkSaleStore,
    IPlayerEquipmentEnhancementStore,
    IPlayerEquipmentExtensionStore
{
    private const string LockOperationRoute = "equipment/lock";
    private const string SaleOperationRoute = "equipment/sale";
    private const string EnhancementOperationRoute = "equipment/enhance";
    private const string ExtensionOperationRoute = "equipment/extend";
    private static readonly string NotOwnedSnapshot =
        PlayerEquipmentLockPolicy.BuildNotOwnedFailureResponse();
    private readonly string connectionString;
    private readonly PostgresPlayerAssetStore assetStore;
    private readonly TimeProvider clock;

    public PostgresPlayerEquipmentStore(
        IConfiguration configuration,
        PostgresPlayerAssetStore assetStore,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        this.assetStore = assetStore ?? throw new ArgumentNullException(nameof(assetStore));
        clock = timeProvider ?? TimeProvider.System;
        connectionString = configuration.GetConnectionString("LostFlag") ??
            throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");
    }

    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT auth_id, user_id, equipment_id, status, level, exp,
                   extended_count, warehouse_id, got_at, updated_at, sold_at, sale_id,
                   sold_ordinary_coin, consumed_at, consumed_by_enhancement_id,
                   consumed_by_enhancement_v2_id,
                   consumed_by_enhancement_v2_material_index,
                   consumed_by_extension_id,
                   consumed_by_extension_material_index
            FROM player_equipments
            LIMIT 0;
            SELECT sale_id, user_id, operation_id, request_fingerprint,
                   rule_revision, auth_ids_json, total_ordinary_coin,
                   asset_operation_key, response_json, requested_at,
                   replay_until, completed_at
            FROM equipment_sale_orders
            LIMIT 0;
            SELECT enhancement_id, user_id, operation_id, request_fingerprint,
                   rule_revision, base_auth_id, material_auth_id, material_auth_ids_json,
                   before_level, before_exp, after_level, after_exp, added_exp,
                   response_json, requested_at, replay_until, completed_at
            FROM equipment_enhancement_orders
            LIMIT 0;
            SELECT enhancement_id, user_id, operation_id, request_fingerprint,
                   growth_asset_operation_key, rule_revision, catalog_revision, base_auth_id,
                   target_equipment_id, material_auth_ids_json, material_count,
                   growth_material_count,
                   before_level, before_exp, before_extended_count,
                   after_level, after_exp, after_extended_count,
                   level_cap, cap_exp, offered_exp, applied_exp, overflow_exp,
                   response_json, requested_at, replay_until, completed_at
            FROM equipment_enhancement_v2_orders
            LIMIT 0;
            SELECT enhancement_id, user_id, material_index, material_auth_id,
                   material_equipment_id, material_exp, before_level,
                   before_exp, before_extended_count
            FROM equipment_enhancement_v2_order_materials
            LIMIT 0;
            SELECT enhancement_id, user_id, material_index, assortment_type,
                   equipment_id, before_num, consumed_num, after_num, material_exp
            FROM equipment_enhancement_v2_order_growth_materials
            LIMIT 0;
            SELECT user_id, asset_id, amount, updated_at
            FROM player_asset_balances
            WHERE assortment_type = 2501
            LIMIT 0;
            SELECT extension_id, user_id, operation_id, growth_asset_operation_key,
                   request_fingerprint,
                   rule_revision, catalog_revision, base_auth_id,
                   target_equipment_id, before_level, before_exp,
                   before_extended_count, after_level, after_exp,
                   after_extended_count, before_level_cap, after_level_cap,
                   required_material_count, required_growth_material_count,
                   normal_material_count, growth_material_count, gold_cost,
                   step_requirements_json, response_json, requested_at,
                   replay_until, completed_at
            FROM equipment_extension_orders
            LIMIT 0;
            SELECT extension_id, user_id, material_index, material_auth_id,
                   material_equipment_id, before_level, before_exp,
                   before_extended_count
            FROM equipment_extension_order_materials
            LIMIT 0;
            SELECT extension_id, user_id, material_index, equipment_id,
                   before_num, consumed_num, after_num
            FROM equipment_extension_order_growth_materials
            LIMIT 0;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        await PostgresEquipmentPresentbox.PreserveExistingOverflowAsync(connection, cancellationToken);
    }

    public async Task<IReadOnlyList<PlayerEquipmentRecord>> GetEquipmentsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        const string sql =
            """
            SELECT auth_id, equipment_id, status, level, exp, extended_count, got_at
            FROM player_equipments
            WHERE user_id = @user_id
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NULL
            ORDER BY auth_id;
            """;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var result = new List<PlayerEquipmentRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PlayerEquipmentRecord(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetFieldValue<DateTimeOffset>(6)));
        }

        return result;
    }

    public async Task<IReadOnlyList<PlayerGrowthEquipmentRecord>> GetGrowthEquipmentsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        if (userId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId));
        }

        await using var connection = await OpenAsync(cancellationToken);
        return await ReadGrowthEquipmentsAsync(
            connection,
            transaction: null,
            userId,
            lockForUpdate: false,
            cancellationToken);
    }

    public async Task<PlayerEquipmentEnhancementResult> EnhanceAsync(
        PlayerEquipmentEnhancementCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentEnhancementPolicy.Validate(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PostgresPlayerOperationClaim? operation = null;
            if (command.OperationId is not null)
            {
                operation = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    command.UserId,
                    EnhancementOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.AccessToken,
                    command.SessionId,
                    command.DeviceUuid,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PlayerEquipmentEnhancementResult(
                    PlayerEquipmentEnhancementStatus.Unauthorized,
                    null,
                    null);
            }

            if (operation is not null)
            {
                switch (operation.Status)
                {
                    case PostgresPlayerOperationClaimStatus.Replayed:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentEnhancementResult(
                            PlayerEquipmentEnhancementStatus.Replayed,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Failed
                        when !string.IsNullOrWhiteSpace(operation.ErrorCode) &&
                             !string.IsNullOrWhiteSpace(operation.ResponseJson):
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentEnhancementResult(
                            PlayerEquipmentEnhancementStatus.StoredFailure,
                            null,
                            operation.ResponseJson,
                            operation.ErrorCode);
                    case PostgresPlayerOperationClaimStatus.Conflict:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentEnhancementResult(
                            PlayerEquipmentEnhancementStatus.Conflict,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.InProgress:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentEnhancementResult(
                            PlayerEquipmentEnhancementStatus.OperationInProgress,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.Started:
                        break;
                    default:
                        throw new InvalidOperationException(
                            "The equipment enhancement operation claim has an invalid state.");
                }
            }
            else
            {
                var replay = await FindEnhancementTransportReplayAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
                if (replay is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new PlayerEquipmentEnhancementResult(
                        PlayerEquipmentEnhancementStatus.Replayed,
                        null,
                        replay);
                }
            }

            var selectedAuthIds = command.MaterialAuthIds
                .Append(command.BaseAuthId)
                .Order()
                .ToArray();
            var selected = await LockEnhancementEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                selectedAuthIds,
                cancellationToken);
            if (selected.Count != selectedAuthIds.Length)
            {
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentEnhancementStatus.NotOwned,
                    cancellationToken);
            }

            var target = selected.Single(equipment =>
                equipment.AuthId == command.BaseAuthId);
            var materials = selected
                .Where(equipment => equipment.AuthId != command.BaseAuthId)
                .OrderBy(equipment => equipment.AuthId)
                .ToArray();
            if (target.WarehouseId is not null ||
                materials.Any(material => material.WarehouseId is not null))
            {
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentEnhancementStatus.InWarehouse,
                    cancellationToken);
            }

            if (materials.Any(material =>
                    material.Status == PlayerEquipmentLockPolicy.LockedStatus))
            {
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentEnhancementStatus.MaterialLocked,
                    cancellationToken);
            }

            if (materials.Any(material =>
                    !PlayerEquipmentEnhancementPolicy.IsSupportedMaterialState(material)))
            {
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentEnhancementStatus.UnsupportedMaterialState,
                    cancellationToken);
            }

            var targetMaster = command.MasterResolver(target.EquipmentId);
            if (targetMaster is null ||
                !PlayerEquipmentEnhancementPolicy.IsSupportedTarget(targetMaster))
            {
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentEnhancementStatus.UnsupportedEquipment,
                    cancellationToken);
            }

            var materialLines = new List<PlayerEquipmentEnhancementMaterialLine>(
                materials.Length);
            foreach (var material in materials)
            {
                var materialMaster = command.MasterResolver(material.EquipmentId);
                if (materialMaster is null ||
                    !PlayerEquipmentEnhancementPolicy.IsSupportedMaterial(materialMaster))
                {
                    return await FinishEnhancementFailureAsync(
                        connection,
                        transaction,
                        command,
                        PlayerEquipmentEnhancementStatus.UnsupportedEquipment,
                        cancellationToken);
                }

                materialLines.Add(
                    new PlayerEquipmentEnhancementMaterialLine(
                        material,
                        materialMaster.ExpAsMaterial));
            }

            if (command.MaterialAuthIds.Count > 0 &&
                await AnyEquipmentIsEquippedAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.MaterialAuthIds,
                    command.RequestedAtUtc,
                    cancellationToken))
            {
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentEnhancementStatus.MaterialEquipped,
                    cancellationToken);
            }

            var growthMasters = new Dictionary<int, PlayerEquipmentEnhancementMasterItem>();
            foreach (var requestedGrowth in command.GrowthMaterials)
            {
                var growthMaster = command.MasterResolver(requestedGrowth.EquipmentId);
                if (growthMaster is null ||
                    !PlayerEquipmentEnhancementPolicy.IsSupportedGrowthMaterial(growthMaster))
                {
                    return await FinishEnhancementFailureAsync(
                        connection,
                        transaction,
                        command,
                        PlayerEquipmentEnhancementStatus.UnsupportedGrowthEquipment,
                        cancellationToken);
                }

                growthMasters.Add(requestedGrowth.EquipmentId, growthMaster);
            }

            var lockedGrowth = await ReadGrowthEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken,
                command.GrowthMaterials.Select(item => item.EquipmentId).ToArray());
            if (lockedGrowth.Count != command.GrowthMaterials.Count ||
                command.GrowthMaterials.Any(requested =>
                    lockedGrowth.SingleOrDefault(item =>
                        item.EquipmentId == requested.EquipmentId)?.Num < requested.Num))
            {
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentEnhancementStatus.InsufficientGrowthEquipment,
                    cancellationToken);
            }

            var growthMaterialLines = command.GrowthMaterials
                .Select(requested =>
                {
                    var before = lockedGrowth.Single(item =>
                        item.EquipmentId == requested.EquipmentId);
                    return new PlayerEquipmentEnhancementGrowthMaterialLine(
                        requested.EquipmentId,
                        before.Num,
                        requested.Num,
                        before.Num - requested.Num,
                        growthMasters[requested.EquipmentId].ExpAsMaterial);
                })
                .ToArray();
            var offeredExp = checked(
                materialLines.Sum(line => (long)line.MaterialExp) +
                growthMaterialLines.Sum(line => (long)line.MaterialExp * line.ConsumedNum));
            var resolution = command.RuleResolver(target, targetMaster, offeredExp);
            if (resolution.Status != EquipmentEnhancementRuleResolutionStatus.Resolved ||
                resolution.Rule is null)
            {
                var status = resolution.Status switch
                {
                    EquipmentEnhancementRuleResolutionStatus.UnsupportedEquipment =>
                        PlayerEquipmentEnhancementStatus.UnsupportedEquipment,
                    EquipmentEnhancementRuleResolutionStatus.UnsupportedTargetState =>
                        PlayerEquipmentEnhancementStatus.UnsupportedTargetState,
                    EquipmentEnhancementRuleResolutionStatus.TargetAtLevelCap =>
                        PlayerEquipmentEnhancementStatus.TargetAtLevelCap,
                    _ => throw new InvalidOperationException(
                        "Equipment enhancement produced an invalid rule resolution.")
                };
                return await FinishEnhancementFailureAsync(
                    connection,
                    transaction,
                    command,
                    status,
                    cancellationToken);
            }

            var rule = resolution.Rule;
            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            var enhancementId = Guid.NewGuid();
            var growthAssetOperationKey = growthMaterialLines.Length == 0
                ? null
                : PlayerEquipmentEnhancementPolicy.BuildAssetOperationKey(enhancementId);
            if (growthAssetOperationKey is not null)
            {
                var assetResult = await assetStore.TransactInTransactionAsync(
                    connection,
                    transaction,
                    new PlayerAssetTransactionCommand(
                        command.UserId,
                        growthAssetOperationKey,
                        command.RequestFingerprint,
                        "equipment_enhancement",
                        target.EquipmentId,
                        growthMaterialLines
                            .Select(material => new PlayerAssetMutation(
                                PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                                material.EquipmentId,
                                -material.ConsumedNum))
                            .ToArray(),
                        "{}",
                        completedAtUtc),
                    cancellationToken);
                if (assetResult.Status == PlayerAssetTransactionStatus.InsufficientBalance)
                {
                    return await FinishEnhancementFailureAsync(
                        connection,
                        transaction,
                        command,
                        PlayerEquipmentEnhancementStatus.InsufficientGrowthEquipment,
                        cancellationToken);
                }

                if (assetResult.Status != PlayerAssetTransactionStatus.Completed)
                {
                    throw new InvalidOperationException(
                        "The equipment enhancement growth material transaction did not complete.");
                }
            }

            var updatedTarget = await UpdateEnhancementTargetAsync(
                connection,
                transaction,
                command.UserId,
                command.BaseAuthId,
                rule,
                completedAtUtc,
                cancellationToken);
            var activeEquipments = await ReadEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            var materialAuthIds = command.MaterialAuthIds.ToHashSet();
            var remaining = activeEquipments
                .Where(equipment => !materialAuthIds.Contains(equipment.AuthId))
                .ToArray();
            var remainingGrowthEquipments = growthMaterialLines.Length == 0
                ? Array.Empty<PlayerGrowthEquipmentRecord>()
                : (await ReadGrowthEquipmentsAsync(
                    connection,
                    transaction,
                    command.UserId,
                    lockForUpdate: false,
                    cancellationToken)).ToArray();
            var settlement = new PlayerEquipmentEnhancementSettlement(
                enhancementId,
                command.UserId,
                target,
                updatedTarget,
                materialLines,
                remaining,
                rule,
                completedAtUtc)
            {
                GrowthAssetOperationKey = growthAssetOperationKey,
                GrowthMaterials = growthMaterialLines,
                RemainingGrowthEquipments = remainingGrowthEquipments
            };
            var responseJson = command.ResponseFactory(settlement);
            responseJson = await PostgresEquipmentPresetStore.RemoveEquipmentAsync(
                connection, transaction, command.UserId, command.MaterialAuthIds, responseJson, cancellationToken);
            ValidateResponseJson(responseJson, "Equipment enhancement");

            await InsertEnhancementV2OrderAsync(
                connection,
                transaction,
                command,
                settlement,
                responseJson,
                cancellationToken);
            await InsertEnhancementV2MaterialsAsync(
                connection,
                transaction,
                settlement,
                cancellationToken);
            await InsertEnhancementV2GrowthMaterialsAsync(
                connection,
                transaction,
                settlement,
                cancellationToken);
            await MarkEnhancementMaterialsConsumedAsync(
                connection,
                transaction,
                settlement,
                completedAtUtc,
                cancellationToken);
            if (command.OperationId is not null)
            {
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    command.UserId,
                    EnhancementOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    responseJson,
                    completedAtUtc,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new PlayerEquipmentEnhancementResult(
                PlayerEquipmentEnhancementStatus.Completed,
                settlement,
                responseJson);
        }
        catch
        {
            // Dispose rolls back an open transaction and tolerates a transaction
            // already completed by a failed deferred constraint at commit.
            await transaction.DisposeAsync();
            throw;
        }
    }

    public async Task<PlayerEquipmentExtensionResult> ExtendAsync(
        PlayerEquipmentExtensionCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentExtensionPolicy.Validate(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PostgresPlayerOperationClaim? operation = null;
            if (command.OperationId is not null)
            {
                operation = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    command.UserId,
                    ExtensionOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.AccessToken,
                    command.SessionId,
                    command.DeviceUuid,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PlayerEquipmentExtensionResult(
                    PlayerEquipmentExtensionStatus.Unauthorized,
                    null,
                    null);
            }

            if (operation is not null)
            {
                switch (operation.Status)
                {
                    case PostgresPlayerOperationClaimStatus.Replayed:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentExtensionResult(
                            PlayerEquipmentExtensionStatus.Replayed,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Failed
                        when !string.IsNullOrWhiteSpace(operation.ErrorCode) &&
                             !string.IsNullOrWhiteSpace(operation.ResponseJson):
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentExtensionResult(
                            PlayerEquipmentExtensionStatus.StoredFailure,
                            null,
                            operation.ResponseJson,
                            operation.ErrorCode);
                    case PostgresPlayerOperationClaimStatus.Conflict:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentExtensionResult(
                            PlayerEquipmentExtensionStatus.Conflict,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.InProgress:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentExtensionResult(
                            PlayerEquipmentExtensionStatus.OperationInProgress,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.Started:
                        break;
                    default:
                        throw new InvalidOperationException(
                            "The equipment extension operation claim has an invalid state.");
                }
            }
            else
            {
                var replay = await FindExtensionTransportReplayAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
                if (replay is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new PlayerEquipmentExtensionResult(
                        PlayerEquipmentExtensionStatus.Replayed,
                        null,
                        replay);
                }
            }

            var selectedAuthIds = command.MaterialAuthIds
                .Append(command.BaseAuthId)
                .Order()
                .ToArray();
            var selected = await LockEnhancementEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                selectedAuthIds,
                cancellationToken);
            if (selected.Count != selectedAuthIds.Length)
            {
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentExtensionStatus.NotOwned,
                    cancellationToken);
            }

            var target = selected.Single(equipment =>
                equipment.AuthId == command.BaseAuthId);
            var materials = selected
                .Where(equipment => equipment.AuthId != command.BaseAuthId)
                .OrderBy(equipment => equipment.AuthId)
                .ToArray();
            if (target.WarehouseId is not null ||
                materials.Any(material => material.WarehouseId is not null))
            {
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentExtensionStatus.InWarehouse,
                    cancellationToken);
            }

            if (materials.Any(material =>
                    material.Status == PlayerEquipmentLockPolicy.LockedStatus))
            {
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentExtensionStatus.MaterialLocked,
                    cancellationToken);
            }

            if (materials.Any(material =>
                    !PlayerEquipmentExtensionPolicy.IsInitialMaterial(material)))
            {
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentExtensionStatus.UnsupportedMaterialState,
                    cancellationToken);
            }

            var targetMaster = command.MasterResolver(target.EquipmentId);
            if (targetMaster is null ||
                !PlayerEquipmentExtensionPolicy.IsSupportedTarget(targetMaster))
            {
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentExtensionStatus.UnsupportedEquipment,
                    cancellationToken);
            }

            var materialLines = new List<PlayerEquipmentExtensionMaterialLine>(
                materials.Length);
            foreach (var material in materials)
            {
                var materialMaster = command.MasterResolver(material.EquipmentId);
                if (materialMaster is null)
                {
                    return await FinishExtensionFailureAsync(
                        connection,
                        transaction,
                        command,
                        PlayerEquipmentExtensionStatus.UnsupportedEquipment,
                        cancellationToken);
                }

                if (!PlayerEquipmentExtensionPolicy.IsSameEquipmentMaterial(
                        targetMaster,
                        materialMaster))
                {
                    return await FinishExtensionFailureAsync(
                        connection,
                        transaction,
                        command,
                        PlayerEquipmentExtensionStatus.WrongNormalMaterial,
                        cancellationToken);
                }

                materialLines.Add(new PlayerEquipmentExtensionMaterialLine(material));
            }

            if (command.MaterialAuthIds.Count > 0 &&
                await AnyEquipmentIsEquippedAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.MaterialAuthIds,
                    command.RequestedAtUtc,
                    cancellationToken))
            {
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentExtensionStatus.MaterialEquipped,
                    cancellationToken);
            }

            foreach (var requestedGrowth in command.GrowthMaterials)
            {
                var growthMaster = command.MasterResolver(requestedGrowth.EquipmentId);
                if (growthMaster is null ||
                    !PlayerEquipmentExtensionPolicy.IsCompatibleGrowthMaterial(
                        targetMaster,
                        growthMaster))
                {
                    return await FinishExtensionFailureAsync(
                        connection,
                        transaction,
                        command,
                        PlayerEquipmentExtensionStatus.GrowthMaterialMismatch,
                        cancellationToken);
                }
            }

            var lockedGrowth = await ReadGrowthEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken,
                command.GrowthMaterials.Select(item => item.EquipmentId).ToArray());
            if (lockedGrowth.Count != command.GrowthMaterials.Count ||
                command.GrowthMaterials.Any(requested =>
                    lockedGrowth.SingleOrDefault(item =>
                        item.EquipmentId == requested.EquipmentId)?.Num < requested.Num))
            {
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentExtensionStatus.GrowthMaterialInsufficient,
                    cancellationToken);
            }

            var growthMaterialLines = command.GrowthMaterials
                .Select(requested =>
                {
                    var before = lockedGrowth.Single(item =>
                        item.EquipmentId == requested.EquipmentId);
                    return new PlayerEquipmentExtensionGrowthMaterialLine(
                        requested.EquipmentId,
                        before.Num,
                        requested.Num,
                        before.Num - requested.Num);
                })
                .ToArray();
            var growthMaterialCount = command.GrowthMaterials.Sum(item => item.Num);
            var resolution = command.RuleResolver(
                target,
                targetMaster,
                command.TargetExtendedCount,
                materialLines.Count,
                growthMaterialCount);
            if (resolution.Status != EquipmentExtensionRuleResolutionStatus.Resolved ||
                resolution.Rule is null)
            {
                var status = resolution.Status switch
                {
                    EquipmentExtensionRuleResolutionStatus.UnsupportedEquipment =>
                        PlayerEquipmentExtensionStatus.UnsupportedEquipment,
                    EquipmentExtensionRuleResolutionStatus.UnsupportedTargetState =>
                        PlayerEquipmentExtensionStatus.UnsupportedTargetState,
                    EquipmentExtensionRuleResolutionStatus.TargetAtExtendCap =>
                        PlayerEquipmentExtensionStatus.TargetAtExtendCap,
                    EquipmentExtensionRuleResolutionStatus.InvalidTargetExtendedCount =>
                        PlayerEquipmentExtensionStatus.InvalidTargetExtendedCount,
                    EquipmentExtensionRuleResolutionStatus.MaterialCountMismatch =>
                        PlayerEquipmentExtensionStatus.MaterialCountMismatch,
                    EquipmentExtensionRuleResolutionStatus.GrowthMaterialRequired =>
                        PlayerEquipmentExtensionStatus.GrowthMaterialRequired,
                    _ => throw new InvalidOperationException(
                        "Equipment extension produced an invalid rule resolution.")
                };
                return await FinishExtensionFailureAsync(
                    connection,
                    transaction,
                    command,
                    status,
                    cancellationToken);
            }

            var rule = resolution.Rule;
            var completedAtUtc = clock.GetUtcNow().ToUniversalTime();
            var extensionId = Guid.NewGuid();
            var growthAssetOperationKey = growthMaterialLines.Length == 0
                ? null
                : $"equipment_extend:{extensionId:D}";
            var updatedTarget = await UpdateExtensionTargetAsync(
                connection,
                transaction,
                command.UserId,
                command.BaseAuthId,
                target,
                rule,
                completedAtUtc,
                cancellationToken);
            if (growthAssetOperationKey is not null)
            {
                var assetResult = await assetStore.TransactInTransactionAsync(
                    connection,
                    transaction,
                    new PlayerAssetTransactionCommand(
                        command.UserId,
                        growthAssetOperationKey,
                        command.RequestFingerprint,
                        "equipment_extension",
                        target.EquipmentId,
                        growthMaterialLines
                            .Select(material => new PlayerAssetMutation(
                                PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                                material.EquipmentId,
                                -material.ConsumedNum))
                            .ToArray(),
                        "{}",
                        completedAtUtc),
                    cancellationToken);
                if (assetResult.Status != PlayerAssetTransactionStatus.Completed)
                {
                    throw new InvalidOperationException(
                        "The equipment extension growth material transaction did not complete.");
                }
            }
            var activeEquipments = await ReadEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            var materialAuthIds = command.MaterialAuthIds.ToHashSet();
            var remainingEquipments = activeEquipments
                .Where(equipment => !materialAuthIds.Contains(equipment.AuthId))
                .ToArray();
            var remainingGrowthEquipments = await ReadGrowthEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: false,
                cancellationToken);
            var settlement = new PlayerEquipmentExtensionSettlement(
                extensionId,
                command.UserId,
                growthAssetOperationKey,
                target,
                updatedTarget,
                materialLines,
                growthMaterialLines,
                remainingEquipments,
                remainingGrowthEquipments,
                rule,
                completedAtUtc);
            var responseJson = command.ResponseFactory(settlement);
            responseJson = await PostgresEquipmentPresetStore.RemoveEquipmentAsync(
                connection, transaction, command.UserId, command.MaterialAuthIds, responseJson, cancellationToken);
            ValidateResponseJson(responseJson, "Equipment extension");

            await InsertExtensionOrderAsync(
                connection,
                transaction,
                command,
                settlement,
                responseJson,
                cancellationToken);
            await InsertExtensionMaterialsAsync(
                connection,
                transaction,
                settlement,
                cancellationToken);
            await InsertExtensionGrowthMaterialsAsync(
                connection,
                transaction,
                settlement,
                cancellationToken);
            await MarkExtensionMaterialsConsumedAsync(
                connection,
                transaction,
                settlement,
                completedAtUtc,
                cancellationToken);
            if (command.OperationId is not null)
            {
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    command.UserId,
                    ExtensionOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    responseJson,
                    completedAtUtc,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new PlayerEquipmentExtensionResult(
                PlayerEquipmentExtensionStatus.Completed,
                settlement,
                responseJson);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PlayerEquipmentLockResult> SetLockAsync(
        PlayerEquipmentLockCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentLockPolicy.Validate(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PostgresPlayerOperationClaim? operation = null;
            if (command.OperationId is not null)
            {
                operation = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    command.UserId,
                    LockOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(
                    connection,
                    transaction,
                    command,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PlayerEquipmentLockResult(
                    PlayerEquipmentLockStatus.Unauthorized,
                    null,
                    null);
            }

            if (operation is not null)
            {
                switch (operation.Status)
                {
                    case PostgresPlayerOperationClaimStatus.Replayed:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentLockResult(
                            PlayerEquipmentLockStatus.Replayed,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Failed
                        when operation.ErrorCode == PlayerEquipmentLockPolicy.NotOwnedErrorCode:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentLockResult(
                            PlayerEquipmentLockStatus.NotOwned,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Failed
                        when operation.ErrorCode == PlayerEquipmentLockPolicy.InWarehouseErrorCode:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentLockResult(
                            PlayerEquipmentLockStatus.InWarehouse,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Conflict:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentLockResult(
                            PlayerEquipmentLockStatus.Conflict,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.InProgress:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentLockResult(
                            PlayerEquipmentLockStatus.OperationInProgress,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.Started:
                        break;
                    default:
                        throw new InvalidOperationException(
                            "The equipment lock operation claim has an invalid state.");
                }
            }

            var equipment = await UpdateLockAsync(
                connection,
                transaction,
                command,
                cancellationToken);
            if (equipment is null)
            {
                var failureStatus = await IsEquipmentInWarehouseAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.AuthId,
                    cancellationToken)
                    ? PlayerEquipmentLockStatus.InWarehouse
                    : PlayerEquipmentLockStatus.NotOwned;
                var failureResponse = failureStatus == PlayerEquipmentLockStatus.InWarehouse
                    ? PlayerEquipmentLockPolicy.BuildInWarehouseFailureResponse()
                    : NotOwnedSnapshot;
                var failureCode = failureStatus == PlayerEquipmentLockStatus.InWarehouse
                    ? PlayerEquipmentLockPolicy.InWarehouseErrorCode
                    : PlayerEquipmentLockPolicy.NotOwnedErrorCode;
                if (command.OperationId is null)
                {
                    await transaction.RollbackAsync(cancellationToken);
                }
                else
                {
                    await PostgresPlayerOperationStore.FailAsync(
                        connection,
                        transaction,
                        command.UserId,
                        LockOperationRoute,
                        command.OperationId,
                        command.RequestFingerprint,
                        failureResponse,
                        failureCode,
                        command.RequestedAtUtc,
                        cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                }

                return new PlayerEquipmentLockResult(
                    failureStatus,
                    null,
                    command.OperationId is null ? null : failureResponse);
            }

            var responseJson = command.ResponseFactory(equipment);
            ValidateResponseJson(responseJson);
            if (command.OperationId is not null)
            {
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    command.UserId,
                    LockOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    responseJson,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new PlayerEquipmentLockResult(
                PlayerEquipmentLockStatus.Completed,
                equipment,
                responseJson);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public async Task<PlayerEquipmentSaleResult> SellAsync(
        PlayerEquipmentSaleCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentSalePolicy.Validate(command);
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            PostgresPlayerOperationClaim? operation = null;
            if (command.OperationId is not null)
            {
                operation = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    command.UserId,
                    SaleOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
            }

            await PostgresPlayerAssetLock.AcquireAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            if (!await LockAuthorizedPlayerAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.AccessToken,
                    command.SessionId,
                    command.DeviceUuid,
                    cancellationToken))
            {
                await transaction.RollbackAsync(cancellationToken);
                return new PlayerEquipmentSaleResult(
                    PlayerEquipmentSaleStatus.Unauthorized,
                    null,
                    null);
            }

            if (operation is not null)
            {
                switch (operation.Status)
                {
                    case PostgresPlayerOperationClaimStatus.Replayed:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentSaleResult(
                            PlayerEquipmentSaleStatus.Replayed,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Failed
                        when PlayerEquipmentSalePolicy.TryGetFailureStatus(
                            operation.ErrorCode,
                            out var failureStatus):
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentSaleResult(
                            failureStatus,
                            null,
                            operation.ResponseJson);
                    case PostgresPlayerOperationClaimStatus.Conflict:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentSaleResult(
                            PlayerEquipmentSaleStatus.Conflict,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.InProgress:
                        await transaction.CommitAsync(cancellationToken);
                        return new PlayerEquipmentSaleResult(
                            PlayerEquipmentSaleStatus.OperationInProgress,
                            null,
                            null);
                    case PostgresPlayerOperationClaimStatus.Started:
                        break;
                    default:
                        throw new InvalidOperationException(
                            "The equipment sale operation claim has an invalid state.");
                }
            }
            else
            {
                var replay = await FindTransportReplayAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.RequestFingerprint,
                    command.RequestedAtUtc,
                    cancellationToken);
                if (replay is not null)
                {
                    await transaction.CommitAsync(cancellationToken);
                    return new PlayerEquipmentSaleResult(
                        PlayerEquipmentSaleStatus.Replayed,
                        null,
                        replay);
                }
            }

            var selected = await LockSaleEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                command.AuthIds,
                cancellationToken);
            if (selected.Count != command.AuthIds.Count)
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.NotOwned,
                    cancellationToken);
            }

            if (selected.Any(equipment =>
                    equipment.WarehouseId is not null))
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.InWarehouse,
                    cancellationToken);
            }

            if (selected.Any(equipment =>
                    equipment.Status == PlayerEquipmentLockPolicy.LockedStatus))
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.Locked,
                    cancellationToken);
            }

            if (selected.Any(equipment => !PlayerEquipmentSalePolicy.IsSaleableState(equipment)))
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.UnsupportedState,
                    cancellationToken);
            }

            var prices = selected
                .Select(equipment => command.PriceResolver(equipment.EquipmentId))
                .ToArray();
            if (prices.Any(price => price is null ||
                    !PlayerEquipmentSalePolicy.IsSupported(price)))
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.UnsupportedEquipment,
                    cancellationToken);
            }

            if (await AnyEquipmentIsEquippedAsync(
                    connection,
                    transaction,
                    command.UserId,
                    command.AuthIds,
                    command.RequestedAtUtc,
                    cancellationToken))
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.Equipped,
                    cancellationToken);
            }

            var growthRequests = command.GrowthEquipments;
            var growthPrices = growthRequests
                .Select(item => command.PriceResolver(item.EquipmentId))
                .ToArray();
            if (growthPrices.Any(price => price is null ||
                    !PlayerEquipmentSalePolicy.IsSupportedGrowth(price)))
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.UnsupportedGrowthEquipment,
                    cancellationToken);
            }

            // 余额在同一事务里 FOR UPDATE 锁住再核对。ApplyMutations 自己也会挡住负
            // 余额，但那条路径抛 InvalidOperationException（对客户端就是 500 空白框），
            // 所以数量不足要在这里先落成一个带中文提示的正常失败。
            var lockedGrowth = await ReadGrowthEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken,
                growthRequests.Select(item => item.EquipmentId).ToArray());
            if (growthRequests.Any(requested =>
                    (lockedGrowth.SingleOrDefault(item =>
                        item.EquipmentId == requested.EquipmentId)?.Num ?? 0) < requested.Num))
            {
                return await FinishSaleFailureAsync(
                    connection,
                    transaction,
                    command,
                    PlayerEquipmentSaleStatus.InsufficientGrowthEquipment,
                    cancellationToken);
            }

            var growthLines = growthRequests
                .Zip(growthPrices, (requested, price) =>
                {
                    var beforeNum = lockedGrowth
                        .Single(item => item.EquipmentId == requested.EquipmentId)
                        .Num;
                    return new PlayerEquipmentSaleGrowthLine(
                        requested.EquipmentId,
                        beforeNum,
                        requested.Num,
                        beforeNum - requested.Num,
                        checked((long)price!.SaleOrdinaryCoin * requested.Num));
                })
                .ToArray();
            var totalOrdinaryCoin = prices.Aggregate(
                0L,
                (total, price) => checked(total + price!.SaleOrdinaryCoin));
            totalOrdinaryCoin = growthLines.Aggregate(
                totalOrdinaryCoin,
                (total, line) => checked(total + line.OrdinaryCoin));
            var saleId = Guid.NewGuid();
            var soldAtUtc = command.RequestedAtUtc.ToUniversalTime();
            var activeEquipments = await ReadEquipmentsAsync(
                connection,
                transaction,
                command.UserId,
                cancellationToken);
            var soldAuthIds = command.AuthIds.ToHashSet();
            var remaining = activeEquipments
                .Where(equipment => !soldAuthIds.Contains(equipment.AuthId))
                .ToArray();
            var beforeAssets = await assetStore.ReadInTransactionAsync(
                connection,
                transaction,
                command.UserId,
                lockForUpdate: true,
                cancellationToken);
            // 发金币和扣素材放进同一组 mutation，因此共用一个幂等键、一条事务，
            // 不存在「钱发了素材没扣」或反过来的中间状态。
            var mutations = new List<PlayerAssetMutation>(growthLines.Length + 1)
            {
                new(
                    PlayerEquipmentSalePolicy.OrdinaryCoinAssortmentType,
                    PlayerEquipmentSalePolicy.OrdinaryCoinAssetId,
                    totalOrdinaryCoin)
            };
            mutations.AddRange(growthLines.Select(line => new PlayerAssetMutation(
                PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                line.EquipmentId,
                -line.SoldNum)));
            // Ordinary bronze/silver/gold mirrors award 1/2/10 points per instance.
            // Growth materials are settled separately and never generate this currency.
            var mikujiPoint = prices.Sum(price =>
                (long)PlayerEquipmentSalePolicy.MikujiPointForMirror(price!.EquipmentType, price.Rarity));
            if (mikujiPoint > 0)
                mutations.Add(new(PlayerAssetPolicy.DustAssortmentType, 0, mikujiPoint));
            // The sale order retains the quoted price. The receipt and ledger use the net credit.
            var afterAssets = PlayerAssetPolicy.ApplyMutations(beforeAssets, PlayerAssetPolicy.SaleMutations(beforeAssets, mutations));
            var settlement = new PlayerEquipmentSaleSettlement(
                saleId,
                command.UserId,
                selected,
                remaining,
                totalOrdinaryCoin,
                beforeAssets,
                afterAssets,
                soldAtUtc)
            {
                SoldGrowthEquipments = growthLines,
                MikujiPoint = mikujiPoint,
                // 响应体在资产事务提交之前就要生成，所以余额取自刚算出的 afterAssets
                // 而不是回查数据库——回查这时还是旧值。
                RemainingGrowthEquipments = afterAssets.GrowthEquipments
                    .OrderBy(balance => balance.EquipmentId)
                    .Select(balance => new PlayerGrowthEquipmentRecord(
                        checked((int)balance.EquipmentId),
                        balance.Amount))
                    .ToArray()
            };
            var responseJson = command.ResponseFactory(settlement);
            responseJson = await PostgresEquipmentPresetStore.RemoveEquipmentAsync(
                connection, transaction, command.UserId, command.AuthIds, responseJson, cancellationToken);
            ValidateResponseJson(responseJson, "Equipment sale");

            var assetOperationKey = PlayerEquipmentSalePolicy.BuildAssetOperationKey(saleId);
            var assetResult = await assetStore.TransactInTransactionAsync(
                connection,
                transaction,
                new PlayerAssetTransactionCommand(
                    command.UserId,
                    assetOperationKey,
                    command.RequestFingerprint,
                    PlayerEquipmentSalePolicy.SourceKind,
                    // 纯成长素材出售没有任何实例 ID，取第一条素材的装备 ID 当来源，
                    // 否则这里会在空数组上索引越界。
                    command.AuthIds.Count > 0
                        ? command.AuthIds[0]
                        : growthLines[0].EquipmentId,
                    mutations,
                    responseJson,
                    soldAtUtc),
                cancellationToken);
            if (assetResult.Status != PlayerAssetTransactionStatus.Completed ||
                !AssetBalancesEqual(assetResult.BeforeAssets, beforeAssets) ||
                !AssetBalancesEqual(assetResult.AfterAssets, afterAssets))
            {
                throw new InvalidOperationException(
                    "The equipment sale asset transaction did not complete exactly once.");
            }

            await InsertSaleOrderAsync(
                connection,
                transaction,
                command,
                settlement,
                assetOperationKey,
                responseJson,
                cancellationToken);
            await MarkSoldAsync(
                connection,
                transaction,
                command.UserId,
                selected
                    .Zip(prices, (equipment, price) =>
                        (equipment.AuthId, price!.SaleOrdinaryCoin))
                    .ToArray(),
                saleId,
                soldAtUtc,
                cancellationToken);
            if (command.OperationId is not null)
            {
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    command.UserId,
                    SaleOperationRoute,
                    command.OperationId,
                    command.RequestFingerprint,
                    responseJson,
                    soldAtUtc,
                    cancellationToken);
            }

            await transaction.CommitAsync(cancellationToken);
            return new PlayerEquipmentSaleResult(
                PlayerEquipmentSaleStatus.Completed,
                settlement,
                responseJson);
        }
        catch
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    internal static async Task<PlayerEquipmentRecord> InsertAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int equipmentId,
        DateTimeOffset gotAtUtc,
        CancellationToken cancellationToken)
    {
        var count = await PostgresEquipmentPresentbox.CountBackpackAsync(connection, transaction, userId, cancellationToken);
        const string sql =
            """
            INSERT INTO player_equipments
                (user_id, equipment_id, status, level, exp, extended_count, got_at, updated_at)
            VALUES
                (@user_id, @equipment_id, 0, 1, 0, 0, @got_at, @got_at)
            RETURNING auth_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("equipment_id", equipmentId);
        command.Parameters.AddWithValue("got_at", gotAtUtc);
        var authId = Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken));
        if (count >= LostFlag.Server.Configuration.NativeHoldingCapGameSettingsProjectionPolicy.MaxNumEquipment)
        {
            await PostgresEquipmentPresentbox.HoldAsync(connection,transaction,userId,authId,equipmentId,gotAtUtc,cancellationToken);
            return new PlayerEquipmentRecord(authId,equipmentId,0,1,0,0,gotAtUtc,1);
        }
        return new PlayerEquipmentRecord(authId, equipmentId, 0, 1, 0, 0, gotAtUtc);
    }

    private static async Task<PlayerEquipmentRecord?> UpdateLockAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentLockCommand command,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_equipments
            SET status = @status,
                updated_at = CASE
                    WHEN status = @status THEN updated_at
                    ELSE @updated_at
                END
            WHERE user_id = @user_id
              AND auth_id = @auth_id
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NULL
            RETURNING auth_id, equipment_id, status, level, exp,
                      extended_count, got_at;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("status", PlayerEquipmentLockPolicy.ToStatus(command.IsLocked));
        update.Parameters.AddWithValue("updated_at", command.RequestedAtUtc.ToUniversalTime());
        update.Parameters.AddWithValue("user_id", command.UserId);
        update.Parameters.AddWithValue("auth_id", command.AuthId);
        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new PlayerEquipmentRecord(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetFieldValue<DateTimeOffset>(6));
    }

    private static Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentLockCommand command,
        CancellationToken cancellationToken) =>
        LockAuthorizedPlayerAsync(
            connection,
            transaction,
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            cancellationToken);

    private static async Task<bool> LockAuthorizedPlayerAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string accessToken,
        string sessionId,
        string deviceUuid,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT 1
            FROM players
            WHERE user_id = @user_id
              AND access_token = @access_token
              AND session_id = @session_id
              AND device_uuid = @device_uuid
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("access_token", accessToken);
        query.Parameters.AddWithValue("session_id", sessionId);
        query.Parameters.AddWithValue("device_uuid", deviceUuid);
        return await query.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private static async Task<IReadOnlyList<PlayerEquipmentRecord>> LockSaleEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT auth_id, equipment_id, status, level, exp, extended_count, got_at,
                   warehouse_id
            FROM player_equipments
            WHERE user_id = @user_id
              AND auth_id = ANY(@auth_ids)
              AND sold_at IS NULL
              AND consumed_at IS NULL
            ORDER BY auth_id
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await ReadEquipmentRowsAsync(reader, cancellationToken);
    }

    private static Task<IReadOnlyList<PlayerEquipmentRecord>> LockEnhancementEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        CancellationToken cancellationToken) =>
        LockSaleEquipmentsAsync(
            connection,
            transaction,
            userId,
            authIds,
            cancellationToken);

    private static async Task<PlayerEquipmentRecord> UpdateEnhancementTargetAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int authId,
        EquipmentEnhancementRule rule,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_equipments
            SET level = @after_level,
                exp = @after_exp,
                updated_at = @updated_at
            WHERE user_id = @user_id
              AND auth_id = @auth_id
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NULL
              AND level = @before_level
              AND exp = @before_exp
              AND extended_count = @extended_count
            RETURNING auth_id, equipment_id, status, level, exp,
                      extended_count, got_at;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("after_level", rule.AfterLevel);
        update.Parameters.AddWithValue("after_exp", rule.AfterExp);
        update.Parameters.AddWithValue("updated_at", updatedAtUtc);
        update.Parameters.AddWithValue("user_id", userId);
        update.Parameters.AddWithValue("auth_id", authId);
        update.Parameters.AddWithValue("before_level", rule.BeforeLevel);
        update.Parameters.AddWithValue("before_exp", rule.BeforeExp);
        update.Parameters.AddWithValue("extended_count", rule.ExtendedCount);
        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "The equipment enhancement target changed during settlement.");
        }

        return new PlayerEquipmentRecord(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetFieldValue<DateTimeOffset>(6));
    }

    private static async Task<PlayerEquipmentRecord> UpdateExtensionTargetAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int authId,
        PlayerEquipmentRecord beforeTarget,
        EquipmentExtensionRule rule,
        DateTimeOffset updatedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_equipments
            SET extended_count = @after_extended_count,
                updated_at = @updated_at
            WHERE user_id = @user_id
              AND auth_id = @auth_id
              AND equipment_id = @equipment_id
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NULL
              AND level = @before_level
              AND exp = @before_exp
              AND extended_count = @before_extended_count
            RETURNING auth_id, equipment_id, status, level, exp,
                      extended_count, got_at;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("after_extended_count", rule.AfterExtendedCount);
        update.Parameters.AddWithValue("updated_at", updatedAtUtc);
        update.Parameters.AddWithValue("user_id", userId);
        update.Parameters.AddWithValue("auth_id", authId);
        update.Parameters.AddWithValue("equipment_id", beforeTarget.EquipmentId);
        update.Parameters.AddWithValue("before_level", beforeTarget.Level);
        update.Parameters.AddWithValue("before_exp", beforeTarget.Exp);
        update.Parameters.AddWithValue(
            "before_extended_count",
            beforeTarget.ExtendedCount);
        await using var reader = await update.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                "The equipment extension target changed during settlement.");
        }

        return new PlayerEquipmentRecord(
            reader.GetInt32(0),
            reader.GetInt32(1),
            reader.GetInt32(2),
            reader.GetInt32(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetFieldValue<DateTimeOffset>(6));
    }

    internal static async Task<IReadOnlyList<PlayerEquipmentRecord>> ReadEquipmentsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT auth_id, equipment_id, status, level, exp, extended_count, got_at
            FROM player_equipments
            WHERE user_id = @user_id
              AND sold_at IS NULL
              AND consumed_at IS NULL
              AND warehouse_id IS NULL
            ORDER BY auth_id;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        return await ReadEquipmentRowsAsync(reader, cancellationToken);
    }

    private static async Task<IReadOnlyList<PlayerGrowthEquipmentRecord>>
        ReadGrowthEquipmentsAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction? transaction,
            long userId,
            bool lockForUpdate,
            CancellationToken cancellationToken,
            IReadOnlyList<int>? equipmentIds = null)
    {
        if (equipmentIds is { Count: 0 })
        {
            return [];
        }

        var sql =
            """
            SELECT asset_id::INTEGER, amount::INTEGER
            FROM player_asset_balances
            WHERE user_id = @user_id
              AND assortment_type = @assortment_type
            """ +
            (equipmentIds is null ? string.Empty : "  AND asset_id = ANY(@equipment_ids)\n") +
            "\nORDER BY asset_id" +
            (lockForUpdate ? "\nFOR UPDATE;" : ";");
        await using var query = transaction is null
            ? new NpgsqlCommand(sql, connection)
            : new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue(
            "assortment_type",
            PlayerAssetPolicy.GrowthEquipmentAssortmentType);
        if (equipmentIds is not null)
        {
            query.Parameters.AddWithValue(
                "equipment_ids",
                equipmentIds.Select(equipmentId => (long)equipmentId).ToArray());
        }

        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var result = new List<PlayerGrowthEquipmentRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PlayerGrowthEquipmentRecord(
                reader.GetInt32(0),
                reader.GetInt32(1)));
        }

        return result;
    }

    private static async Task<IReadOnlyList<PlayerEquipmentRecord>> ReadEquipmentRowsAsync(
        NpgsqlDataReader reader,
        CancellationToken cancellationToken)
    {
        var result = new List<PlayerEquipmentRecord>();
        while (await reader.ReadAsync(cancellationToken))
        {
            result.Add(new PlayerEquipmentRecord(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetInt32(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.GetInt32(5),
                reader.GetFieldValue<DateTimeOffset>(6),
                reader.FieldCount > 7 && !reader.IsDBNull(7)
                    ? reader.GetInt32(7)
                    : null));
        }

        return result;
    }

    private static async Task<bool> IsEquipmentInWarehouseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int authId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT EXISTS (
                SELECT 1
                FROM player_equipments
                WHERE user_id = @user_id
                  AND auth_id = @auth_id
                  AND sold_at IS NULL
                  AND consumed_at IS NULL
                  AND warehouse_id = 1);
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_id", authId);
        return (bool)(await query.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Warehouse membership query returned no value."));
    }

    private static async Task<bool> AnyEquipmentIsEquippedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<int> authIds,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var sql = $"SELECT {PostgresEquipmentUsageGuard.ExistsForAny()};";
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_ids", authIds.ToArray());
        PostgresEquipmentUsageGuard.BindTime(query, now);
        return (bool)(await query.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("Equipment usage query returned no value."));
    }

    private static async Task MarkSoldAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        IReadOnlyList<(int AuthId, int SaleOrdinaryCoin)> saleLines,
        Guid saleId,
        DateTimeOffset soldAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            UPDATE player_equipments
            SET sold_at = @sold_at,
                sale_id = @sale_id,
                sold_ordinary_coin = sale_line.sale_ordinary_coin,
                updated_at = @sold_at
            FROM unnest(@auth_ids, @sale_prices)
                AS sale_line(auth_id, sale_ordinary_coin)
            WHERE user_id = @user_id
              AND player_equipments.auth_id = sale_line.auth_id
              AND sold_at IS NULL
              AND consumed_at IS NULL;
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("sold_at", soldAtUtc);
        update.Parameters.AddWithValue("sale_id", saleId);
        update.Parameters.AddWithValue("user_id", userId);
        update.Parameters.AddWithValue("auth_ids", saleLines.Select(line => line.AuthId).ToArray());
        update.Parameters.AddWithValue(
            "sale_prices",
            saleLines.Select(line => line.SaleOrdinaryCoin).ToArray());
        if (await update.ExecuteNonQueryAsync(cancellationToken) != saleLines.Count)
        {
            throw new InvalidOperationException(
                "The selected equipment set changed while it was being sold.");
        }
    }

    private static async Task<string?> FindTransportReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT response_json
            FROM equipment_sale_orders
            WHERE user_id = @user_id
              AND operation_id IS NULL
              AND request_fingerprint = @request_fingerprint
              AND requested_at <= @requested_at + @replay_window
              AND replay_until >= @requested_at
            ORDER BY requested_at DESC, sale_id
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue("requested_at", requestedAtUtc.ToUniversalTime());
        query.Parameters.AddWithValue(
            "replay_window",
            PlayerEquipmentSalePolicy.TransportReplayWindow);
        return await query.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<string?> FindEnhancementTransportReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string legacySql =
            """
            SELECT response_json
            FROM equipment_enhancement_orders
            WHERE user_id = @user_id
              AND operation_id IS NULL
              AND request_fingerprint = @request_fingerprint
              AND requested_at <= @requested_at + @replay_window
              AND replay_until >= @requested_at
            ORDER BY requested_at DESC, enhancement_id
            LIMIT 1
            FOR UPDATE;
            """;
        await using var legacyQuery = new NpgsqlCommand(
            legacySql,
            connection,
            transaction);
        legacyQuery.Parameters.AddWithValue("user_id", userId);
        legacyQuery.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        legacyQuery.Parameters.AddWithValue(
            "requested_at",
            requestedAtUtc.ToUniversalTime());
        legacyQuery.Parameters.AddWithValue(
            "replay_window",
            PlayerEquipmentEnhancementPolicy.TransportReplayWindow);
        var legacyReplay = await legacyQuery.ExecuteScalarAsync(cancellationToken) as string;
        if (legacyReplay is not null)
        {
            return legacyReplay;
        }

        const string v2Sql =
            """
            SELECT response_json
            FROM equipment_enhancement_v2_orders
            WHERE user_id = @user_id
              AND operation_id IS NULL
              AND request_fingerprint = @request_fingerprint
              AND completed_at <= @requested_at + @replay_window
              AND replay_until >= @requested_at
            ORDER BY completed_at DESC, enhancement_id
            LIMIT 1
            FOR UPDATE;
            """;
        await using var v2Query = new NpgsqlCommand(v2Sql, connection, transaction);
        v2Query.Parameters.AddWithValue("user_id", userId);
        v2Query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        v2Query.Parameters.AddWithValue(
            "requested_at",
            requestedAtUtc.ToUniversalTime());
        v2Query.Parameters.AddWithValue(
            "replay_window",
            PlayerEquipmentEnhancementPolicy.TransportReplayWindow);
        return await v2Query.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task<string?> FindExtensionTransportReplayAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        string requestFingerprint,
        DateTimeOffset requestedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT response_json
            FROM equipment_extension_orders
            WHERE user_id = @user_id
              AND operation_id IS NULL
              AND request_fingerprint = @request_fingerprint
              AND completed_at <= @requested_at + @replay_window
              AND replay_until >= @requested_at
            ORDER BY completed_at DESC, extension_id
            LIMIT 1
            FOR UPDATE;
            """;
        await using var query = new NpgsqlCommand(sql, connection, transaction);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        query.Parameters.AddWithValue(
            "requested_at",
            requestedAtUtc.ToUniversalTime());
        query.Parameters.AddWithValue(
            "replay_window",
            PlayerEquipmentExtensionPolicy.TransportReplayWindow);
        return await query.ExecuteScalarAsync(cancellationToken) as string;
    }

    private static async Task InsertSaleOrderAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentSaleCommand command,
        PlayerEquipmentSaleSettlement settlement,
        string assetOperationKey,
        string responseJson,
        CancellationToken cancellationToken,
        string? bulkPreviewToken = null)
    {
        const string sql =
            """
            INSERT INTO equipment_sale_orders
                (sale_id, user_id, operation_id, request_fingerprint,
                 rule_revision, auth_ids_json, growth_equipment_json,
                 total_ordinary_coin,
                 asset_operation_key, response_json, requested_at,
                 replay_until, completed_at, bulk_preview_token)
            VALUES
                (@sale_id, @user_id, @operation_id, @request_fingerprint,
                 @rule_revision, @auth_ids_json, @growth_equipment_json,
                 @total_ordinary_coin,
                 @asset_operation_key, @response_json, @requested_at,
                 @replay_until, @completed_at, @bulk_preview_token);
            """;
        var requestedAtUtc = command.RequestedAtUtc.ToUniversalTime();
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("sale_id", settlement.SaleId);
        insert.Parameters.Add("bulk_preview_token", NpgsqlDbType.Text).Value = (object?)bulkPreviewToken ?? DBNull.Value;
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.Add("operation_id", NpgsqlDbType.Text).Value =
            (object?)command.OperationId ?? DBNull.Value;
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue(
            "rule_revision",
            PlayerEquipmentSalePolicy.LocalRuleRevision);
        insert.Parameters.Add("auth_ids_json", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(command.AuthIds);
        insert.Parameters.Add("growth_equipment_json", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(settlement.SoldGrowthEquipments
                .Select(line => new
                {
                    equipment_id = line.EquipmentId,
                    num = line.SoldNum,
                    ordinary_coin = line.OrdinaryCoin
                })
                .ToArray());
        insert.Parameters.AddWithValue("total_ordinary_coin", settlement.TotalOrdinaryCoin);
        insert.Parameters.AddWithValue("asset_operation_key", assetOperationKey);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("requested_at", requestedAtUtc);
        insert.Parameters.AddWithValue(
            "replay_until",
            requestedAtUtc + PlayerEquipmentSalePolicy.TransportReplayWindow);
        insert.Parameters.AddWithValue("completed_at", settlement.SoldAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("The equipment sale order was not stored.");
        }
    }

    private static async Task InsertEnhancementV2OrderAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentEnhancementCommand command,
        PlayerEquipmentEnhancementSettlement settlement,
        string responseJson,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO equipment_enhancement_v2_orders
                (enhancement_id, user_id, operation_id, request_fingerprint,
                 growth_asset_operation_key, rule_revision, catalog_revision,
                 base_auth_id, target_equipment_id,
                 material_auth_ids_json, material_count, growth_material_count,
                 before_level, before_exp, before_extended_count,
                 after_level, after_exp, after_extended_count,
                 level_cap, cap_exp, offered_exp, applied_exp, overflow_exp,
                 response_json, requested_at, replay_until, completed_at)
            VALUES
                (@enhancement_id, @user_id, @operation_id, @request_fingerprint,
                 @growth_asset_operation_key, @rule_revision, @catalog_revision,
                 @base_auth_id, @target_equipment_id,
                 @material_auth_ids_json, @material_count, @growth_material_count,
                 @before_level, @before_exp, @before_extended_count,
                 @after_level, @after_exp, @after_extended_count,
                 @level_cap, @cap_exp, @offered_exp, @applied_exp, @overflow_exp,
                 @response_json, @requested_at, @replay_until, @completed_at);
            """;
        var requestedAtUtc = command.RequestedAtUtc.ToUniversalTime();
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("enhancement_id", settlement.EnhancementId);
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.Add("operation_id", NpgsqlDbType.Text).Value =
            (object?)command.OperationId ?? DBNull.Value;
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.Add("growth_asset_operation_key", NpgsqlDbType.Text).Value =
            (object?)settlement.GrowthAssetOperationKey ?? DBNull.Value;
        insert.Parameters.AddWithValue(
            "rule_revision",
            PlayerEquipmentEnhancementPolicy.LocalRuleRevision);
        insert.Parameters.AddWithValue("catalog_revision", settlement.Rule.Revision);
        insert.Parameters.AddWithValue("base_auth_id", command.BaseAuthId);
        insert.Parameters.AddWithValue(
            "target_equipment_id",
            settlement.BeforeTarget.EquipmentId);
        insert.Parameters.Add("material_auth_ids_json", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(command.MaterialAuthIds);
        insert.Parameters.AddWithValue("material_count", settlement.Materials.Count);
        insert.Parameters.AddWithValue(
            "growth_material_count",
            settlement.GrowthMaterials.Sum(material => (long)material.ConsumedNum));
        insert.Parameters.AddWithValue("before_level", settlement.BeforeTarget.Level);
        insert.Parameters.AddWithValue("before_exp", settlement.BeforeTarget.Exp);
        insert.Parameters.AddWithValue(
            "before_extended_count",
            settlement.BeforeTarget.ExtendedCount);
        insert.Parameters.AddWithValue("after_level", settlement.AfterTarget.Level);
        insert.Parameters.AddWithValue("after_exp", settlement.AfterTarget.Exp);
        insert.Parameters.AddWithValue(
            "after_extended_count",
            settlement.AfterTarget.ExtendedCount);
        insert.Parameters.AddWithValue("level_cap", settlement.Rule.LevelCap);
        insert.Parameters.AddWithValue("cap_exp", settlement.Rule.CapExp);
        insert.Parameters.AddWithValue("offered_exp", settlement.Rule.OfferedExp);
        insert.Parameters.AddWithValue("applied_exp", settlement.Rule.AppliedExp);
        insert.Parameters.AddWithValue("overflow_exp", settlement.Rule.OverflowExp);
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue("requested_at", requestedAtUtc);
        insert.Parameters.AddWithValue(
            "replay_until",
            settlement.CompletedAtUtc +
            PlayerEquipmentEnhancementPolicy.TransportReplayWindow);
        insert.Parameters.AddWithValue("completed_at", settlement.CompletedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The equipment enhancement order was not stored.");
        }
    }

    private static async Task InsertEnhancementV2MaterialsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentEnhancementSettlement settlement,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO equipment_enhancement_v2_order_materials
                (enhancement_id, user_id, material_index, material_auth_id,
                 material_equipment_id, material_exp, before_level,
                 before_exp, before_extended_count)
            VALUES
                (@enhancement_id, @user_id, @material_index, @material_auth_id,
                 @material_equipment_id, @material_exp, @before_level,
                 @before_exp, @before_extended_count);
            """;
        for (var index = 0; index < settlement.Materials.Count; index++)
        {
            var material = settlement.Materials[index];
            await using var insert = new NpgsqlCommand(sql, connection, transaction);
            insert.Parameters.AddWithValue("enhancement_id", settlement.EnhancementId);
            insert.Parameters.AddWithValue("user_id", settlement.UserId);
            insert.Parameters.AddWithValue("material_index", index + 1);
            insert.Parameters.AddWithValue("material_auth_id", material.Equipment.AuthId);
            insert.Parameters.AddWithValue(
                "material_equipment_id",
                material.Equipment.EquipmentId);
            insert.Parameters.AddWithValue("material_exp", material.MaterialExp);
            insert.Parameters.AddWithValue("before_level", material.Equipment.Level);
            insert.Parameters.AddWithValue("before_exp", material.Equipment.Exp);
            insert.Parameters.AddWithValue(
                "before_extended_count",
                material.Equipment.ExtendedCount);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "An equipment enhancement material line was not stored.");
            }
        }
    }

    private static async Task InsertEnhancementV2GrowthMaterialsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentEnhancementSettlement settlement,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO equipment_enhancement_v2_order_growth_materials
                (enhancement_id, user_id, material_index, assortment_type,
                 equipment_id, before_num, consumed_num, after_num, material_exp)
            VALUES
                (@enhancement_id, @user_id, @material_index, @assortment_type,
                 @equipment_id, @before_num, @consumed_num, @after_num, @material_exp);
            """;
        for (var index = 0; index < settlement.GrowthMaterials.Count; index++)
        {
            var material = settlement.GrowthMaterials[index];
            await using var insert = new NpgsqlCommand(sql, connection, transaction);
            insert.Parameters.AddWithValue("enhancement_id", settlement.EnhancementId);
            insert.Parameters.AddWithValue("user_id", settlement.UserId);
            insert.Parameters.AddWithValue("material_index", index + 1);
            insert.Parameters.AddWithValue(
                "assortment_type",
                PlayerAssetPolicy.GrowthEquipmentAssortmentType);
            insert.Parameters.AddWithValue("equipment_id", material.EquipmentId);
            insert.Parameters.AddWithValue("before_num", material.BeforeNum);
            insert.Parameters.AddWithValue("consumed_num", material.ConsumedNum);
            insert.Parameters.AddWithValue("after_num", material.AfterNum);
            insert.Parameters.AddWithValue("material_exp", material.MaterialExp);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "An equipment enhancement growth material line was not stored.");
            }
        }
    }

    private static async Task InsertExtensionOrderAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentExtensionCommand command,
        PlayerEquipmentExtensionSettlement settlement,
        string responseJson,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO equipment_extension_orders
                (extension_id, user_id, operation_id, growth_asset_operation_key,
                 request_fingerprint,
                 rule_revision, catalog_revision, base_auth_id, target_equipment_id,
                 before_level, before_exp, before_extended_count,
                 after_level, after_exp, after_extended_count,
                 before_level_cap, after_level_cap,
                 required_material_count, required_growth_material_count,
                 normal_material_count, growth_material_count, gold_cost,
                 step_requirements_json, response_json, requested_at,
                 replay_until, completed_at)
            VALUES
                (@extension_id, @user_id, @operation_id, @growth_asset_operation_key,
                 @request_fingerprint,
                 @rule_revision, @catalog_revision, @base_auth_id, @target_equipment_id,
                 @before_level, @before_exp, @before_extended_count,
                 @after_level, @after_exp, @after_extended_count,
                 @before_level_cap, @after_level_cap,
                 @required_material_count, @required_growth_material_count,
                 @normal_material_count, @growth_material_count, @gold_cost,
                 @step_requirements_json, @response_json, @requested_at,
                 @replay_until, @completed_at);
            """;
        await using var insert = new NpgsqlCommand(sql, connection, transaction);
        insert.Parameters.AddWithValue("extension_id", settlement.ExtensionId);
        insert.Parameters.AddWithValue("user_id", command.UserId);
        insert.Parameters.Add("operation_id", NpgsqlDbType.Text).Value =
            (object?)command.OperationId ?? DBNull.Value;
        insert.Parameters.Add("growth_asset_operation_key", NpgsqlDbType.Text).Value =
            (object?)settlement.GrowthAssetOperationKey ?? DBNull.Value;
        insert.Parameters.AddWithValue("request_fingerprint", command.RequestFingerprint);
        insert.Parameters.AddWithValue(
            "rule_revision",
            PlayerEquipmentExtensionPolicy.LocalRuleRevision);
        insert.Parameters.AddWithValue("catalog_revision", settlement.Rule.CatalogRevision);
        insert.Parameters.AddWithValue("base_auth_id", command.BaseAuthId);
        insert.Parameters.AddWithValue(
            "target_equipment_id",
            settlement.BeforeTarget.EquipmentId);
        insert.Parameters.AddWithValue("before_level", settlement.BeforeTarget.Level);
        insert.Parameters.AddWithValue("before_exp", settlement.BeforeTarget.Exp);
        insert.Parameters.AddWithValue(
            "before_extended_count",
            settlement.BeforeTarget.ExtendedCount);
        insert.Parameters.AddWithValue("after_level", settlement.AfterTarget.Level);
        insert.Parameters.AddWithValue("after_exp", settlement.AfterTarget.Exp);
        insert.Parameters.AddWithValue(
            "after_extended_count",
            settlement.AfterTarget.ExtendedCount);
        insert.Parameters.AddWithValue(
            "before_level_cap",
            settlement.Rule.BeforeLevelCap);
        insert.Parameters.AddWithValue(
            "after_level_cap",
            settlement.Rule.AfterLevelCap);
        insert.Parameters.AddWithValue(
            "required_material_count",
            settlement.Rule.RequiredMaterialCount);
        insert.Parameters.AddWithValue(
            "required_growth_material_count",
            settlement.Rule.RequiredGrowthMaterialCount);
        insert.Parameters.AddWithValue(
            "normal_material_count",
            settlement.Rule.NormalMaterialCount);
        insert.Parameters.AddWithValue(
            "growth_material_count",
            settlement.Rule.GrowthMaterialCount);
        insert.Parameters.AddWithValue("gold_cost", settlement.Rule.GoldCost);
        insert.Parameters.Add("step_requirements_json", NpgsqlDbType.Jsonb).Value =
            JsonSerializer.Serialize(settlement.Rule.Steps.Select(step => new
            {
                extended_count = step.ExtendedCount,
                level_cap = step.LevelCap,
                material_count = step.MaterialCount,
                growth_material_only = step.GrowthMaterialOnly
            }));
        insert.Parameters.AddWithValue("response_json", responseJson);
        insert.Parameters.AddWithValue(
            "requested_at",
            command.RequestedAtUtc.ToUniversalTime());
        insert.Parameters.AddWithValue(
            "replay_until",
            settlement.CompletedAtUtc +
            PlayerEquipmentExtensionPolicy.TransportReplayWindow);
        insert.Parameters.AddWithValue("completed_at", settlement.CompletedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException(
                "The equipment extension order was not stored.");
        }
    }

    private static async Task InsertExtensionMaterialsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentExtensionSettlement settlement,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO equipment_extension_order_materials
                (extension_id, user_id, material_index, material_auth_id,
                 material_equipment_id, before_level, before_exp,
                 before_extended_count)
            VALUES
                (@extension_id, @user_id, @material_index, @material_auth_id,
                 @material_equipment_id, @before_level, @before_exp,
                 @before_extended_count);
            """;
        for (var index = 0; index < settlement.Materials.Count; index++)
        {
            var material = settlement.Materials[index].Equipment;
            await using var insert = new NpgsqlCommand(sql, connection, transaction);
            insert.Parameters.AddWithValue("extension_id", settlement.ExtensionId);
            insert.Parameters.AddWithValue("user_id", settlement.UserId);
            insert.Parameters.AddWithValue("material_index", index + 1);
            insert.Parameters.AddWithValue("material_auth_id", material.AuthId);
            insert.Parameters.AddWithValue("material_equipment_id", material.EquipmentId);
            insert.Parameters.AddWithValue("before_level", material.Level);
            insert.Parameters.AddWithValue("before_exp", material.Exp);
            insert.Parameters.AddWithValue(
                "before_extended_count",
                material.ExtendedCount);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "An equipment extension material line was not stored.");
            }
        }
    }

    private static async Task InsertExtensionGrowthMaterialsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentExtensionSettlement settlement,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO equipment_extension_order_growth_materials
                (extension_id, user_id, material_index, assortment_type, equipment_id,
                 before_num, consumed_num, after_num)
            VALUES
                (@extension_id, @user_id, @material_index, @assortment_type, @equipment_id,
                 @before_num, @consumed_num, @after_num);
            """;
        for (var index = 0; index < settlement.GrowthMaterials.Count; index++)
        {
            var material = settlement.GrowthMaterials[index];
            await using var insert = new NpgsqlCommand(sql, connection, transaction);
            insert.Parameters.AddWithValue("extension_id", settlement.ExtensionId);
            insert.Parameters.AddWithValue("user_id", settlement.UserId);
            insert.Parameters.AddWithValue("material_index", index + 1);
            insert.Parameters.AddWithValue(
                "assortment_type",
                PlayerAssetPolicy.GrowthEquipmentAssortmentType);
            insert.Parameters.AddWithValue("equipment_id", material.EquipmentId);
            insert.Parameters.AddWithValue("before_num", material.BeforeNum);
            insert.Parameters.AddWithValue("consumed_num", material.ConsumedNum);
            insert.Parameters.AddWithValue("after_num", material.AfterNum);
            if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException(
                    "An equipment extension growth material line was not stored.");
            }
        }
    }

    private static async Task MarkEnhancementMaterialsConsumedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentEnhancementSettlement settlement,
        DateTimeOffset consumedAtUtc,
        CancellationToken cancellationToken)
    {
        var sql =
            $"""
            WITH material_lines AS (
                SELECT *
                FROM unnest(@auth_ids::INTEGER[], @material_indices::INTEGER[])
                    AS requested(auth_id, material_index)
            )
            UPDATE player_equipments AS equipment
            SET consumed_at = @consumed_at,
                consumed_by_enhancement_v2_id = @enhancement_id,
                consumed_by_enhancement_v2_material_index =
                    material_lines.material_index,
                updated_at = @consumed_at
            FROM material_lines
            WHERE equipment.user_id = @user_id
              AND equipment.auth_id = material_lines.auth_id
              AND equipment.sold_at IS NULL
              AND equipment.consumed_at IS NULL
              AND equipment.consumed_by_enhancement_id IS NULL
              AND equipment.consumed_by_enhancement_v2_id IS NULL
              AND equipment.warehouse_id IS NULL
              AND equipment.status = @unlocked_status
              AND equipment.level > 0
              AND equipment.exp >= 0
              AND equipment.extended_count >= 0
              AND NOT ({PostgresEquipmentUsageGuard.ExistsFor("equipment.auth_id")});
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("consumed_at", consumedAtUtc);
        update.Parameters.AddWithValue("enhancement_id", settlement.EnhancementId);
        PostgresEquipmentUsageGuard.BindTime(update, consumedAtUtc);
        update.Parameters.AddWithValue("user_id", settlement.UserId);
        update.Parameters.AddWithValue(
            "auth_ids",
            settlement.Materials.Select(line => line.Equipment.AuthId).ToArray());
        update.Parameters.AddWithValue(
            "material_indices",
            Enumerable.Range(1, settlement.Materials.Count).ToArray());
        update.Parameters.AddWithValue(
            "unlocked_status",
            PlayerEquipmentLockPolicy.UnlockedStatus);
        if (await update.ExecuteNonQueryAsync(cancellationToken) !=
            settlement.Materials.Count)
        {
            throw new InvalidOperationException(
                "The equipment enhancement materials changed during settlement.");
        }
    }

    private static async Task MarkExtensionMaterialsConsumedAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentExtensionSettlement settlement,
        DateTimeOffset consumedAtUtc,
        CancellationToken cancellationToken)
    {
        if (settlement.Materials.Count == 0)
        {
            return;
        }

        var sql =
            $"""
            WITH material_lines AS (
                SELECT *
                FROM unnest(@auth_ids::INTEGER[], @material_indices::INTEGER[])
                    AS requested(auth_id, material_index)
            )
            UPDATE player_equipments AS equipment
            SET consumed_at = @consumed_at,
                consumed_by_extension_id = @extension_id,
                consumed_by_extension_material_index = material_lines.material_index,
                updated_at = @consumed_at
            FROM material_lines
            WHERE equipment.user_id = @user_id
              AND equipment.auth_id = material_lines.auth_id
              AND equipment.sold_at IS NULL
              AND equipment.consumed_at IS NULL
              AND equipment.consumed_by_enhancement_id IS NULL
              AND equipment.consumed_by_enhancement_v2_id IS NULL
              AND equipment.consumed_by_extension_id IS NULL
              AND equipment.warehouse_id IS NULL
              AND equipment.status = @unlocked_status
              AND equipment.level = 1
              AND equipment.exp = 0
              AND equipment.extended_count = 0
              AND NOT ({PostgresEquipmentUsageGuard.ExistsFor("equipment.auth_id")});
            """;
        await using var update = new NpgsqlCommand(sql, connection, transaction);
        update.Parameters.AddWithValue("consumed_at", consumedAtUtc);
        update.Parameters.AddWithValue("extension_id", settlement.ExtensionId);
        PostgresEquipmentUsageGuard.BindTime(update, consumedAtUtc);
        update.Parameters.AddWithValue("user_id", settlement.UserId);
        update.Parameters.AddWithValue(
            "auth_ids",
            settlement.Materials.Select(line => line.Equipment.AuthId).ToArray());
        update.Parameters.AddWithValue(
            "material_indices",
            Enumerable.Range(1, settlement.Materials.Count).ToArray());
        update.Parameters.AddWithValue(
            "unlocked_status",
            PlayerEquipmentLockPolicy.UnlockedStatus);
        if (await update.ExecuteNonQueryAsync(cancellationToken) !=
            settlement.Materials.Count)
        {
            throw new InvalidOperationException(
                "The equipment extension materials changed during settlement.");
        }
    }

    private static async Task<PlayerEquipmentSaleResult> FinishSaleFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentSaleCommand command,
        PlayerEquipmentSaleStatus status,
        CancellationToken cancellationToken)
    {
        var responseJson = PlayerEquipmentSalePolicy.BuildFailureResponse(status);
        if (command.OperationId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
        }
        else
        {
            var failure = PlayerEquipmentSalePolicy.GetFailure(status);
            await PostgresPlayerOperationStore.FailAsync(
                connection,
                transaction,
                command.UserId,
                SaleOperationRoute,
                command.OperationId,
                command.RequestFingerprint,
                responseJson,
                failure.Code,
                command.RequestedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return new PlayerEquipmentSaleResult(status, null, responseJson);
    }

    private static async Task<PlayerEquipmentEnhancementResult> FinishEnhancementFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentEnhancementCommand command,
        PlayerEquipmentEnhancementStatus status,
        CancellationToken cancellationToken)
    {
        var responseJson = PlayerEquipmentEnhancementPolicy.BuildFailureResponse(status);
        if (command.OperationId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
        }
        else
        {
            var failure = PlayerEquipmentEnhancementPolicy.GetFailure(status);
            await PostgresPlayerOperationStore.FailAsync(
                connection,
                transaction,
                command.UserId,
                EnhancementOperationRoute,
                command.OperationId,
                command.RequestFingerprint,
                responseJson,
                failure.Code,
                command.RequestedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return new PlayerEquipmentEnhancementResult(
            status,
            null,
            responseJson,
            PlayerEquipmentEnhancementPolicy.GetFailure(status).Code);
    }

    private static async Task<PlayerEquipmentExtensionResult> FinishExtensionFailureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        PlayerEquipmentExtensionCommand command,
        PlayerEquipmentExtensionStatus status,
        CancellationToken cancellationToken)
    {
        var responseJson = PlayerEquipmentExtensionPolicy.BuildFailureResponse(status);
        if (command.OperationId is null)
        {
            await transaction.RollbackAsync(cancellationToken);
        }
        else
        {
            var failure = PlayerEquipmentExtensionPolicy.GetFailure(status);
            await PostgresPlayerOperationStore.FailAsync(
                connection,
                transaction,
                command.UserId,
                ExtensionOperationRoute,
                command.OperationId,
                command.RequestFingerprint,
                responseJson,
                failure.Code,
                command.RequestedAtUtc,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        return new PlayerEquipmentExtensionResult(
            status,
            null,
            responseJson,
            PlayerEquipmentExtensionPolicy.GetFailure(status).Code);
    }

    private static bool AssetBalancesEqual(
        PlayerAssetBalances left,
        PlayerAssetBalances right) =>
        left.SkillPoints == right.SkillPoints &&
        left.OrdinaryCoin == right.OrdinaryCoin &&
        left.FreeCoin == right.FreeCoin &&
        left.PaidCoin == right.PaidCoin &&
        left.Dust == right.Dust &&
        left.Items.SequenceEqual(right.Items) &&
        left.GrowthEquipments.SequenceEqual(right.GrowthEquipments);

    private static void ValidateResponseJson(
        string responseJson,
        string operationName = "Equipment lock")
    {
        if (string.IsNullOrWhiteSpace(responseJson))
        {
            throw new InvalidOperationException(
                $"{operationName} produced an empty response snapshot.");
        }

        using var document = JsonDocument.Parse(responseJson);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException(
                $"{operationName} response snapshot must be an object.");
        }
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }
}
