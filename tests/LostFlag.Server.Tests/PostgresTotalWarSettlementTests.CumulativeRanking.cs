using System.Reflection;
using System.Text.Json.Nodes;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Fact]
    public async Task CumulativeRankingIncludesPriorPhasesAndExcludesFuturePhases()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var first = await SeedPlayerAsync(scope, 61995);
        var second = await SeedPlayerAsync(scope, 61996);
        await scope.ExecuteAsync($"""
            INSERT INTO totalwar_ranking_totals(user_id,totalwar_id,phase,score,updated_at)
            VALUES({first.UserId},5,1,10,NOW()),({first.UserId},5,2,30,NOW()),({first.UserId},5,3,100,NOW()),
                ({second.UserId},5,1,20,NOW()),({second.UserId},5,2,1,NOW()),({second.UserId},5,3,1,NOW());
            INSERT INTO totalwar_ranking_best(user_id,totalwar_id,phase,include_prior,score,completed_at)
            SELECT user_id,5,phase,true,1,NOW() FROM (VALUES({first.UserId}),({second.UserId})) u(user_id)
            CROSS JOIN generate_series(1,3) phase;
            """, first.UserId);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var method = typeof(LostFlag.Server.Application.SpecializedGameplayFlowService).GetMethod(
            "ReadTotalWarRankingAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        foreach (var phase in new[] { 1, 2, 3 })
        {
            var body = new JsonObject { ["event_phase"] = phase, ["rank_top"] = 1,
                ["rank_bottom"] = 10, ["is_self_record"] = 1 };
            var response = await (Task<JsonObject>)method.Invoke(fixture.Flow, new object[]
                { connection, transaction, first.UserId, 5, "totalwar_total_score_ranking_list", body, CancellationToken.None })!;
            var records = response["total_score_ranking"]!["records"]!.AsArray();
            Assert.Equal(2, records.Count);
            var record = records.Single(r => r!["user_id"]!.ToString() == first.UserId.ToString())!;
            Assert.Equal(new[] { "10", "40", "140" }[phase - 1], record["score"]!["chunk_12_1"]!.ToString());
            Assert.Equal(phase == 1 ? "2" : "1", record["rank"]!.ToString());
        }
    }
}
