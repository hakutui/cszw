using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class ExpeditionItemUseStoreTests
{

    private static async Task AssertCompletionItemDebitsAsync(PostgresScope scope, long userId, long expectedCount)
    {
        await using var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT COUNT(*), COUNT(*) FILTER (WHERE assortment_type=2201 AND asset_id=14000002 AND delta=-1)
            FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition_item_use';
            """, connection);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(expectedCount, reader.GetInt64(0));
        Assert.Equal(expectedCount, reader.GetInt64(1));
    }
}
