using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPresentboxProjectionTests
{
    [Fact]
    public async Task DrawingProjectionFailureRollsBackReceiveAndSameOperationCanRetry()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var user = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var now = PresentboxPolicy.TruncateToProtocolSecond(DateTimeOffset.UtcNow);
        await PostgresExpeditionCapacityTests.SeedFor(scope, 6, user.Id, now);
        // The first launch drawing was retired; use an active drawing so this
        // test reaches the transactional projection rather than retirement.
        await scope.ExecuteAsync("UPDATE player_expeditions SET drawing_item_id=13000002 WHERE user_id=@user_id;", user.Id);
        var inbox = factory.Services.GetRequiredService<IPresentboxStore>();
        var gift = (await inbox.ListAsync(user.Id, 0, false, "projection-fault", now, default)).Items[0];
        await factory.Services.GetRequiredService<IExpeditionStore>().DiscardAsync(
            new(user.Id, 1100000001, false, now, "projection-space", _ => "{}"), default);
        var command = new PresentboxReceiveCommand(user.Id, [gift.SlotId], now, now,
            "projection-receive", "projection-receive")
        {
            ExpeditionResponseFactory = _ => throw new InvalidOperationException("forced drawing projection failure")
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => inbox.ReceiveAsync(command, default));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_presents WHERE user_id=@user_id AND released_at IS NOT NULL", user.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='projection-receive'", user.Id));
        Assert.Contains((await inbox.ListAsync(user.Id, 0, false, "projection-after-fault", now, default)).Items,
            item => item.SlotId == gift.SlotId);

        command = command with
        {
            ExpeditionResponseFactory = states => new JsonArray(states.Select(state =>
                (JsonNode?)JsonValue.Create(state.AuthId.ToString())).ToArray())
        };
        var received = await inbox.ReceiveAsync(command, default);
        var response = JsonNode.Parse(received.ResponseJson!)!.AsObject();
        Assert.Equal(PresentboxReceiveStatus.Completed, received.Status);
        Assert.Null(response["__refresh_expedition_requests"]);
        Assert.Contains(response["user_expedition_requests"]!.AsArray(), id => id!.ToString() == gift.SourceId.ToString());
        var replay = await inbox.ReceiveAsync(command, default);
        Assert.Equal(PresentboxReceiveStatus.Replayed, replay.Status);
        Assert.Equal(received.PendingCount, replay.PendingCount);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_presents WHERE user_id=@user_id AND released_at IS NOT NULL", user.Id));
    }

}
