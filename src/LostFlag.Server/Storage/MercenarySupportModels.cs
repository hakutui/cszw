using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed record MercenarySupportSelection(
    int MercenaryId, int UnitId, IReadOnlyList<PlayerDeckEquipmentRecord> Equipments);

internal sealed record MercenarySupportRecord(
    int MercenaryId, int AuthId, int UnitId, IReadOnlyList<PlayerDeckEquipmentRecord> Equipments);

internal sealed record MercenarySupportCommand(
    FriendSession Session, IReadOnlyList<MercenarySupportSelection> Selections,
    string OperationId, string RequestFingerprint, DateTimeOffset RequestedAtUtc);

internal enum MercenarySupportStatus
{
    Completed, Replayed, Unauthorized, Conflict, InvalidSelection,
    UnitNotOwned, EquipmentNotOwned, EquipmentInWarehouse, EquipmentSlotLocked
}

internal sealed record MercenarySupportResult(
    MercenarySupportStatus Status, string? ResponseJson = null,
    MercenarySupportSlotRejection? SlotRejection = null);

// Numeric evidence from the locked unit row and the first rejected nonzero gear.
// Never carries a session, operation id, raw request or response data.
internal sealed record MercenarySupportSlotRejection(
    long UserId, int MercenaryId, int UnitId, int UnitRank, int AllowedSlotCount,
    int EquipmentSlot, int EquipmentAuthId);

internal interface IMercenarySupportStore
{
    // Null is unauthorized; an empty list means this player has not assigned supports.
    Task<IReadOnlyList<MercenarySupportRecord>?> ReadAsync(
        FriendSession session, CancellationToken cancellationToken);
    Task<MercenarySupportResult> SaveAsync(
        MercenarySupportCommand command, Func<IReadOnlyList<MercenarySupportRecord>, string> responseFactory,
        CancellationToken cancellationToken);
}

internal static class MercenarySupportPolicy
{
    public const string Revision = "mercenary-support-selection-local/v1";
    public const string Route = "mercenary/start";
    public const int SlotCount = 3;

    public static bool TryNormalize(
        IReadOnlyList<MercenarySupportSelection> selections,
        out IReadOnlyList<MercenarySupportSelection> normalized)
    {
        normalized = [];
        if (selections is null || selections.Count > SlotCount) return false;
        var slots = new HashSet<int>();
        var units = new HashSet<int>();
        var equipmentIds = new HashSet<int>();
        var result = new List<MercenarySupportSelection>();
        foreach (var selection in selections)
        {
            if (selection is null || selection.MercenaryId is < 1 or > SlotCount ||
                !slots.Add(selection.MercenaryId) || selection.UnitId < 0 ||
                selection.Equipments is null || selection.Equipments.Count > 4)
                return false;
            var gearSlots = new HashSet<int>();
            var gears = new List<PlayerDeckEquipmentRecord>();
            foreach (var gear in selection.Equipments)
            {
                if (gear is null || gear.Slot is < 1 or > 4 || gear.AuthId < 0 || !gearSlots.Add(gear.Slot))
                    return false;
                if (gear.AuthId == 0) continue;
                if (selection.UnitId == 0 || !equipmentIds.Add(gear.AuthId)) return false;
                gears.Add(gear);
            }
            if (selection.UnitId == 0) continue;
            if (!units.Add(selection.UnitId)) return false;
            result.Add(selection with { Equipments = gears.OrderBy(gear => gear.Slot).ToArray() });
        }
        normalized = result.OrderBy(selection => selection.MercenaryId).ToArray();
        return true;
    }

    public static string Fingerprint(IReadOnlyList<MercenarySupportSelection> normalized) =>
        JsonSemanticFingerprint.Compute(new JsonObject
        {
            ["revision"] = Revision,
            ["user_mercenaries"] = new JsonArray(normalized.Select(selection => new JsonObject
            {
                ["mercenary_id"] = selection.MercenaryId,
                ["unit_id"] = selection.UnitId,
                ["equipments"] = new JsonArray(selection.Equipments.Select(gear => new JsonObject
                {
                    ["slot"] = gear.Slot, ["auth_id"] = gear.AuthId
                }).ToArray())
            }).ToArray())
        });
}
