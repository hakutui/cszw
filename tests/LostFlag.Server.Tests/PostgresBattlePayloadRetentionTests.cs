using System.Globalization;
using System.Net;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresQuestBattleSkipIntegrationTests
{
    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task ExpiredPayloadRejectsNativeFinishAndSkipWithoutChangingSettlement(
        string prefix, bool compactTicket)
    {
        await using var scope = await PostgresBattleSkipScope.CreateAsync();
        using var factory = scope.CreateFactory();
        await PublishSkipReleaseAsync(factory.Services);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedClearedStageAsync(userId, 110110101);
        await GrantSkipTicketsAsync(factory.Services, userId, amount: 2);
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        await store.GetStaminaAsync(userId, CancellationToken.None);
        await scope.SetStaminaAsync(userId, currentStamina: 200);
        const string operationId = "expired-skip-payload";
        var body = SkipBody(skipCount: 2);
        var first = await PostSkipAsync(protocol, prefix, session, body, operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var before = await ReadStateAsync(factory.Services, userId);
        var originalTicket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            userId, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None));

        // Simulate both cleaner orders: compacted ticket and a still-live batch reference.
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var sql = "UPDATE ordinary_battle_skip_operations SET response_json=@marker WHERE user_id=@user_id;";
            if (compactTicket)
                sql += "SET LOCAL session_replication_role=replica; UPDATE battle_tickets SET deck_json='[]', " +
                    "combat_snapshot_json=NULL,event_combat_snapshot_json=NULL,drop_snapshot_json=NULL," +
                    "drop_revision=NULL,completed_response_json=@marker WHERE user_id=@user_id; " +
                    "SET LOCAL session_replication_role=origin;";
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("marker", BattleResponseRetentionPolicy.ExpiredResponse);
            await command.ExecuteNonQueryAsync();
            await transaction.CommitAsync();
        }

        var ticket = Assert.IsType<BattleTicketSnapshot>(await store.GetTicketAsync(
            userId, session.SessionId, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.True(ticket.IsCompleted);
        Assert.Equal(originalTicket.TicketId, ticket.TicketId);
        if (compactTicket) Assert.Empty(ticket.Deck);
        var finish = await store.FinishAsync(userId, session.SessionId, ticket.TicketId,
            ticket.CompletedRequestFingerprint!, 7, DateTimeOffset.UtcNow,
            _ => throw new InvalidOperationException("Expired settlement must never run."), CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.AlreadyCompleted, finish.Status);
        Assert.Null(finish.StoredResponseJson);
        var defeat = await store.FinishDefeatAsync(userId, session.SessionId, ticket.TicketId,
            ticket.CompletedRequestFingerprint!, DateTimeOffset.UtcNow,
            _ => throw new InvalidOperationException("Expired defeat must never run."), CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.AlreadyCompleted, defeat.Status);
        Assert.Null(defeat.StoredResponseJson);
        var nativeFinish = await PostFinishAsync(protocol, prefix, session, body);
        Assert.Equal("battle_already_finished", ErrorCode(nativeFinish));
        var skip = await PostSkipAsync(protocol, prefix, session, body, operationId);
        Assert.Equal("battle_already_finished", ErrorCode(skip));
        var conflicting = await PostSkipAsync(protocol, prefix, session, SkipBody(skipCount: 1), operationId);
        Assert.Equal("battle_skip_replay_conflict", ErrorCode(conflicting));
        Assert.Equal(before, await ReadStateAsync(factory.Services, userId));
    }
}
