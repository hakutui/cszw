using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class RescueFlowService
{
    private static long[] RuinRescueDirectoryOwners(JsonObject snapshot) =>
        snapshot["mercenary_owner_ids"] is JsonArray ids
            ? ids.Select(node => long.Parse(node!.ToString(), CultureInfo.InvariantCulture)).ToArray()
            : (snapshot["mercenary_snapshots"] as JsonArray ?? new JsonArray())
                .Select(node => node!.Deserialize<MercenaryUnitSnapshot>()!.OwnerUserId).Distinct().Order().ToArray();

    private static async Task<long[]> ReadRuinRescueDirectoryOwnersAsync(NpgsqlConnection c, NpgsqlTransaction t,
        RequestRow request, CancellationToken ct)
    {
        var snapshot = await ReadRequesterSnapshotAsync(c, t, request.AuthId, ct);
        return snapshot["ruin_info"] is JsonObject ? RuinRescueDirectoryOwners(snapshot) : [];
    }

    private async Task RefreshRuinRescueMercenariesAsync(NpgsqlConnection c, NpgsqlTransaction t,
        RequestRow request, JsonObject snapshot, DateTimeOffset protocolNow, CancellationToken ct)
    {
        var frozen = (snapshot["mercenary_snapshots"] as JsonArray ?? new JsonArray())
            .Select(node => node!.Deserialize<MercenaryUnitSnapshot>()!).ToArray();
        // Keep the publication's lender set, including lenders whose slot was
        // temporarily removed. Refresh identities only when the helper opens
        // the list; never silently substitute the saved battle selection.
        var owners = RuinRescueDirectoryOwners(snapshot);
        var current = await PostgresMercenaryDirectoryStore.ReadRescueOwnersAsync(c, t, request.RequesterUserId,
            owners, services!.GetRequiredService<AlphaPlayableUnitCatalog>(), ct);
        var mercenaries = new JsonArray();
        var typed = snapshot["mercenary_snapshots"]?.DeepClone().AsArray() ?? new JsonArray();
        var unavailable = new HashSet<(long Owner,int Slot)>();
        if (configuration.GetValue("Mercenary:EnableDailyBorrowLimit", true))
        {
            // The native rescue response consumes only mercenaries, not the
            // ordinary directory's use-info cache. Omit blocked choices using
            // the same requester/owner/slot and clock as the start reservation.
            await using var command = new NpgsqlCommand("""
                SELECT DISTINCT u.owner_user_id,u.mercenary_id FROM mercenary_gameplay_uses u
                WHERE u.mode='ruin' AND u.borrower_user_id=@user AND u.owner_user_id=ANY(@owners)
                  AND (u.settled_at>@cutoff OR EXISTS(SELECT 1 FROM player_ruin_battles b
                      WHERE b.ticket_id=u.battle_id AND b.user_id=u.borrower_user_id AND b.completed_at IS NULL));
                """, c, t);
            command.Parameters.AddWithValue("user", request.RequesterUserId);
            command.Parameters.AddWithValue("owners", owners);
            command.Parameters.AddWithValue("cutoff", RuinExplorationClock.FromProtocol(protocolNow) - MercenaryBorrowCooldownPolicy.Duration);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) unavailable.Add((reader.GetInt64(0),reader.GetInt32(1)));
        }
        foreach (var entry in current)
        foreach (var live in entry.Supports)
        {
            if (unavailable.Contains((live.OwnerUserId,live.MercenaryId))) continue;
            // An unchanged identity retains the stats already shown when the
            // commission was captured. A replacement is captured and displayed
            // before the helper can explicitly select it.
            var captured = frozen.SingleOrDefault(old => old.OwnerUserId == live.OwnerUserId &&
                old.MercenaryId == live.MercenaryId && old.AuthId == live.AuthId && old.Unit.UnitId == live.Unit.UnitId);
            var support = captured ?? live;
            var info = MercenaryDirectoryStrengthProjection.BuildInfo(support,
                services!.GetRequiredService<NativeUnitParameterCalculator>(), services.GetRequiredService<UnitSkillLevelUpCatalog>());
            if (captured is null) typed.Add(JsonSerializer.SerializeToNode(support));
            var mercenary = new JsonObject
            {
                ["user_id"] = support.OwnerUserId.ToString(CultureInfo.InvariantCulture),
                ["mercenary_id"] = support.MercenaryId.ToString(CultureInfo.InvariantCulture),
                ["auth_id"] = support.AuthId.ToString(CultureInfo.InvariantCulture), ["pos"] = "0", ["end_time"] = "",
                ["user_name"] = entry.Owner.UserName,
                ["user_rank"] = entry.Owner.UserRank.ToString(CultureInfo.InvariantCulture),
                ["last_login_desc_order_id"] = (entry.Owner.LastLoginAt?.ToUnixTimeSeconds() ?? 0).ToString(CultureInfo.InvariantCulture),
                ["mercenary_info"] = info, ["original_mercenary_info"] = info.DeepClone()
            };
            mercenaries.Add(mercenary);
        }
        snapshot["mercenaries"] = mercenaries;
        snapshot["mercenary_snapshots"] = typed;
        snapshot["mercenary_owner_ids"] = new JsonArray(owners.Select(owner => (JsonNode)JsonValue.Create(owner)!).ToArray());
        await ExecuteAsync(c, t, "UPDATE player_rescue_requests SET requester_snapshot=@snapshot WHERE auth_id=@auth;",
            ct, ("snapshot", Jsonb(snapshot)), ("auth", request.AuthId));
    }
}
