using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionOfferExpiryTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DrawingDispatchAndOldBatchReplayKeepOnlyRealTripsInReturnNotifications(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await scope.SeedAsync(s.Id);
        var drops = new List<ExpeditionRequestState>();
        for (var i = 0; i < 4; i++) drops.Add(await Drop(factory.Services, s, clock));
        Check(await Post(p, prefix, s, "list"), 0);
        Check(await Post(p, prefix, s, "accept", new()
        {
            ["auth_id"] = drops[0].AuthId, ["deck_id"] = 1,
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201))
        }), 1);
        var batch = new JsonObject
        {
            ["accept_info"] = new JsonArray(new JsonObject { ["auth_id"] = (int)drops[1].AuthId, ["deck_id"] = 2 }),
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(2, 101))
        };
        Check(await Post(p, prefix, s, "accept_auto", batch), 2);
        var beforeReplay = await Store(factory.Services).ListAsync(s.Id, clock.Now, CancellationToken.None);
        foreach (var offer in beforeReplay.Where(r => r.Status == ExpeditionLifecycleStatus.Before))
        {
            Assert.True(offer.EndAtUtc > clock.Now);
            Assert.Equal(offer.ReceivedAtUtc.AddDays(1), offer.OrderAvailableAtUtc);
        }

        // Emulate a receipt saved by the old production DLL. Only the outgoing
        // copy may be repaired; replay must not redispatch or rewrite the receipt.
        const string oldEnd = "2030-05-06 15:00:00";
        await scope.ExecuteAsync("UPDATE player_expedition_batch_accepts SET response_json=" +
            "jsonb_set(response_json::jsonb,'{user_expedition_requests}',(SELECT jsonb_agg(" +
            "CASE WHEN r->>'status' IN ('20','40') THEN jsonb_set(jsonb_set(r,'{end_time}','\"" + oldEnd +
            "\"'::jsonb),'{mercenary}',jsonb_build_object('end_time','" + oldEnd +
            "')) ELSE r END ORDER BY n) FROM jsonb_array_elements(response_json::jsonb->" +
            "'user_expedition_requests') WITH ORDINALITY AS entries(r,n)))::text WHERE user_id=@user_id", s.Id);
        var receiptBefore = await ReadReceipt();
        var savedBody = JsonNode.Parse(JsonNode.Parse(receiptBefore)!["response_json"]!.GetValue<string>())!.AsObject();
        Assert.Contains(savedBody["user_expedition_requests"]!.AsArray(),
            r => r!["status"]!.GetValue<string>() == "20" && r["end_time"]!.GetValue<string>() == oldEnd);
        clock.Now = clock.Now.AddMinutes(1);
        var replayRaw = await Post(p, prefix, s, "accept_auto", batch);
        var replay = Check(replayRaw, 2);
        var serverTime = Time(replayRaw.Envelope["header"]!["server_time"]!.GetValue<string>());
        var expectedBody = savedBody.DeepClone().AsObject();
        foreach (var row in expectedBody["user_expedition_requests"]!.AsArray().OfType<JsonObject>())
        {
            if (row["status"]!.GetValue<string>() is not ("20" or "40")) continue;
            var elapsed = serverTime.AddSeconds(-60).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            row["end_time"] = elapsed;
            row["mercenary"]!["end_time"] = elapsed;
        }
        // The common event cache is appended outside the persisted response.
        expectedBody["opened_event_ids"] = replay["opened_event_ids"]?.DeepClone();
        Assert.True(JsonNode.DeepEquals(expectedBody, replay));
        Assert.Equal(receiptBefore, await ReadReceipt());
        Assert.Equal(beforeReplay, await Store(factory.Services).ListAsync(s.Id, clock.Now, CancellationToken.None));

        clock.Now = drops[2].OrderAvailableAtUtc;
        var expired = Check(await Post(p, prefix, s, "list"), 0);
        State(expired, drops[2].AuthId, "40", "1");
        Assert.Equal(drops[2].EndAtUtc, Assert.Single(
            await Store(factory.Services).ListAsync(s.Id, clock.Now, CancellationToken.None),
            row => row.AuthId == drops[2].AuthId).EndAtUtc);

        async Task<string> ReadReceipt()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var query = new NpgsqlCommand("SELECT row_to_json(receipt)::text FROM " +
                "player_expedition_batch_accepts receipt WHERE user_id=@user_id", connection);
            query.Parameters.AddWithValue("user_id", s.Id);
            return (string)(await query.ExecuteScalarAsync())!;
        }
        JsonObject Check(ProtocolHttpResponse raw, int expectedTrips)
        {
            var body = Ok(p, s, raw);
            var serverTime = Time(raw.Envelope["header"]!["server_time"]!.GetValue<string>());
            var notifications = new Dictionary<string, string>();
            foreach (var row in body["user_expedition_requests"]!.AsArray())
            {
                var end = row!["end_time"]!.GetValue<string>();
                if (Time(end) > serverTime) notifications.Add(row["deck_id"]!.GetValue<string>(), end);
                if (row["status"]!.GetValue<string>() is "20" or "40") Assert.True(Time(end) < serverTime);
            }
            Assert.Equal(expectedTrips, notifications.Count);
            Assert.DoesNotContain("0", notifications.Keys);
            return body;
        }
        static DateTime Time(string value) => DateTime.ParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SeventySixDropsRemainSelectableInPresentboxAcrossRelogin(string prefix)
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        var clock=new Clock();SupportTestSession session;long chosen;
        using(var factory=scope.Factory(clock.Configure))
        {
            var p=new ProtocolTestClient(factory.CreateClient());session=await MercenarySupportTestScope.LoginAsync(p,prefix);
            await scope.SeedAsync(session.Id);
            for(var i=0;i<76;i++) await Drop(factory.Services,session,clock);
            Window(Ok(p,session,await Post(p,prefix,session,"list")));
            var inbox=factory.Services.GetRequiredService<IPresentboxStore>();
            var page=await inbox.ListAsync(session.Id,0,false,"seventy-six",clock.Now,default);
            Assert.Equal(72,page.TotalCount);chosen=page.Items[10].SourceId;
            var active=await Store(factory.Services).ListAsync(session.Id,clock.Now,default);
            foreach(var row in active.Where(x=>x.Status==ExpeditionLifecycleStatus.Before))
                await Store(factory.Services).DiscardAsync(new(session.Id,row.AuthId,false,clock.Now,"discard-"+row.AuthId,_=>"{}"),default);
            Assert.DoesNotContain(await Store(factory.Services).ListAsync(session.Id,clock.Now,default),x=>x.AuthId==chosen);
            var gift=page.Items[10];
            await inbox.ReceiveAsync(new(session.Id,[gift.SlotId],clock.Now,clock.Now,"select-drawing","select-drawing"),default);
            State(Ok(p,session,await Post(p,prefix,session,"list")),chosen,"20","0");
            Ok(p,session,await Post(p,prefix,session,"accept",new(){["auth_id"]=chosen,["deck_id"]=1,
                ["decks"]=new JsonArray(ExpeditionDeckPolicyTests.Deck(1,201))}));
            var running=Assert.Single(await Store(factory.Services).ListAsync(session.Id,clock.Now,default),x=>x.AuthId==chosen);
            clock.Now=running.EndAtUtc;
            var finish=Ok(p,session,await Post(p,prefix,session,"finish",new(){["auth_id"]=chosen}));
            State(finish,chosen,"50","0");
            Assert.Equal(finish.ToJsonString(),Ok(p,session,await Post(p,prefix,session,"finish",new(){["auth_id"]=chosen})).ToJsonString());
            Assert.Equal(3,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'",session.Id));
        }
        using var rebuilt=scope.Factory(clock.Configure);var protocol=new ProtocolTestClient(rebuilt.CreateClient());
        session=await MercenarySupportTestScope.LoginAsync(protocol,prefix,session.Uuid);
        var body=Ok(protocol,session,await Post(protocol,prefix,session,"list"));Window(body);
        Assert.DoesNotContain(body["user_expedition_requests"]!.AsArray(),x=>x!["auth_id"]!.GetValue<string>()==chosen.ToString());
        Assert.Equal(76,await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id",session.Id));
        Assert.Equal(71,(await rebuilt.Services.GetRequiredService<IPresentboxStore>().ListAsync(session.Id,0,false,"relogin",clock.Now,default)).TotalCount);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OverflowExpiryNoticesAreAcknowledgedAsOneNativePopup(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        ExpeditionRequestState? last = null;
        for (var i = 0; i < 13; i++) last = await Drop(factory.Services, session, clock);
        clock.Now = last!.OrderAvailableAtUtc;
        var body = Ok(protocol, session, await Post(protocol, prefix, session, "list"));
        Window(body);
        Assert.Equal(4, await Pending());
        Assert.Equal(LostFlag.Server.Configuration.ExpeditionOptions.PermanentRequestSlotCount - 1, body["user_expedition_requests"]!.AsArray()
            .Count(row => row!["is_expired"]!.GetValue<string>() == "1"));
        body = Ok(protocol, session, await Post(protocol, prefix, session, "check_expired"));
        Window(body);
        Assert.Equal(0, await Pending());
        Assert.DoesNotContain(body["user_expedition_requests"]!.AsArray(),
            row => row!["is_expired"]!.GetValue<string>() == "1");

        // The native success callback re-enters the list path. A second check is
        // a no-op until a genuinely new offer expires.
        body = Ok(protocol, session, await Post(protocol, prefix, session, "check_expired"));
        Window(body);
        Assert.Equal(0, await Pending());
        Assert.DoesNotContain(body["user_expedition_requests"]!.AsArray(),
            row => row!["is_expired"]!.GetValue<string>() == "1");
        Assert.Equal(13, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id", session.Id));
        Assert.Equal(6, await scope.ScalarAsync("SELECT MAX(position) FROM player_expeditions WHERE user_id=@user_id", session.Id));
        Task<long> Pending() => scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=40 AND is_expired", session.Id);
    }

    private static void Window(JsonObject body)
    {
        var rows = body["user_expedition_requests"]!.AsArray();
        Assert.InRange(rows.Count, 1, 7);
        Assert.Equal(rows.Count, rows.Select(row => row!["position"]!.GetValue<string>()).Distinct().Count());
        Assert.All(rows, row => Assert.InRange(int.Parse(row!["position"]!.GetValue<string>()), 1, 7));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadSlotsCoverRunningAndNewDroppedRequestsAcrossRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        using (var factory = scope.Factory(clock.Configure))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(session.Id))[0];
            Ok(protocol, session, await Post(protocol, prefix, session, "accept", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id),
                ["deck_id"] = 1,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201, gear))
            }));
            var preload = Ok(protocol, session, await protocol.PostEncryptedAsync(
                $"{prefix}/user/preload", session.Key, new JsonObject(),
                session.UserId, session.Token, session.SessionId));
            var slots = ReadSlots(preload);
            Assert.Equal(LostFlag.Server.Configuration.ExpeditionOptions.PermanentRequestSlotCount, slots);
            await Drop(factory.Services, session, clock);
            await Drop(factory.Services, session, clock);
            await scope.ExecuteAsync(
                "UPDATE player_expeditions SET request_id=CASE position WHEN 2 THEN 9 ELSE 4 END " +
                "WHERE user_id=@user_id AND position IN (2,3)", session.Id);
            AssertRequests(Ok(protocol, session, await Post(protocol, prefix, session, "list")), slots);
        }

        using var rebuilt = scope.Factory(clock.Configure);
        var rebuiltProtocol = new ProtocolTestClient(rebuilt.CreateClient());
        session = await MercenarySupportTestScope.LoginAsync(rebuiltProtocol, prefix, session.Uuid);
        var reloadedPreload = Ok(rebuiltProtocol, session, await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/user/preload", session.Key, new JsonObject(),
            session.UserId, session.Token, session.SessionId));
        AssertRequests(Ok(rebuiltProtocol, session,
            await Post(rebuiltProtocol, prefix, session, "list")), ReadSlots(reloadedPreload));

        static int ReadSlots(JsonObject body) => int.Parse(body["game_settings"]!.AsArray()
            .Single(row => row!["key_category"]!.GetValue<string>() == "max_num_expedition_request")!
            ["value"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);

        static void AssertRequests(JsonObject body, int slots)
        {
            var requests = body["user_expedition_requests"]!.AsArray();
            Assert.Equal(new[] { "1", "2", "3" }, requests.Select(row => row!["position"]!.GetValue<string>()));
            Assert.Equal(new[] { "30", "20", "20" }, requests.Select(row => row!["status"]!.GetValue<string>()));
            Assert.Equal(new[] { "1", "9", "4" }, requests.Select(row => row!["expedition_request_id"]!.GetValue<string>()));
            Assert.All(requests, row => Assert.InRange(int.Parse(row!["position"]!.GetValue<string>(),
                System.Globalization.CultureInfo.InvariantCulture), 1, slots));
            Assert.Single(body["user_expedition_decks"]!.AsArray());
        }
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task NativeExpiryAckPersistsAcrossRepeatedReadsConcurrentAckRebuildAndRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession session;
        ExpeditionRequestState drawing;
        using (var factory = scope.Factory(clock.Configure))
        {
            var p = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(p, prefix);
            drawing = await Drop(factory.Services, session, clock);
            Assert.Equal(drawing.ReceivedAtUtc.AddDays(1), drawing.OrderAvailableAtUtc);
            Assert.Equal(ExpeditionRequestCompatibilityPolicy.Revision, drawing.RequestRevision);
            var assets = factory.Services.GetRequiredService<PostgresPlayerAssetStore>();
            var before = JsonSerializer.Serialize(await assets.GetAssetsAsync(session.Id, CancellationToken.None));
            clock.Now = drawing.OrderAvailableAtUtc.AddSeconds(-1);
            var beforeExpiry = Ok(p, session, await Post(p, prefix, session, "list"));
            State(beforeExpiry, drawing.AuthId, "20", "0");
            var row = Assert.Single(beforeExpiry["user_expedition_requests"]!.AsArray(), r => r!["auth_id"]!.GetValue<string>() == drawing.AuthId.ToString())!;
            Assert.Equal(drawing.OrderAvailableAtUtc.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                row["order_available_time"]!.GetValue<string>());
            Assert.Equal(drawing.ReceivedAtUtc.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
                row["received_time"]!.GetValue<string>());
            clock.Now = drawing.OrderAvailableAtUtc;
            for (var i = 0; i < 2; i++)
                State(Ok(p, session, await Post(p, prefix, session, "list")), drawing.AuthId, "40", "1");
            var acks = await Task.WhenAll(Post(p, prefix, session, "check_expired"), Post(p, prefix, session, "check_expired"));
            foreach (var response in acks) State(Ok(p, session, response), drawing.AuthId, "40", "0");
            Assert.Equal(before, JsonSerializer.Serialize(await assets.GetAssetsAsync(session.Id, CancellationToken.None)));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", session.Id));
        }
        using (var factory = scope.Factory(clock.Configure))
        {
            var p = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(p, prefix, session.Uuid);
            foreach (var route in new[] { "list", "check_expired", "list" })
                State(Ok(p, session, await Post(p, prefix, session, route)), drawing.AuthId, "40", "0");
            var stored = Assert.Single(await Store(factory.Services).ListAsync(session.Id, clock.Now, CancellationToken.None));
            Assert.Equal(drawing with { Status = ExpeditionLifecycleStatus.Discarded }, stored);
            Error(await Post(p, prefix, session, "discard", new() { ["auth_id"] = drawing.AuthId }), "expedition_offer_expired");
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_discard_operations WHERE user_id=@user_id", session.Id));
        }
    }

    [Fact]
    public async Task LegacyGraceIsPersistedOnceAndRunningTripSurvivesItsOfferDeadline()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await scope.SeedAsync(s.Id);
        var original = await Drop(factory.Services, s, clock);
        await scope.ExecuteAsync("UPDATE player_expeditions SET request_revision='expedition-request-local/v1'," +
            "order_available_at=received_at-interval '30 days' WHERE user_id=@user_id", s.Id);
        var store = Store(factory.Services);
        var reads = await Task.WhenAll(store.ListAsync(s.Id, clock.Now, CancellationToken.None), store.ListAsync(s.Id, clock.Now, CancellationToken.None));
        var upgraded = Assert.Single(reads[0]);
        Assert.Equal(upgraded, Assert.Single(reads[1]));
        Assert.Equal(original with { OrderAvailableAtUtc = clock.Now.AddDays(1) }, upgraded);
        clock.Now = upgraded.OrderAvailableAtUtc.AddHours(-1);
        Assert.Equal(upgraded, Assert.Single(await store.ListAsync(s.Id, clock.Now, CancellationToken.None)));
        Ok(p, s, await Post(p, "/api", s, "accept", new()
        {
            ["auth_id"] = original.AuthId, ["deck_id"] = 1, ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201))
        }));
        var running = Assert.Single(await store.ListAsync(s.Id, clock.Now, CancellationToken.None));
        clock.Now = upgraded.OrderAvailableAtUtc;
        State(Ok(p, s, await Post(p, "/api", s, "check_expired")), original.AuthId, "30", "0");
        Assert.Equal(ExpeditionLifecycleStatus.Running, Assert.Single(await store.ListAsync(s.Id, clock.Now, CancellationToken.None)).Status);
        Assert.Equal(upgraded.OrderAvailableAtUtc, running.OrderAvailableAtUtc);
        clock.Now = running.EndAtUtc;
        State(Ok(p, s, await Post(p, "/api", s, "list")), original.AuthId, "30", "0");
        Ok(p, s, await Post(p, "/api", s, "finish", new() { ["auth_id"] = original.AuthId }));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", s.Id));
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task SingleAndBatchCannotDispatchAnExpiredOfferAndAckDoesNotSwallowNewExpirations(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await scope.SeedAsync(s.Id);
        var first = await Drop(factory.Services, s, clock);
        var second = await Drop(factory.Services, s, clock);
        clock.Now = first.OrderAvailableAtUtc;
        Error(await Post(p, prefix, s, "accept", new()
        {
            ["auth_id"] = first.AuthId, ["deck_id"] = 1, ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201))
        }), "expedition_offer_expired");
        Error(await Post(p, prefix, s, "accept_auto", new()
        {
            ["accept_info"] = new JsonArray(new JsonObject { ["auth_id"] = second.AuthId, ["deck_id"] = 1 },
                new JsonObject { ["auth_id"] = first.AuthId, ["deck_id"] = 2 }),
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201), ExpeditionDeckPolicyTests.Deck(2, 101))
        }), "expedition_offer_expired");
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=20", s.Id));
        foreach (var table in new[] { "player_expedition_decks", "player_expedition_batch_accepts" })
            Assert.Equal(0, await scope.ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE user_id=@user_id", s.Id));
        State(Ok(p, s, await Post(p, prefix, s, "list")), first.AuthId, "40", "1");
        clock.Now = second.OrderAvailableAtUtc;
        var ack = Ok(p, s, await Post(p, prefix, s, "check_expired"));
        State(ack, first.AuthId, "40", "0");
        State(ack, second.AuthId, "40", "1");
        var next = Ok(p, s, await Post(p, prefix, s, "check_expired"));
        State(next, second.AuthId, "40", "0");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", s.Id));
    }

    [Fact]
    public async Task RealBattleDropsReservePendingNotificationPositionUntilAckThenReuseIt()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var first = await Drop(factory.Services, s, clock);
        var store = Store(factory.Services);
        clock.Now = first.OrderAvailableAtUtc;
        Assert.True(Assert.Single(await store.ListAsync(s.Id, clock.Now, CancellationToken.None)).IsExpired);
        var second = await Drop(factory.Services, s, clock);
        Assert.Equal(3, second.Position);
        State(Ok(p, s, await Post(p, "/api", s, "list")), first.AuthId, "40", "1");
        Ok(p, s, await Post(p, "/api", s, "check_expired"));
        var third = await Drop(factory.Services, s, clock);
        Assert.Equal(2, third.Position);
        var projected = Ok(p, s, await Post(p, "/api", s, "list"));
        State(projected, third.AuthId, "20", "0");
        Assert.DoesNotContain(projected["user_expedition_requests"]!.AsArray(), row => row!["auth_id"]!.GetValue<string>() == first.AuthId.ToString());
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(DISTINCT source_ticket_id) FROM player_expeditions WHERE user_id=@user_id", s.Id));
    }

    [Fact]
    public async Task AckAndGraceUpdatesRollBackTogetherOnDatabaseFailure()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var first = await Drop(factory.Services, s, clock);
        var second = await Drop(factory.Services, s, clock);
        var store = Store(factory.Services);
        clock.Now = first.OrderAvailableAtUtc;
        await store.ListAsync(s.Id, clock.Now, CancellationToken.None);
        // Disposable-only failure injection: expired Before with invalid discarded deck shape.
        await scope.ExecuteAsync("UPDATE player_expeditions SET deck_json='[{}]' WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, (int)second.AuthId);
        clock.Now = second.OrderAvailableAtUtc;
        await Assert.ThrowsAsync<PostgresException>(() => store.CheckExpiredListAsync(s.Id, clock.Now, CancellationToken.None));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=40 AND is_expired", s.Id));
        Assert.Equal(20, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, (int)second.AuthId));
        await scope.ExecuteAsync("UPDATE player_expeditions SET deck_json='[]' WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, (int)second.AuthId);
        var fixedRows = await store.CheckExpiredListAsync(s.Id, clock.Now, CancellationToken.None);
        Assert.False(Assert.Single(fixedRows, x => x.AuthId == first.AuthId).IsExpired);
        Assert.True(Assert.Single(fixedRows, x => x.AuthId == second.AuthId).IsExpired);
    }

    [Fact]
    public async Task DispatchAndExpiryReadSharePlayerLockAndNeverDiscardARunningTrip()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Configure);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var drawing = await Drop(factory.Services, s, clock);
        var store = Store(factory.Services);
        var dispatch = TryDispatch();
        var read = store.ListAsync(s.Id, drawing.OrderAvailableAtUtc, CancellationToken.None);
        await Task.WhenAll(dispatch, read);
        var final = Assert.Single(await store.ListAsync(s.Id, drawing.OrderAvailableAtUtc, CancellationToken.None));
        Assert.Equal(await dispatch ? ExpeditionLifecycleStatus.Running : ExpeditionLifecycleStatus.Discarded, final.Status);
        Assert.Equal(drawing.SourceTicketId, final.SourceTicketId);
        async Task<bool> TryDispatch()
        {
            try
            {
                await store.AcceptAsync(new(s.Id, drawing.AuthId, 1, "[]", "race", PermanentExpeditionRewardPolicy.RewardComponentRevision,
                    drawing.OrderAvailableAtUtc.AddSeconds(-1)), CancellationToken.None);
                return true;
            }
            catch (ExpeditionStateException e) { Assert.Contains(e.Code, new[] { "expedition_offer_expired", "expedition_discarded" }); return false; }
        }
    }

    private static async Task<ExpeditionRequestState> Drop(IServiceProvider services, SupportTestSession s, Clock clock)
    {
        var battle = services.GetRequiredService<PostgresBattleSettlementStore>();
        var now = clock.Now;
        var start = await battle.StartAsync(s.Id, s.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)], Guid.NewGuid().ToString(), now, CancellationToken.None,
            allowSameSessionRepeat: true, dropSnapshotFactory: OrdinaryBattleDropRollServiceTests.CreateAssetAndExpeditionDropSnapshot);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = await battle.GetTicketAsync(s.Id, s.SessionId, now, CancellationToken.None);
        clock.Now = now.AddSeconds(1);
        var result = await battle.FinishAsync(s.Id, s.SessionId, ticket!.TicketId, Guid.NewGuid().ToString(), 1,
            clock.Now, _ => "{}", CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, result.Status);
        var visible=await Store(services).ListAsync(s.Id,clock.Now,default);
        if(visible.SingleOrDefault(r=>r.SourceTicketId==ticket.TicketId) is { } found) return found;
        var cfg=services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        await using var c=new NpgsqlConnection(Microsoft.Extensions.Configuration.ConfigurationExtensions.GetConnectionString(cfg,"LostFlag"));await c.OpenAsync();
        await using var q=new NpgsqlCommand("SELECT auth_id,position,request_id,order_available_at,received_at,end_at,duration_seconds FROM player_expeditions WHERE user_id=@u AND source_ticket_id=@ticket",c);
        q.Parameters.AddWithValue("u",s.Id);q.Parameters.AddWithValue("ticket",ticket.TicketId);
        await using var r=await q.ExecuteReaderAsync();Assert.True(await r.ReadAsync());
        return new(s.Id,r.GetInt64(0),Guid.Empty,ExpeditionRequestCompatibilityPolicy.Revision,null,
            ExpeditionLifecycleStatus.Before,r.GetInt32(1),0,r.GetInt32(2),0,0,r.GetFieldValue<DateTimeOffset>(3),
            r.GetFieldValue<DateTimeOffset>(4),r.GetFieldValue<DateTimeOffset>(5),r.GetInt32(6),0,false,"[]",null,null,null,ticket.TicketId);
    }

    private static IExpeditionStore Store(IServiceProvider services) => services.GetRequiredService<IExpeditionStore>();
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient p, string prefix, SupportTestSession s, string route, JsonObject? body = null) =>
        p.PostEncryptedAsync($"{prefix}/expedition/{route}", s.Key, body ?? new(), s.UserId, s.Token, s.SessionId);
    private static JsonObject Ok(ProtocolTestClient p, SupportTestSession s, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return p.DecryptResponseBody(response, s.Key);
    }
    private static void State(JsonObject body, long auth, string status, string expired)
    {
        var row = Assert.Single(body["user_expedition_requests"]!.AsArray(), r => r!["auth_id"]!.GetValue<string>() == auth.ToString())!;
        Assert.Equal(status, row["status"]!.GetValue<string>());
        Assert.Equal(expired, row["is_expired"]!.GetValue<string>());
    }
    private static void Error(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2030, 5, 6, 3, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Configure(IWebHostBuilder b)
        {
            b.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
            b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            b.UseSetting("LostFlag:CompatibilityServerTime", Now.ToString("O"));
            b.ConfigureServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(this); });
        }
    }
}
