using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresExpeditionBatchAcceptEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OldDispatchReplayAfterRedispatchKeepsCurrentTeamAndReceiptImmutable(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new OfflineClock(DateTimeOffset.UtcNow);
        using var factory = scope.Factory(builder =>
        {
            Enable(builder);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        var auth = (int)LostFlag.Server.Storage.PermanentExpeditionPolicy.ResolveAuthId(session.Id);
        var original = Body([(auth, 1)], Deck(1, 101));
        Ok(protocol, session, await Batch(protocol, prefix, session, original, "old-run"));
        var receipt = await scope.ScalarAsync("SELECT hashtextextended(response_json,0) FROM player_expedition_batch_accepts WHERE user_id=@user_id AND operation_key='explicit:old-run'", session.Id);
        clock.Advance(TimeSpan.FromHours(3));
        Ok(protocol, session, await Post(protocol, prefix, session, "expedition/finish_auto",
            new() { ["auth_ids"] = new JsonArray(auth) }));
        var second = Ok(protocol, session, await Batch(protocol, prefix, session,
            Body([(auth, 2)], Deck(2, 201)), "new-run"));
        var ledger = await LedgerCount(scope, session);
        var replay = Ok(protocol, session, await Batch(protocol, prefix, session, original, "old-run"));
        Assert.True(JsonNode.DeepEquals(second["user_expedition_requests"], replay["user_expedition_requests"]));
        Assert.True(JsonNode.DeepEquals(second["user_expedition_decks"], replay["user_expedition_decks"]));
        Assert.Equal("201", replay["user_expedition_decks"]![0]!["positions"]![0]!["unit_id"]!.ToString());
        Assert.Equal(1, await RunningCount(scope, session));
        Assert.Equal(ledger, await LedgerCount(scope, session));
        Assert.Equal(receipt, await scope.ScalarAsync("SELECT hashtextextended(response_json,0) FROM player_expedition_batch_accepts WHERE user_id=@user_id AND operation_key='explicit:old-run'", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OfflineDispatchReplayAcrossCompatibilityClockChangeKeepsRealRemainingTime(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new OfflineClock(DateTimeOffset.UtcNow);
        SupportTestSession session;
        var input = Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 201));
        long deadline;
        long receipt;
        using (var factory = scope.Factory(b => Configure(b, "2030-05-06T12:00:00+09:00")))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await Prepare(scope, session);
            var sent = await Batch(protocol, prefix, session, input, "offline-dispatch");
            AssertRemaining(protocol, session, sent, 10800);
            deadline = await scope.ScalarAsync("SELECT EXTRACT(EPOCH FROM end_at)::bigint FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", session.Id, A);
            receipt = await scope.ScalarAsync("SELECT hashtextextended(response_json,0) FROM player_expedition_batch_accepts WHERE user_id=@user_id AND operation_key='explicit:offline-dispatch'", session.Id);
        }

        // No requests or background ticking while the player is offline.
        clock.Advance(TimeSpan.FromHours(1));
        using (var factory = scope.Factory(b => Configure(b, "2030-06-06T12:00:00+09:00")))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            // Login preload must already expose elapsed offline time, before listing trips.
            AssertRemaining(protocol, session, await Post(protocol, prefix, session, "user/preload", new()), 7200);
            AssertRemaining(protocol, session, await Batch(protocol, prefix, session, input, "offline-dispatch"), 7200);
            AssertRemaining(protocol, session, await Batch(protocol, prefix, session, input), 7200);
            Assert.Equal(deadline, await scope.ScalarAsync("SELECT EXTRACT(EPOCH FROM end_at)::bigint FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", session.Id, A));
            Assert.Equal(receipt, await scope.ScalarAsync("SELECT hashtextextended(response_json,0) FROM player_expedition_batch_accepts WHERE user_id=@user_id AND operation_key='explicit:offline-dispatch'", session.Id));
            Assert.Equal(0, await LedgerCount(scope, session));
        }

        clock.Advance(TimeSpan.FromHours(2));
        using (var factory = scope.Factory(b => Configure(b, "2030-07-06T12:00:00+09:00")))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            var claim = new JsonObject { ["auth_ids"] = new JsonArray(A, B) };
            var first = Ok(protocol, session, await Post(protocol, prefix, session, "expedition/finish_auto", claim, "offline-finish"));
            var ledger = await LedgerCount(scope, session);
            Assert.True(ledger > 0);
            var replay = Ok(protocol, session, await Post(protocol, prefix, session, "expedition/finish_auto", claim, "offline-finish"));
            Assert.True(JsonNode.DeepEquals(first["reward"], replay["reward"]));
            Assert.Equal(ledger, await LedgerCount(scope, session));
            Assert.Equal(0, await RunningCount(scope, session));
        }

        void Configure(IWebHostBuilder builder, string compatibility)
        {
            Enable(builder);
            builder.UseSetting("LostFlag:CompatibilityServerTime", compatibility);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        }
    }

    private static void AssertRemaining(ProtocolTestClient protocol, SupportTestSession session,
        ProtocolHttpResponse response, int seconds)
    {
        var body = Ok(protocol, session, response);
        var now = DateTime.ParseExact(response.Envelope["header"]!["server_time"]!.ToString(),
            ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
        var rows = body["user_expedition_requests"]!.AsArray()
            .Where(n => n?["auth_id"]?.ToString() is "1000000001" or "1000000002").ToArray();
        Assert.Equal(2, rows.Length);
        foreach (var row in rows)
        {
            Assert.Equal("30", row!["status"]!.ToString());
            var end = DateTime.ParseExact(row["end_time"]!.ToString(), ProtocolCodec.ServerTimeFormat,
                CultureInfo.InvariantCulture);
            Assert.InRange((end - now).TotalSeconds, seconds - 1, seconds + 1);
        }
    }

    private sealed class OfflineClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan elapsed) => current += elapsed;
    }
}
