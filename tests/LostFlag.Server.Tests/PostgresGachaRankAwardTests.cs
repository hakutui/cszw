using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaAlphaStoreTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 5)]
    [InlineData(3, 40)]
    public async Task CatalogRankPersistsAndDuplicateCreditsItsRankAmount(int initialRank, int awardAmount)
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync(initialMigrationVersion: 127);
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 900);
        var revision = scope.PoolRevisions.Require(NormalGachaAlphaPolicy.PoolRevision);
        var unit = scope.Catalog.Units.First(unit => unit.BasicRank == initialRank &&
            unit.UnitId is not (101 or 201 or 2101 or 2201) &&
            revision.Prizes.Any(prize => prize.AnyType == 2102 && prize.AnyId == unit.CharacterVariationId));
        var now = DateTimeOffset.UtcNow;
        var first = await scope.Store.SettleAsync(Command(player.UserId, "rank-first", [unit.UnitId],
            now, _ => "{\"first\":true}"), CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, first.Status);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Unit, Assert.Single(first.Settlement!.PrizeAcquisitions).Kind);
        Assert.Equal(initialRank, await scope.CountAsync(
            $"SELECT unit_rank::bigint FROM player_units WHERE user_id=@user_id AND unit_id={unit.UnitId};", player.UserId));

        var command = Command(player.UserId, "rank-duplicate", [unit.UnitId], now.AddSeconds(1),
            _ => "{\"duplicate\":true}");
        var duplicate = await scope.Store.SettleAsync(command, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, duplicate.Status);
        Assert.Equal(awardAmount, Assert.Single(duplicate.Settlement!.PrizeAcquisitions).AwardAmount);
        Assert.Equal(awardAmount, duplicate.Settlement.AfterAssets.Items.Single(
            item => item.ItemId == UnitRankUpCatalog.CommonMaterialItemId).Amount);
        Assert.Equal(awardAmount, await scope.CountAsync(
            "SELECT award_amount::bigint FROM normal_gacha_alpha_prize_ledger WHERE user_id=@user_id AND prize_kind='duplicate_segment';",
            player.UserId));
        var replay = await scope.Store.SettleAsync(command, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal(duplicate.ResponseJson, replay.ResponseJson);
        Assert.Equal(2, await scope.CountAsync(
            "SELECT count(*) FROM normal_gacha_alpha_prize_ledger WHERE user_id=@user_id;", player.UserId));

        await using var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        foreach (var (kind, amount) in new[] { ("duplicate_segment", 2), ("unit", 5) })
        {
            await using var invalid = new NpgsqlCommand(
                "UPDATE normal_gacha_alpha_prize_ledger SET award_amount=@amount WHERE user_id=@user_id AND prize_kind=@kind;",
                connection);
            invalid.Parameters.AddWithValue("amount", amount);
            invalid.Parameters.AddWithValue("user_id", player.UserId);
            invalid.Parameters.AddWithValue("kind", kind);
            var error = await Assert.ThrowsAsync<PostgresException>(() => invalid.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
            Assert.Equal("normal_gacha_alpha_prize_ledger_award_amount_check", error.ConstraintName);
        }
    }
}
