using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private async Task<JsonObject> FreezeRaidContributionAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, int raidId, JsonArray decks, DateTimeOffset now, CancellationToken ct)
    {
        var mirrors = new Dictionary<int, int>();
        await using (var query = new NpgsqlCommand("SELECT auth_id,equipment_id FROM player_equipments WHERE user_id=@user AND sold_at IS NULL AND consumed_at IS NULL;", c, t))
        {
            query.Parameters.AddWithValue("user", user);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) mirrors.Add(reader.GetInt32(0), reader.GetInt32(1));
        }
        var p = Publication();
        var window = p.EnforceWindow && p.EnableRaidMonthlyCalendar ? RaidCalendar.Window(p, raidId) : null;
        var catalog = services.GetRequiredService<RaidContributionCatalog>();
        var result = new JsonObject();
        foreach (var deck in decks.OfType<JsonObject>())
        {
            var units = new List<int>(); var equipment = new List<int>();
            foreach (var position in deck["positions"]!.AsArray().OfType<JsonObject>())
            {
                if (position["mercenary"]?["mercenary_info"] is JsonObject guest)
                {
                    units.Add(Number(guest, "unit_id"));
                    equipment.AddRange(guest["equipments"]?.AsArray().OfType<JsonObject>().Select(g => Number(g, "equipment_id")) ?? []);
                }
                else if (Number(position, "unit_id") > 0)
                {
                    units.Add(Number(position, "unit_id"));
                    equipment.AddRange(position["equipments"]!.AsArray().OfType<JsonObject>()
                        .Where(g => Number(g, "auth_id") > 0).Select(g => mirrors[Number(g, "auth_id")]));
                }
            }
            result[Number(deck, "deck_id").ToString(System.Globalization.CultureInfo.InvariantCulture)] = catalog.Bonus(raidId, units, equipment, window, now);
        }
        return result;
    }
}
