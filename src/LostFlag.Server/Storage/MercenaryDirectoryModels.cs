namespace LostFlag.Server.Storage;

// Owner data for the native friend mercenary response; never an ownership grant to the viewer.
internal sealed record MercenaryEquipmentSnapshot(int Slot, PlayerEquipmentRecord Equipment);

internal sealed record MercenaryUnitSnapshot(
    long OwnerUserId, int MercenaryId, int AuthId, PlayerUnitRecord Unit,
    IReadOnlyList<PlayerUnitSkillRecord> Skills, IReadOnlyList<MercenaryEquipmentSnapshot> Equipments);

internal sealed record MercenaryDirectoryEntry(
    FriendPublicUser Owner, IReadOnlyList<MercenaryUnitSnapshot> Supports);

internal sealed record ExpeditionMercenaryUse(long OwnerUserId, int MercenaryId, int AuthId);

internal sealed record MercenaryDirectorySnapshot(
    bool Authorized, IReadOnlyList<MercenaryDirectoryEntry> Entries)
{
    public IReadOnlyList<MercenaryUseCount> UseCounts { get; init; } = [];
    public IReadOnlyList<ExpeditionMercenaryUse> ExpeditionUses { get; init; } = [];
}

internal interface IMercenaryDirectoryStore
{
    Task<MercenaryDirectorySnapshot> ReadAsync(FriendSession session, CancellationToken cancellationToken);
    Task<MercenaryDirectorySnapshot> ReadOwnersAsync(FriendSession session, IReadOnlyList<long> ownerIds, CancellationToken cancellationToken);
}

internal static class MercenaryDirectoryPolicy
{
    public const string Revision = "mercenary-directory-local/v1";
}
