namespace LostFlag.Server.Storage;

internal sealed class EmptyPlayerEquipmentReader(
    IInMemoryPlayerSessionGate sessionGate) :
    IPlayerEquipmentLockStore,
    IPlayerEquipmentSaleStore,
    IPlayerEquipmentEnhancementStore,
    IPlayerEquipmentExtensionStore,
    IPlayerEquipmentWarehouseStore
{
    public Task<IReadOnlyList<PlayerEquipmentRecord>> GetEquipmentsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<PlayerEquipmentRecord>>([]);
    }

    public Task<PlayerEquipmentLockResult> SetLockAsync(
        PlayerEquipmentLockCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentLockPolicy.Validate(command);
        cancellationToken.ThrowIfCancellationRequested();
        return sessionGate.ExecuteAuthorizedAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            _ => new PlayerEquipmentLockResult(
                PlayerEquipmentLockStatus.NotOwned,
                null,
                null),
            () => new PlayerEquipmentLockResult(
                PlayerEquipmentLockStatus.Unauthorized,
                null,
                null),
            cancellationToken);
    }

    public Task<PlayerEquipmentSaleResult> SellAsync(
        PlayerEquipmentSaleCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentSalePolicy.Validate(command);
        cancellationToken.ThrowIfCancellationRequested();
        return sessionGate.ExecuteAuthorizedAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            _ => new PlayerEquipmentSaleResult(
                PlayerEquipmentSaleStatus.NotOwned,
                null,
                PlayerEquipmentSalePolicy.BuildFailureResponse(
                    PlayerEquipmentSaleStatus.NotOwned)),
            () => new PlayerEquipmentSaleResult(
                PlayerEquipmentSaleStatus.Unauthorized,
                null,
                null),
            cancellationToken);
    }

    public Task<PlayerEquipmentEnhancementResult> EnhanceAsync(
        PlayerEquipmentEnhancementCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentEnhancementPolicy.Validate(command);
        cancellationToken.ThrowIfCancellationRequested();
        return sessionGate.ExecuteAuthorizedAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            _ => new PlayerEquipmentEnhancementResult(
                PlayerEquipmentEnhancementStatus.NotOwned,
                null,
                PlayerEquipmentEnhancementPolicy.BuildFailureResponse(
                    PlayerEquipmentEnhancementStatus.NotOwned)),
            () => new PlayerEquipmentEnhancementResult(
                PlayerEquipmentEnhancementStatus.Unauthorized,
                null,
                null),
            cancellationToken);
    }

    public Task<IReadOnlyList<PlayerGrowthEquipmentRecord>> GetGrowthEquipmentsAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<PlayerGrowthEquipmentRecord>>([]);
    }

    public Task<PlayerEquipmentExtensionResult> ExtendAsync(
        PlayerEquipmentExtensionCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentExtensionPolicy.Validate(command);
        cancellationToken.ThrowIfCancellationRequested();
        return sessionGate.ExecuteAuthorizedAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            _ => new PlayerEquipmentExtensionResult(
                PlayerEquipmentExtensionStatus.NotOwned,
                null,
                PlayerEquipmentExtensionPolicy.BuildFailureResponse(
                    PlayerEquipmentExtensionStatus.NotOwned)),
            () => new PlayerEquipmentExtensionResult(
                PlayerEquipmentExtensionStatus.Unauthorized,
                null,
                null),
            cancellationToken);
    }

    public Task<IReadOnlyList<PlayerEquipmentRecord>> GetWarehouseEquipmentsAsync(
        long userId,
        int warehouseId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<PlayerEquipmentRecord>>([]);
    }

    public Task<PlayerEquipmentWarehouseResult> MoveAsync(
        PlayerEquipmentWarehouseCommand command,
        CancellationToken cancellationToken)
    {
        PlayerEquipmentWarehousePolicy.Validate(command);
        cancellationToken.ThrowIfCancellationRequested();
        return sessionGate.ExecuteAuthorizedAsync(
            command.UserId,
            command.AccessToken,
            command.SessionId,
            command.DeviceUuid,
            _ => new PlayerEquipmentWarehouseResult(
                PlayerEquipmentWarehouseStatus.PersistenceUnavailable,
                null),
            () => new PlayerEquipmentWarehouseResult(
                PlayerEquipmentWarehouseStatus.Unauthorized,
                null),
            cancellationToken);
    }
}
