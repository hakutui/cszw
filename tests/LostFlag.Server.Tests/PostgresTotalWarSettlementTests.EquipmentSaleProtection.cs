using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BulkSaleProtectsRetainedFormationAndOnlyExactEligibleLegacyHistory(bool legacy, bool pascalCase)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var player = await SeedPlayerAsync(scope, 61994);
        var protectedId = checked((int)await scope.ScalarAsync("""
            INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at)
            VALUES(@user_id,11001,NOW(),NOW()) RETURNING auth_id;
            """, player.UserId));
        var freeId = checked((int)await scope.ScalarAsync("""
            INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at)
            VALUES(@user_id,11001,NOW(),NOW()) RETURNING auth_id;
            """, player.UserId));
        var idleId = checked((int)await scope.ScalarAsync("""
            INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at)
            VALUES(@user_id,11001,NOW(),NOW()) RETURNING auth_id;
            """, player.UserId));
        var retained = SaleProtectionDeck(1, legacy ? null : protectedId, pascalCase);
        await SaveSaleProtectionDeck(scope, player.UserId, 42, 50, 1, retained);
        await SaveSaleProtectionDeck(scope, player.UserId, 43, 10, 1, SaleProtectionDeck(1, idleId, false));
        await SaveSaleProtectionDeck(scope, player.UserId, 44, 50, 2, SaleProtectionDeck(1, idleId, false));
        if (legacy)
        {
            // Legacy display JSON omits ownership IDs; only its exact frozen
            // result can map back to the owned equipment in the battle input.
            await SaveSaleProtectionBattle(scope, player.UserId, 1, retained,
                SaleProtectionDeck(1, protectedId, pascalCase), pascalCase);
            var other = retained.DeepClone().AsObject(); other["deck_id"] = 999;
            await SaveSaleProtectionBattle(scope, player.UserId, 1, other,
                SaleProtectionDeck(1, freeId, false), false);
            await SaveSaleProtectionBattle(scope, player.UserId, 3, retained,
                SaleProtectionDeck(1, freeId, false), false);
            await SaveSaleProtectionBattle(scope, player.UserId, 1, retained,
                SaleProtectionDeck(1, freeId, false), false, "retired");
        }
        else
        {
            Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId));
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var store = new PostgresPlayerEquipmentStore(configuration, new PostgresPlayerAssetStore(configuration));
        var command = new PlayerEquipmentBulkSaleCommand(player.UserId, player.AccessToken, player.SessionId,
            player.DeviceUuid, DateTimeOffset.UtcNow, id => new EquipmentEconomyItem(id, 1, 1, 0, 100),
            _ => "{}", "retained-sale");
        var preview = JsonNode.Parse(await store.PreviewBulkSaleAsync(command, [1], CancellationToken.None))!.AsObject();
        Assert.Equal(2, preview["total_equipment_num"]!.GetValue<int>());
        Assert.Equal(1, preview["skipped_in_use_num"]!.GetValue<int>());
        await store.SellBulkAsync(command, preview["preview_token"]!.GetValue<string>(), CancellationToken.None);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NULL;", player.UserId));
        Assert.Equal(protectedId, await scope.ScalarAsync("SELECT auth_id FROM player_equipments WHERE user_id=@user_id AND sold_at IS NULL;", player.UserId));
        Assert.Equal(2, await scope.ScalarAsync("SELECT count(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NOT NULL;", player.UserId));
    }

    private static JsonObject SaleProtectionDeck(int deck, int? auth, bool pascalCase)
    {
        var gear = new JsonObject { ["equipment_id"] = 11001 };
        if (auth is { } id) gear[pascalCase ? "AuthId" : "auth_id"] = id;
        return new JsonObject { ["deck_id"] = deck, ["positions"] = new JsonArray(new JsonObject
            { ["pos"] = 1, ["unit_id"] = 101, ["equipments"] = new JsonArray(gear) }) };
    }

    private static async Task SaveSaleProtectionDeck(MercenarySupportTestScope scope, long user, int stage,
        int status, int type, JsonObject deck)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_totalwar_stages(user_id,totalwar_id,event_phase,stage_id,status,created_at,updated_at)
            VALUES(@user,5,2,@stage,@status,NOW(),NOW());
            INSERT INTO player_totalwar_stage_deck_infos(user_id,totalwar_id,event_phase,stage_id,deck_type,deck_id,deck_json,cleared_at,updated_at)
            VALUES(@user,5,2,@stage,@type,1,@deck,NOW(),NOW());
            """, connection);
        command.Parameters.AddWithValue("user", user); command.Parameters.AddWithValue("stage", stage);
        command.Parameters.AddWithValue("status", status); command.Parameters.AddWithValue("type", type);
        command.Parameters.AddWithValue("deck", NpgsqlDbType.Jsonb, deck.ToJsonString());
        await command.ExecuteNonQueryAsync();
    }

    private static async Task SaveSaleProtectionBattle(MercenarySupportTestScope scope, long user, int phase,
        JsonObject retained, JsonObject input, bool rankingDeck, string outcome = "finished")
    {
        var result = new JsonObject { [rankingDeck ? "ranking_deck" : "stage_deck"] = retained.DeepClone() };
        JsonNode battleDeck = input;
        if (rankingDeck)
        {
            // Historical persisted inputs also use the PascalCase object shape.
            var gear = input["positions"]![0]!["equipments"]!.DeepClone();
            battleDeck = new JsonArray(new JsonObject { ["Positions"] = new JsonArray(new JsonObject
                { ["Equipments"] = gear }) });
        }
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                deck_json,result_json,started_at,updated_at,completed_at,outcome)
            VALUES(@battle,@user,5,@phase,42,1,@deck,@result,NOW()-INTERVAL '1 hour',NOW(),NOW(),@outcome);
            """, connection);
        command.Parameters.AddWithValue("battle", Guid.NewGuid()); command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("phase", phase); command.Parameters.AddWithValue("outcome", outcome);
        command.Parameters.AddWithValue("deck", NpgsqlDbType.Jsonb, battleDeck.ToJsonString());
        command.Parameters.AddWithValue("result", NpgsqlDbType.Jsonb, result.ToJsonString());
        await command.ExecuteNonQueryAsync();
    }
}
