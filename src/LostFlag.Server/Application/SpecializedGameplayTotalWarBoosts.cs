using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private int TotalWarExtraDropCount(int id, JsonObject deck)
    {
        var positions = deck["positions"]!.AsArray().OfType<JsonObject>()
            .Select(p => p["mercenary"]?["mercenary_info"] as JsonObject ?? p)
            .Where(p => Number(p, "unit_id") > 0).ToArray();
        return services.GetRequiredService<TotalWarEventBoostCatalog>().ExtraDrops(id,
            positions.Select(p => Number(p, "unit_id")),
            positions.SelectMany(p => p["equipments"] is JsonArray gears ? gears.OfType<JsonObject>() : [])
                .Where(g => g["equipment_id"] is not null)
                .Select(g => Number(g, "equipment_id")));
    }

    private async Task<long> ReadTotalWarContributionBoostAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int id, int fields, int extraSlots, IEnumerable<JsonObject> decks, CancellationToken ct)
    {
        var units = new List<int>();
        var equipments = new List<int>();
        await using (var cmd = new NpgsqlCommand("SELECT unit_id FROM player_units WHERE user_id=@user;", c, t))
        {
            cmd.Parameters.AddWithValue("user", user);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) units.Add(reader.GetInt32(0));
        }
        await using (var cmd = new NpgsqlCommand("""
            SELECT equipment_id FROM player_equipments WHERE user_id=@user AND sold_at IS NULL
                AND consumed_at IS NULL AND warehouse_id IS NULL;
            """, c, t))
        {
            cmd.Parameters.AddWithValue("user", user);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) equipments.Add(reader.GetInt32(0));
        }
        var guest = decks.SelectMany(d => d["positions"]!.AsArray()).OfType<JsonObject>()
            .Select(p => p["mercenary"]?["mercenary_info"]).OfType<JsonObject>().SingleOrDefault();
        return services.GetRequiredService<TotalWarEventBoostCatalog>()
            .ContributionBasisPoints(id, units, equipments, fields, extraSlots,
                guest is null ? null : Number(guest, "unit_id"),
                guest?["equipments"]?.AsArray().OfType<JsonObject>().Select(g => Number(g, "equipment_id")));
    }
}
