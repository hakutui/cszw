using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Configuration;

/// <summary>
/// A local fixed-NPC fallback for low-population deployments. It is opt-in
/// and represented as a compatibility player, not as an official account.
/// </summary>
public sealed class MercenaryOptions
{
    public const string SectionName = "Mercenary";

    // Legacy configuration key now enables an eight-hour rolling cooldown.
    // Active expeditions and per-battle resource restrictions remain independent.
    public bool EnableDailyBorrowLimit { get; init; } = true;

    public bool EnableFixedNpc { get; init; }

    /// <summary>
    /// Limits the local fallback to a current, publishable activity release.
    /// It is opt-in so existing non-event restoration profiles retain their
    /// fixed-NPC behavior.
    /// </summary>
    public bool RequireActivePublishedEvent { get; init; }

    [Range(1, int.MaxValue)]
    public int FixedNpcUserId { get; init; } = 900000001;

    [Range(1, int.MaxValue)]
    public int FixedNpcId { get; init; } = 900000001;

    [Range(1, int.MaxValue)]
    public int FixedNpcAuthId { get; init; } = 900000001;

    [Range(1, int.MaxValue)]
    public int FixedNpcUnitId { get; init; } = 101;

    [Required]
    public int[] FixedNpcEquipmentAuthIds { get; init; } = [0, 0, 0, 0];

    public bool HasValidFixedNpc() =>
        FixedNpcUserId > 0 &&
        FixedNpcId > 0 &&
        FixedNpcAuthId > 0 &&
        FixedNpcUnitId > 0 &&
        (FixedNpcEquipmentAuthIds is null ||
         FixedNpcEquipmentAuthIds.Length >= 4) &&
        (FixedNpcEquipmentAuthIds is null ||
         FixedNpcEquipmentAuthIds.All(id => id >= 0));

    public bool IsFixedNpcAvailableFor(EventDefinition? activeEvent) =>
        EnableFixedNpc &&
        (!RequireActivePublishedEvent ||
         (activeEvent is not null &&
          EventReleasePolicy.IsPublishable(activeEvent.EventGroupId)));

    public JsonObject BuildResponse()
    {
        var equipmentAuthIds = (FixedNpcEquipmentAuthIds ?? [])
            .Concat([0, 0, 0, 0])
            .Take(4)
            .ToArray();

        return new JsonObject
        {
            ["user_id"] = FixedNpcUserId.ToString(CultureInfo.InvariantCulture),
            ["mercenary_id"] = FixedNpcId.ToString(CultureInfo.InvariantCulture),
            ["auth_id"] = FixedNpcAuthId.ToString(CultureInfo.InvariantCulture),
            ["unit_id"] = FixedNpcUnitId.ToString(CultureInfo.InvariantCulture),
            ["equipment_auth_id_1"] = equipmentAuthIds[0].ToString(CultureInfo.InvariantCulture),
            ["equipment_auth_id_2"] = equipmentAuthIds[1].ToString(CultureInfo.InvariantCulture),
            ["equipment_auth_id_3"] = equipmentAuthIds[2].ToString(CultureInfo.InvariantCulture),
            ["equipment_auth_id_4"] = equipmentAuthIds[3].ToString(CultureInfo.InvariantCulture)
        };
    }
}
