using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal static class ShopPurchaseResponseCompatibility
{
    public static async Task RefreshStaminaAsync(JsonObject response, NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, DateTimeOffset responseNow, CancellationToken ct)
    {
        if (response["user_status"] is not JsonObject status) return;
        var player = await PostgresPlayerStore.ReadInTransactionAsync(connection, transaction, userId, ct);
        if (player is null) return;
        await using var command = new NpgsqlCommand("""
            SELECT max_stamina,current_stamina,reserved_stamina,updated_at
            FROM player_battle_stamina WHERE user_id=@user;
            """, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return;
        var recovery = StaminaNaturalRecoveryPolicy.Settle(reader.GetInt32(1), reader.GetInt32(0),
            reader.GetFieldValue<DateTimeOffset>(3), DateTimeOffset.UtcNow);
        var stamina = new BattleStaminaState(reader.GetInt32(0), recovery.Stamina, reader.GetInt32(2),
            recovery.RecoveryElapsedSeconds);
        var current = PlayerProtocolProjection.BuildUserStatus(player, responseNow, stamina: stamina);
        foreach (var key in new[] { "stamina", "max_stamina", "stamina_last_recovery_time", "stamina_full_recovery_time" })
            status[key] = current[key]!.DeepClone();
    }

    public static JsonObject EnsureShopItem(JsonObject response)
    {
        // Native 7.4.0 BuyConfirmWindow.Complete first selects the category's
        // name, then unconditionally reads shop_item.sale_any_type (0x21908c4).
        // Keep the category-specific slot and supply its common item projection
        // for this shared completion path, including persisted older receipts.
        if (response["shop_item"] is null &&
            (response["event_item"] ?? response["daily_item"]) is JsonObject item)
        {
            response["shop_item"] = item.DeepClone();
        }

        return response;
    }
}
