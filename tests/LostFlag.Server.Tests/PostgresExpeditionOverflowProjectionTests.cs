using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionOverflowProjectionTests
{
    private const long FirstAuthId = 1_000_000_001;

    [Theory]
    [InlineData("/api", true, true)]
    [InlineData("/api", true, false)]
    [InlineData("/api", false, true)]
    [InlineData("/api", false, false)]
    [InlineData("/api0000", true, true)]
    [InlineData("/api0000", true, false)]
    [InlineData("/api0000", false, true)]
    [InlineData("/api0000", false, false)]
    public async Task CompletionWithOverflowSurvivesScreenEntryClaimReplayAndRelogin(
        string prefix, bool permanent, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        JsonObject[] claims;
        long[] selected;
        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await scope.SeedAsync(session.Id);
            for (var offset = 0; offset < 18; offset++)
                await Seed(scope, session.Id, FirstAuthId + offset, offset + 2,
                    offset < 6 ? ExpeditionLifecycleStatus.Discarded : ExpeditionLifecycleStatus.Before);
            selected = [permanent ? session.Id : FirstAuthId + 7, FirstAuthId + 6];
            var offers = Ok(protocol, session, await Post(protocol, prefix, session, "list"));
            Window(offers);
            Assert.All(selected, auth => Request(offers, auth, "20"));
            for (var index = 0; index < selected.Length; index++)
                Window(Ok(protocol, session, await Post(protocol, prefix, session, "accept", new()
                {
                    ["auth_id"] = selected[index], ["deck_id"] = index + 1,
                    ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(index + 1, index == 0 ? 101 : 201))
                })));
            var runs = (await factory.Services.GetRequiredService<IExpeditionStore>()
                .ListAsync(session.Id, clock.Now, CancellationToken.None)).Where(state => selected.Contains(state.AuthId)).ToArray();
            Assert.All(runs, state => Assert.Equal(ExpeditionLifecycleStatus.Running, state.Status));
            await ScreenEntry(protocol, session, selected);
            clock.Now = runs.Max(state => state.EndAtUtc);
            await ScreenEntry(protocol, session, selected, due: true);
            Assert.Equal(2, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=50", session.Id));
            Assert.Equal(0, await Ledger());
            claims = batch
                ? [Ok(protocol, session, await Claim(protocol, session))]
                : [Ok(protocol, session, await Claim(protocol, session, selected[0])),
                   Ok(protocol, session, await Claim(protocol, session, selected[1]))];
            Assert.All(claims, Window);
            if (batch)
            {
                Assert.Equal(2, claims[0]["success_info"]!.AsArray().Count);
                Request(claims[0], selected[1], "50");
            }
            else Request(claims[1], selected[1], "50");
            Assert.Equal(6, await Ledger());
            await Replay(protocol, session);
            await ScreenEntry(protocol, session, [], due: true);
        }
        using (var rebuilt = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(rebuilt.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            await Replay(protocol, session);
            await ScreenEntry(protocol, session, [], due: true);
        }
        Assert.Equal(permanent ? 19 : 18, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id", session.Id));
        Assert.Equal(8, await scope.ScalarAsync(
            "SELECT position FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", session.Id, (int)(FirstAuthId + 6)));
        Assert.Equal(2, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=60", session.Id));

        Task<long> Ledger() => scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", session.Id);
        Task<ProtocolHttpResponse> Claim(ProtocolTestClient p, SupportTestSession s, long? auth = null) =>
            Post(p, prefix, s, batch ? "finish_auto" : "finish", batch
                ? new() { ["auth_ids"] = new JsonArray(selected.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()) }
                : new() { ["auth_id"] = auth });
        async Task Replay(ProtocolTestClient p, SupportTestSession s)
        {
            for (var index = 0; index < claims.Length; index++)
                Assert.True(JsonNode.DeepEquals(claims[index], Ok(p, s, await Claim(p, s, selected[index]))));
            Assert.Equal(6, await Ledger());
        }
        async Task ScreenEntry(ProtocolTestClient p, SupportTestSession s, long[] active, bool due = false)
        {
            foreach (var route in new[] { "user/preload", "user/home", "expedition/list", "expedition/check_expired" })
            {
                var response = await p.PostEncryptedAsync($"{prefix}/{route}", s.Key, new(), s.UserId, s.Token, s.SessionId);
                var body = Ok(p, s, response);
                Window(body);
                foreach (var auth in active)
                {
                    var row = Request(body, auth, "30");
                    Assert.Equal("0", row["is_expired"]!.GetValue<string>());
                    var end = DateTime.ParseExact(row["end_time"]!.GetValue<string>(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    var now = DateTime.ParseExact(response.Envelope["header"]!["server_time"]!.GetValue<string>(), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                    Assert.Equal(due, end <= now);
                }
                if (active.Length == 0)
                    Assert.DoesNotContain(body["user_expedition_requests"]!.AsArray(), row => row!["status"]!.GetValue<string>() is "30" or "50");
            }
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SevenActiveRunsUseTheWholeNativeWindowWithoutProjectingAnEighthPosition(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);

        var running = Enumerable.Range(0, ExpeditionOptions.PermanentRequestSlotCount)
            .Select(offset => FirstAuthId + offset)
            .ToArray();
        foreach (var (authId, position) in running.Select((authId, offset) => (authId, offset + 2)))
            await Seed(scope, session.Id, authId, position, ExpeditionLifecycleStatus.Running);
        var queued = new[] { FirstAuthId + 20, FirstAuthId + 21 };
        await Seed(scope, session.Id, queued[0], 9, ExpeditionLifecycleStatus.Before);
        await Seed(scope, session.Id, queued[1], 10, ExpeditionLifecycleStatus.Before);

        var body = Ok(protocol, session, await Post(protocol, prefix, session, "list"));
        var requests = body["user_expedition_requests"]!.AsArray()
            .Select(node => node!.AsObject())
            .ToArray();

        Assert.Equal(ExpeditionOptions.PermanentRequestSlotCount, requests.Length);
        Assert.Equal(Enumerable.Range(1, ExpeditionOptions.PermanentRequestSlotCount),
            requests.Select(request => ReadInt(request, "position")));
        Assert.Equal(running.Order(), requests.Select(request => ReadLong(request, "auth_id")).Order());
        Assert.DoesNotContain(requests, request => ReadLong(request, "auth_id") == session.Id);
        Assert.DoesNotContain(requests, request => queued.Contains(ReadLong(request, "auth_id")));

        var remapped = Assert.Single(requests, request => ReadLong(request, "auth_id") == running[^1]);
        Assert.Equal(7, ReadInt(remapped, "position"));
        Assert.Equal(8, await scope.ScalarAsync(
            "SELECT position FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id",
            session.Id, (int)running[^1]));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpiryAcknowledgementClearsHiddenNoticeWithoutChangingTheSevenSlots(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);

        var running = Enumerable.Range(0, ExpeditionOptions.PermanentRequestSlotCount - 1)
            .Select(offset => FirstAuthId + offset)
            .ToArray();
        foreach (var (authId, position) in running.Select((authId, offset) => (authId, offset + 2)))
            await Seed(scope, session.Id, authId, position, ExpeditionLifecycleStatus.Running);
        var battle = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var now = DateTimeOffset.UtcNow;
        var start = await battle.StartAsync(session.Id, session.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)], "overflow-expiry", now, CancellationToken.None,
            dropSnapshotFactory: OrdinaryBattleDropRollServiceTests.CreateAssetAndExpeditionDropSnapshot);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = await battle.GetTicketAsync(session.Id, session.SessionId, now, CancellationToken.None);
        await battle.FinishAsync(session.Id, session.SessionId, ticket!.TicketId, "overflow-expiry-finish", 1,
            now.AddSeconds(1), _ => "{}", CancellationToken.None);
        var store = factory.Services.GetRequiredService<IExpeditionStore>();
        var expiredDiscard = Assert.Single(await store.ListAsync(session.Id, now.AddSeconds(1), CancellationToken.None),
            state => state.SourceTicketId == ticket.TicketId).AuthId;
        await scope.ExecuteAsync("UPDATE player_expeditions SET status=40,is_expired=TRUE,order_available_at=NOW()-interval '1 day'," +
            "updated_at=NOW() WHERE user_id=@user_id AND auth_id=@auth_id", session.Id, (int)expiredDiscard);

        var hidden = Ok(protocol, session, await Post(protocol, prefix, session, "check_expired"));
        Assert.Equal(ExpeditionOptions.PermanentRequestSlotCount, hidden["user_expedition_requests"]!.AsArray().Count);
        Assert.DoesNotContain(hidden["user_expedition_requests"]!.AsArray(),
            request => ReadLong(request!.AsObject(), "auth_id") == expiredDiscard);
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id AND is_expired",
            session.Id, (int)expiredDiscard));

        await scope.ExecuteAsync(
            "UPDATE player_expeditions SET status=60,finish_fingerprint='seed-complete',finish_response_json='{}' " +
            "WHERE user_id=@user_id AND auth_id=@auth_id",
            session.Id, (int)running[^1]);

        var visible = Ok(protocol, session, await Post(protocol, prefix, session, "check_expired"));
        var requests = visible["user_expedition_requests"]!.AsArray()
            .Select(node => node!.AsObject())
            .ToArray();
        Assert.Equal(ExpeditionOptions.PermanentRequestSlotCount, requests.Length);
        Assert.Equal(Enumerable.Range(1, ExpeditionOptions.PermanentRequestSlotCount),
            requests.Select(request => ReadInt(request, "position")));
        var acknowledged = Assert.Single(requests, request => ReadLong(request, "auth_id") == expiredDiscard);
        Assert.Equal(7, ReadInt(acknowledged, "position"));
        Assert.Equal("40", acknowledged["status"]!.GetValue<string>());
        Assert.Equal("0", acknowledged["is_expired"]!.GetValue<string>());
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id AND is_expired",
            session.Id, (int)expiredDiscard));
        Assert.Equal(8, await scope.ScalarAsync(
            "SELECT position FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id",
            session.Id, (int)expiredDiscard));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AggregateExpiryAcknowledgementPreservesSevenRealRewardsAndBatchReplay(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        var authIds = Enumerable.Range(0, 7).Select(offset => FirstAuthId + offset).ToArray();
        int[] unitIds = [101, 201, 301, 401, 501, 601, 701];
        foreach (var unitId in unitIds)
            await scope.ExecuteAsync($"INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,{unitId}) ON CONFLICT DO NOTHING", session.Id);
        for (var index = 0; index < authIds.Length; index++)
        {
            await Seed(scope, session.Id, authIds[index], index + 2, ExpeditionLifecycleStatus.Before);
            Ok(protocol, session, await Post(protocol, prefix, session, "accept", new()
            {
                ["auth_id"] = authIds[index], ["deck_id"] = index + 1,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(index + 1, unitIds[index]))
            }));
        }
        await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id", session.Id);
        var sourceTicket = Guid.NewGuid();
        await scope.ExecuteAsync("INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,started_at,stamina_cost,state) " +
            $"VALUES('{sourceTicket:D}',@user_id,'fixture',110110101,'[]','fixture',NOW(),0,'expired');", session.Id);
        for (var offset = 0; offset < 13; offset++)
        {
            await Seed(scope, session.Id, FirstAuthId + 20 + offset, offset + 9, ExpeditionLifecycleStatus.Discarded);
            await scope.ExecuteAsync("UPDATE player_expeditions SET request_revision='expedition-request-local/v2', " +
                $"source_ticket_id='{sourceTicket:D}',source_drop_ordinal={offset + 1},drawing_item_id=13000001," +
                $"is_expired=TRUE,updated_at=NOW() WHERE user_id=@user_id AND auth_id={FirstAuthId + 20 + offset}", session.Id);
        }

        var checkedRows = Ok(protocol, session, await Post(protocol, prefix, session, "check_expired"));
        Window(checkedRows);
        Assert.Equal(authIds.Order(), checkedRows["user_expedition_requests"]!.AsArray()
            .Select(row => ReadLong(row!.AsObject(), "auth_id")).Order());
        Assert.All(checkedRows["user_expedition_requests"]!.AsArray(), row =>
        {
            Assert.Equal("30", row!["status"]!.GetValue<string>());
            Assert.Equal("0", row["is_expired"]!.GetValue<string>());
        });
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=40 AND is_expired", session.Id));
        Assert.Equal(7, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=50", session.Id));

        var claimBody = new JsonObject { ["auth_ids"] = new JsonArray(authIds.Reverse().Select(id => JsonValue.Create(id)).ToArray()) };
        var claimed = Ok(protocol, session, await Post(protocol, prefix, session, "finish_auto", claimBody));
        Window(claimed);
        Assert.Equal(7, claimed["success_info"]!.AsArray().Count);
        Assert.Equal(7, claimed["rewards"]!.AsArray().Count);
        Assert.Equal(7, claimed["reward"]!["unit_exp_info"]!.AsArray().Count);
        Assert.Equal(7, claimed["reward"]!["boost_unit_exp_info"]!.AsArray().Count);
        Assert.All(claimed["reward"]!["boost_unit_exp_info"]!.AsArray(),
            row => Assert.Equal("0", row!["unit_exp"]!.GetValue<string>()));
        Assert.Equal(7, claimed["before_user_expedition_decks"]!.AsArray().Count);
        Assert.Empty(claimed["extends_rewards"]!["event_points"]!.AsArray());
        Assert.NotEmpty(claimed["before_user_units"]!.AsArray());
        Assert.NotEmpty(claimed["user_units"]!.AsArray());
        Assert.All(claimed["user_expedition_requests"]!.AsArray(), row => Assert.Equal("0", row!["is_expired"]!.GetValue<string>()));
        Assert.Equal(21, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", session.Id));
        Assert.Equal(claimed.ToJsonString(), Ok(protocol, session,
            await Post(protocol, prefix, session, "finish_auto", claimBody)).ToJsonString());
        Assert.Equal(20, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id", session.Id));
    }

    private static Task Seed(
        MercenarySupportTestScope scope,
        long userId,
        long authId,
        int position,
        ExpeditionLifecycleStatus status) =>
        scope.ExecuteAsync(
            "INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
            "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,is_expired,deck_json) " +
            $"VALUES(@user_id,{authId},'{Guid.NewGuid():D}','expedition-permanent/v1',{(int)status},{position},0,1,0,0," +
            "NOW(),NOW(),NOW()+interval '3 hours',10800,FALSE,'[]');",
            userId);

    private static void Enable(IWebHostBuilder builder)
    {
        builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
        builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
    }

    private static Task<ProtocolHttpResponse> Post(
        ProtocolTestClient protocol,
        string prefix,
        SupportTestSession session,
        string route, JsonObject? body = null) =>
        protocol.PostEncryptedAsync($"{prefix}/expedition/{route}", session.Key, body ?? new JsonObject(),
            session.UserId, session.Token, session.SessionId);

    private static void Window(JsonObject body)
    {
        var rows = body["user_expedition_requests"]!.AsArray();
        var slots = new long?[7];
        foreach (var row in rows)
        {
            var index = ReadInt(row!.AsObject(), "position") - 1;
            Assert.Null(slots[index]);
            slots[index] = ReadLong(row.AsObject(), "auth_id");
            Assert.Same(row, rows[index]);
        }
        Assert.InRange(body["user_expedition_requests"]!.AsArray().Count, 1, 7);
    }

    private static JsonObject Request(JsonObject body, long auth, string status)
    {
        var row = Assert.Single(body["user_expedition_requests"]!.AsArray(), node => ReadLong(node!.AsObject(), "auth_id") == auth)!.AsObject();
        Assert.Equal(status, row["status"]!.GetValue<string>());
        return row;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 5, 6, 3, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Configure(IWebHostBuilder builder)
        {
            Enable(builder);
            builder.UseSetting("LostFlag:CompatibilityServerTime", Now.ToString("O"));
            builder.ConfigureServices(services => { services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(this); });
        }
    }

    private static JsonObject Ok(
        ProtocolTestClient protocol,
        SupportTestSession session,
        ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static int ReadInt(JsonObject request, string key) =>
        int.Parse(request[key]!.GetValue<string>(), CultureInfo.InvariantCulture);

    private static long ReadLong(JsonObject request, string key) =>
        long.Parse(request[key]!.GetValue<string>(), CultureInfo.InvariantCulture);
}
