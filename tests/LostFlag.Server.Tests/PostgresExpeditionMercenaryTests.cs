using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionMercenaryTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TwoHourCooldownCrossesResetAndActiveDispatchStillRequiresClaim(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await Support(factory.Services, owner, 201, gear);
        clock.Now = clock.Now.AddDays(1).AddSeconds(-1);
        var started = clock.Now;
        var request = Request(borrower, owner, support, false);
        await Post(protocol, prefix, borrower, "expedition/accept", request, "before-reset");
        clock.Now = started.AddHours(3);
        await Post(protocol, prefix, borrower, "expedition/finish", Finish(borrower, false), "after-reset-finish");
        clock.Now = started.AddHours(3);
        await Post(protocol, prefix, borrower, "expedition/accept", request, "after-two-hours");
        const int extra = 1_000_000_001;
        await scope.ExecuteAsync("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
            "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
            $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,2,0,1,0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');", borrower.Id, extra);
        var overlap = request.DeepClone().AsObject();
        overlap["auth_id"] = extra;
        overlap["deck_id"] = 2;
        overlap["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(2, 0));
        clock.Now = started.AddHours(6);
        var directory = await Post(protocol, prefix, borrower, "friend/mercenary_list", new());
        Assert.Equal("", directory["user_mercenary_use_infos"]![0]!["last_use_time_expedition"]!.ToString());
        Assert.Single(directory["expedition_use_mercenaries"]!.AsArray());
        await Error(protocol, prefix, borrower, "expedition/accept", overlap, "expedition_mercenary_used");
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        await Post(protocol, prefix, borrower, "expedition/finish", Finish(borrower, false), "claim-before-reuse");
        await Post(protocol, prefix, borrower, "expedition/accept", request, "after-claim");
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id;", borrower.Id));
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task FiveOwnedUnitsAndSeparateSupportDispatchAndReplayDurably(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) " +
            "VALUES(@user_id,301,4),(@user_id,401,4),(@user_id,501,4),(@user_id,601,4) ON CONFLICT DO NOTHING;", borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await Support(factory.Services, owner, 201, gear);
        var request = Request(borrower, owner, support, batch);
        var selection = batch ? request["accept_info"]![0]!.AsObject() : request;
        selection["mercenary_use_info"]!["pos"] = 6;
        selection["deck_id"] = batch ? 11 : 1;
        var deck = ExpeditionDeckPolicyTests.Deck(batch ? 11 : 1, 0);
        foreach (var (unit, index) in new[] { 101, 301, 401, 501, 601 }.Select((unit, index) => (unit, index)))
            deck["positions"]!.AsArray().Add(new JsonObject
            {
                ["pos"] = index + 1, ["unit_id"] = unit, ["equipments"] = new JsonArray()
            });
        // Native SaveDeckRequestData leaves the guest slot empty in the owned deck.
        deck["positions"]!.AsArray().Add(new JsonObject
        {
            ["pos"] = 6, ["unit_id"] = 0, ["equipments"] = new JsonArray()
        });
        request["decks"] = new JsonArray(deck);
        var route = batch ? "expedition/accept_auto" : "expedition/accept";
        var first = await Post(protocol, prefix, borrower, route, request, "five-owned-and-support");
        Assert.Equal(5, first["user_expedition_decks"]![0]!["positions"]!.AsArray().Count);
        Assert.Equal("6", Guest(first)["pos"]!.GetValue<string>());
        Assert.Equal("201", Guest(first)["mercenary_info"]!["unit_id"]!.GetValue<string>());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        Assert.True(JsonNode.DeepEquals(first, await Post(protocol, prefix, borrower, route, request, "five-owned-and-support")));

        using var rebuilt = scope.Factory(clock.Enable);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        Assert.True(JsonNode.DeepEquals(first, await Post(next, prefix, borrower, route, request, "five-owned-and-support")));
        var listed = await Post(next, prefix, borrower, "expedition/list", new());
        Assert.True(JsonNode.DeepEquals(Guest(first), Guest(listed)));
        clock.Now += TimeSpan.FromHours(3);
        await Post(next, prefix, borrower, batch ? "expedition/finish_auto" : "expedition/finish", Finish(borrower, batch));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=201 AND level=1 AND exp=0;", owner.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DailyLimitOffAllowsRedispatchButKeepsActiveUseRewardsAndReenabledHistory(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession borrower, owner;
        MercenarySupportRecord support;
        using (var factory = scope.Factory(b =>
        {
            clock.Enable(b);
            b.UseSetting("Mercenary:EnableDailyBorrowLimit", "false");
        }))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await scope.SeedAsync(borrower.Id);
            var gear = (await scope.SeedAsync(owner.Id))[0];
            support = await Support(factory.Services, owner, 201, gear);
            var request = Request(borrower, owner, support, false);
            await Post(protocol, prefix, borrower, "expedition/accept", request, "off-first");
            var directory = await Post(protocol, prefix, borrower, "friend/mercenary_list", new());
            Assert.Equal("", Assert.Single(directory["user_mercenary_use_infos"]!.AsArray())!["last_use_time_expedition"]!.ToString());
            Assert.Single(directory["expedition_use_mercenaries"]!.AsArray());

            const int extra = 1_000_000_001;
            await scope.ExecuteAsync("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
                "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
                $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,2,0,1,0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');", borrower.Id, extra);
            var overlapping = request.DeepClone().AsObject();
            overlapping["auth_id"] = extra;
            overlapping["deck_id"] = 2;
            overlapping["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(2, 0));
            await Error(protocol, prefix, borrower, "expedition/accept", overlapping, "expedition_mercenary_used");

            for (var run = 0; run < 2; run++)
            {
                clock.Now += TimeSpan.FromHours(3);
                await Post(protocol, prefix, borrower, "expedition/finish", Finish(borrower, false), "off-finish-" + run);
                if (run == 0)
                    await Post(protocol, prefix, borrower, "expedition/accept", request, "off-second");
            }
            Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
            var rewards = await Post(protocol, prefix, owner, "mercenary/receive", new(), "off-claim");
            Assert.Equal("2", rewards["mercenary_rewards"]![0]!["use_count"]!.ToString());
            Assert.Equal(2000, await Coins(factory.Services, owner));
        }
        using (var factory = scope.Factory(clock.Enable))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix, borrower.Uuid);
            var directory = await Post(protocol, prefix, borrower, "friend/mercenary_list", new());
            Assert.Equal("", Assert.Single(directory["user_mercenary_use_infos"]!.AsArray())!["last_use_time_expedition"]!.ToString());
            await Post(protocol, prefix, borrower, "expedition/accept", Request(borrower, owner, support, false), "reenabled-expired");
            Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        }
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task NativeDispatchFreezeCooldownFinishOwnerClaimAndTwoHoursAreDurable(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        SupportTestSession borrower, owner;
        JsonObject request, frozen, received;
        using (var f = scope.Factory(clock.Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            borrower = await MercenarySupportTestScope.LoginAsync(p, prefix);
            owner = await MercenarySupportTestScope.LoginAsync(p, prefix);
            await scope.SeedAsync(borrower.Id);
            var gear = (await scope.SeedAsync(owner.Id))[0];
            var support = await Support(f.Services, owner, 201, gear);
            await scope.ExecuteAsync("DELETE FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id);
            request = Request(borrower, owner, support, batch);
            var first = await Post(p, prefix, borrower, batch ? "expedition/accept_auto" : "expedition/accept", request, "dispatch");
            frozen = Guest(first);
            AssertTextScalars(frozen);
            Assert.Equal("201", frozen["mercenary_info"]!["unit_id"]!.GetValue<string>());
            Assert.Equal("1", frozen["mercenary_info"]!["level"]!.GetValue<string>());
            Assert.Equal("3", frozen["pos"]!.GetValue<string>());
            var mirrors = frozen["mercenary_info"]!["equipments"]!.AsArray();
            Assert.Equal(2, mirrors.Count);
            Assert.Equal("11001", mirrors[0]!["equipment_id"]!.GetValue<string>());
            Assert.Equal("0", mirrors[1]!["equipment_id"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(frozen["mercenary_info"], frozen["original_mercenary_info"]));
            Assert.Equal("101", first["user_expedition_decks"]![0]!["positions"]![0]!["unit_id"]!.GetValue<string>());
            Assert.Single(first["user_expedition_decks"]![0]!["positions"]!.AsArray());
            var directory = await Post(p, prefix, borrower, "friend/mercenary_list", new());
            Assert.Single(directory["expedition_use_mercenaries"]!.AsArray());
            var use = Assert.Single(directory["user_mercenary_use_infos"]!.AsArray())!;
            Assert.Equal("1", use["use_count"]!.GetValue<string>());
            Assert.Equal("2026-09-06 05:00:00", use["last_use_time_expedition"]!.GetValue<string>());
            Assert.Empty((await Post(p, prefix, owner, "mercenary/receive", new(), "before"))["mercenary_rewards"]!.AsArray());
            // Changing the real owner's published slot must not change in-flight data or release cooldown.
            var replacement = await Support(f.Services, owner, 101, gear);
            Assert.True(JsonNode.DeepEquals(frozen, Guest(await Post(p, prefix, borrower, "expedition/list", new()))));
            Assert.True(JsonNode.DeepEquals(first, await Post(p, prefix, borrower,
                batch ? "expedition/accept_auto" : "expedition/accept", request, "dispatch")));
            var afterChange = await Post(p, prefix, borrower, "friend/mercenary_list", new());
            var occupied = Assert.Single(afterChange["expedition_use_mercenaries"]!.AsArray())!;
            Assert.Equal(owner.UserId, occupied["user_id"]!.GetValue<string>());
            Assert.Equal("1", occupied["mercenary_id"]!.GetValue<string>());
            Assert.Equal(support.AuthId.ToString(), occupied["auth_id"]!.GetValue<string>());
            Assert.Equal(replacement.AuthId.ToString(), afterChange["user_mercenary_use_infos"]![0]!["auth_id"]!.GetValue<string>());
            Assert.Equal("2026-09-06 05:00:00", afterChange["user_mercenary_use_infos"]![0]!["last_use_time_expedition"]!.GetValue<string>());
            var dispatchedAt = clock.Now;
            clock.Now = dispatchedAt.AddHours(2).AddSeconds(-1);
            Assert.NotEmpty((await Post(p, prefix, borrower, "friend/mercenary_list", new()))["user_mercenary_use_infos"]![0]!["last_use_time_expedition"]!.ToString());
            clock.Now += TimeSpan.FromSeconds(1);
            Assert.Equal("", (await Post(p, prefix, borrower, "friend/mercenary_list", new()))["user_mercenary_use_infos"]![0]!["last_use_time_expedition"]!.ToString());
            Assert.True(JsonNode.DeepEquals(first, await Post(p, prefix, borrower, batch ? "expedition/accept_auto" : "expedition/accept", request, "dispatch")));
            clock.Now = dispatchedAt.AddHours(3);
            var finish = await Post(p, prefix, borrower, batch ? "expedition/finish_auto" : "expedition/finish", Finish(borrower, batch));
            Assert.True(JsonNode.DeepEquals(finish, await Post(p, prefix, borrower,
                batch ? "expedition/finish_auto" : "expedition/finish", Finish(borrower, batch))));
            Assert.Empty((await Post(p, prefix, borrower, "friend/mercenary_list", new()))["expedition_use_mercenaries"]!.AsArray());
            received = await Post(p, prefix, owner, "mercenary/receive", new(), "claim");
            Assert.Equal("1000", received["mercenary_rewards"]![0]!["reward_ordinary_coin"]!.GetValue<string>());
            Assert.Equal(1000, await Coins(f.Services, owner));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=201", borrower.Id));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id", borrower.Id));
            var next = Request(borrower, owner, replacement, batch, ownedUnit: 0, guestUnit: 101);
            // Three-hour dispatch finishes after the two-hour cooldown. Reuse is immediate.
            Assert.Equal("", (await Post(p, prefix, borrower, "friend/mercenary_list", new()))["user_mercenary_use_infos"]![0]!["last_use_time_expedition"]!.ToString());
            var second = await Post(p, prefix, borrower, batch ? "expedition/accept_auto" : "expedition/accept", next, "two-hours");
            Assert.Equal("101", Guest(second)["mercenary_info"]!["unit_id"]!.GetValue<string>());
            Assert.Empty(second["user_expedition_decks"]![0]!["positions"]!.AsArray());
        }
        // Same database, new application and fresh login: active snapshot, usage and paid response survive.
        using (var f = scope.Factory(clock.Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            var login = await MercenarySupportTestScope.LoginAsync(p, prefix, borrower.Uuid);
            Assert.Equal("101", Guest(await Post(p, prefix, login, "expedition/list", new()))["mercenary_info"]!["unit_id"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(received, await Post(p, prefix, owner, "mercenary/receive", new(), "claim")));
            Assert.Equal(1000, await Coins(f.Services, owner));
            Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id", borrower.Id));
        }
    }

    [Fact]
    public async Task AtomicBatchRejectsDuplicateSupportAndResponseFailureWithoutPersistingAnything()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var f = scope.Factory(clock.Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await scope.SeedAsync(borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await Support(f.Services, owner, 201, gear);
        const int extra = 1_000_000_001;
        await scope.ExecuteAsync("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
            "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
            $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,2,0,1,0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');", borrower.Id, extra);
        var body = Request(borrower, owner, support, true, ownedUnit: 0);
        var next = body["accept_info"]![0]!.DeepClone().AsObject(); next["auth_id"] = extra; next["deck_id"] = 2;
        body["accept_info"]!.AsArray().Add(next);
        body["decks"]!.AsArray().Add(ExpeditionDeckPolicyTests.Deck(2, 0));
        await Error(p, "/api", borrower, "expedition/accept_auto", body, "expedition_mercenary_used");
        await None();
        var store = (PostgresExpeditionStore)f.Services.GetRequiredService<IExpeditionStore>();
        var input = ExpeditionBatchAcceptPolicy.Parse(Request(borrower, owner, support, true));
        var command = new ExpeditionBatchAcceptCommand(borrower.StoreSession, input, "response-fail",
            RewardReleaseCatalog.Revision, clock.Now, _ => throw new InvalidOperationException("injected response failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptBatchAsync(command, CancellationToken.None));
        await None();
        await Post(p, "/api", borrower, "expedition/accept_auto", Request(borrower, owner, support, true));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id", borrower.Id));
        async Task None()
        {
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id", borrower.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=30", borrower.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_decks WHERE user_id=@user_id", borrower.Id));
        }
    }

    [Fact]
    public async Task ConcurrentDispatchAndClaimsCountOnceAndNewBorrowerDoesNotShareOccupancy()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock(); using var f = scope.Factory(clock.Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var a = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var b = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await scope.SeedAsync(a.Id); await scope.SeedAsync(b.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0]; var support = await Support(f.Services, owner, 201, gear);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Post(p, "/api", a, "expedition/accept_auto", Request(a, owner, support, true), "dispatch")));
        Assert.All(results, r => Assert.True(JsonNode.DeepEquals(results[0], r)));
        await Post(p, "/api", b, "expedition/accept", Request(b, owner, support, false));
        clock.Now += TimeSpan.FromHours(3);
        await Post(p, "/api", a, "expedition/finish_auto", Finish(a, true));
        await Post(p, "/api", b, "expedition/finish", Finish(b, false));
        var claims = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Post(p, "/api", owner, "mercenary/receive", new(), "claim")));
        Assert.All(claims, r => Assert.Equal("2000", r["mercenary_rewards"]![0]!["reward_ordinary_coin"]!.GetValue<string>()));
        Assert.Equal(2000, await Coins(f.Services, owner));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE owner_user_id=@user_id AND claimed_at IS NOT NULL", owner.Id));
    }

    [Fact]
    public async Task NormalAndExpeditionRewardsShareOneAtomicClaimAndRollbackTogether()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var f = scope.Factory(b =>
        {
            clock.Enable(b);
            b.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
            b.UseSetting("Quest:EnablePublishedStages", "true");
            b.UseSetting("Quest:PublishedStageIds:0", "110110101");
            b.UseSetting("Quest:EnableBattleStartBridge", "true");
            b.UseSetting("Quest:EnableBattleFinishBridge", "true");
            b.UseSetting("Quest:EnableBattleSettlement", "true");
        });
        var p = new ProtocolTestClient(f.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await scope.SeedAsync(borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        var support = await Support(f.Services, owner, 201, gear);
        var battles = f.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var ticket = await battles.StartAsync(borrower.Id, borrower.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new(1, 101), new(3, 201) { Mercenary = new(owner.Id, 1, support.AuthId, PostgresMercenaryBorrowSnapshotLoader.Revision) }],
            "ordinary-use", clock.Now.ToUniversalTime(), CancellationToken.None, allowSameSessionRepeat: true);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, ticket.Status);
        var settled = await battles.FinishAsync(borrower.Id, borrower.SessionId, ticket.TicketId!.Value,
            "ordinary-finish", 1, clock.Now.ToUniversalTime(), _ => "{}", CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, settled.Status);
        await Post(p, "/api", borrower, "expedition/accept", Request(borrower, owner, support, false));
        clock.Now += TimeSpan.FromHours(3);
        await Post(p, "/api", borrower, "expedition/finish", Finish(borrower, false));
        await scope.ExecuteAsync("CREATE FUNCTION reject_mixed_claim() RETURNS trigger LANGUAGE plpgsql AS $$ " +
            "BEGIN RAISE EXCEPTION 'injected expedition claim failure'; END; $$; " +
            "CREATE TRIGGER reject_mixed_claim BEFORE UPDATE OF claimed_at ON mercenary_expedition_uses " +
            "FOR EACH ROW EXECUTE FUNCTION reject_mixed_claim();", owner.Id);
        var rewards = f.Services.GetRequiredService<IMercenaryRewardStore>();
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => rewards.ReceiveAsync(owner.StoreSession, "mixed", CancellationToken.None));
        Assert.Equal(0, await Coins(f.Services, owner));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses WHERE owner_user_id=@user_id AND claimed_at IS NOT NULL", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='mercenary_reward'", owner.Id));
        await scope.ExecuteAsync("DROP TRIGGER reject_mixed_claim ON mercenary_expedition_uses; DROP FUNCTION reject_mixed_claim();", owner.Id);
        var result = await Post(p, "/api", owner, "mercenary/receive", new(), "mixed");
        var row = Assert.Single(result["mercenary_rewards"]!.AsArray())!;
        Assert.Equal("2", row["use_count"]!.GetValue<string>());
        Assert.Equal("2000", row["reward_ordinary_coin"]!.GetValue<string>());
        Assert.Equal(2000, await Coins(f.Services, owner));
        Assert.True(JsonNode.DeepEquals(result, await Post(p, "/api", owner, "mercenary/receive", new(), "mixed")));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='mercenary_reward'", owner.Id));
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task MechanismCoinsAndExperienceFreezeAtDispatchAndReplayAfterRebuild(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var user = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,8903,5);" +
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
            "VALUES(@user_id,8903,0,2,100890301,1);", user.Id);
        var auth = checked((int)PermanentExpeditionPolicy.ResolveAuthId(user.Id));
        var selection = new JsonObject { ["auth_id"] = auth, ["deck_id"] = 1 };
        var request = batch ? new JsonObject { ["accept_info"] = new JsonArray(selection) } : selection;
        request["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 8903));
        var accepted = await Post(protocol, prefix, user, batch ? "expedition/accept_auto" : "expedition/accept", request, "mechanism-dispatch");
        Assert.DoesNotContain(BattleMechanismSnapshot.Field, accepted.ToJsonString());
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=8903;", user.Id);
        clock.Now += TimeSpan.FromHours(3);
        var before = await Coins(factory.Services, user);
        var route = batch ? "expedition/finish_auto" : "expedition/finish";
        var first = await Post(protocol, prefix, user, route, Finish(user, batch), "mechanism-claim");
        Assert.DoesNotContain(BattleMechanismSnapshot.Field, first.ToJsonString());
        var fixedReward = PermanentExpeditionRewardPolicy.ResolveFixedReward(1);
        Assert.Equal((fixedReward.OrdinaryCoin * 8000L / 10000).ToString(), first["reward"]!["boost_ordinary_coin"]!.ToString());
        Assert.Equal(before + fixedReward.OrdinaryCoin + fixedReward.OrdinaryCoin * 8000L / 10000, await Coins(factory.Services, user));
        if (batch)
            Assert.Equal((fixedReward.UnitExp * 8000L / 10000).ToString(),
                Assert.Single(first["reward"]!["boost_unit_exp_info"]!.AsArray())!["unit_exp"]!.ToString());
        else Assert.Equal((fixedReward.UnitExp * 8000L / 10000).ToString(), first["reward"]!["boost_unit_exp"]!.ToString());
        using var rebuilt = scope.Factory(clock.Enable);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        Assert.True(JsonNode.DeepEquals(first, await Post(next, prefix, user, route, Finish(user, batch), "mechanism-claim")));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='battle-skill-coin';", user.Id));
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task VerifiedPotentialGuestOpensOnlyItsExpeditionDeckWithoutPersistingRank(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(clock.Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(borrower.Id))[0];
        var ownerGear = (await scope.SeedAsync(owner.Id))[0];
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=3 WHERE user_id=@user_id AND unit_id=101;", borrower.Id);
        await scope.ExecuteAsync("UPDATE players SET user_rank=60 WHERE user_id=@user_id; UPDATE player_units SET level=10 WHERE user_id=@user_id AND unit_id=101;" +
            "INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,13102,5,100);", borrower.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,13102,5);", owner.Id);
        await scope.ExecuteAsync("UPDATE player_units SET level=80 WHERE user_id=@user_id AND unit_id=13102;", owner.Id);
        var support = await Support(factory.Services, owner, 13102, ownerGear);
        var request = Request(borrower, owner, support, batch, guestUnit: 13102);
        var deck = request["decks"]![0]!.AsObject();
        deck["positions"]![0]!["equipments"] = new JsonArray(new JsonObject { ["slot"] = 2, ["auth_id"] = gear });
        var route = batch ? "expedition/accept_auto" : "expedition/accept";
        var noGuest = request.DeepClone().AsObject();
        var selection = batch ? noGuest["accept_info"]![0]!.AsObject() : noGuest;
        selection.Remove("mercenary_info");
        selection.Remove("original_mercenary_info");
        selection.Remove("mercenary_use_info");
        await Error(protocol, prefix, borrower, route, noGuest, "invalid_deck_equipment_slot");
        var first = await Post(protocol, prefix, borrower, route, request, "potential-guest");
        Assert.DoesNotContain(BattleMechanismSnapshot.Field, first.ToJsonString());
        var equipped = Assert.Single(first["user_expedition_decks"]![0]!["positions"]![0]!["equipments"]!.AsArray(),
            item => item!["auth_id"]!.ToString() == gear.ToString());
        Assert.Equal("2", equipped!["slot"]!.ToString());
        Assert.Equal(3, await scope.ScalarAsync("SELECT unit_rank FROM player_units WHERE user_id=@user_id AND unit_id=101;", borrower.Id));
        Assert.True(JsonNode.DeepEquals(first, await Post(protocol, prefix, borrower, route, request, "potential-guest")));
        await using (var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var query = new Npgsql.NpgsqlCommand("SELECT deck_json FROM player_expeditions WHERE user_id=@user_id AND status=30", connection);
            query.Parameters.AddWithValue("user_id", borrower.Id);
            var frozen = JsonNode.Parse((string)(await query.ExecuteScalarAsync())!)![0]![ExpeditionStrengthSnapshot.Field]!.Deserialize<ExpeditionStrengthSnapshot>()!;
            var parameters = factory.Services.GetRequiredService<NativeUnitParameterCalculator>();
            var skills = factory.Services.GetRequiredService<UnitSkillLevelUpCatalog>();
            var equipment = factory.Services.GetRequiredService<EquipmentProtocolProjection>();
            var synonyms = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
            var progression = factory.Services.GetRequiredService<EquipmentProgressionCatalog>();
            var expected = ExpeditionStrengthSnapshot.Calculate(1,new(101,DateTimeOffset.UnixEpoch,10,0,0,3,0,false,0,0),[],
                [new(gear,11001,0,1,0,0,DateTimeOffset.UnixEpoch)],PermanentExpeditionDrops.StrengthTerms(frozen.RequestId).Attribute,
                parameters,skills,equipment,true,60,synonyms,progression);
            Assert.Equal(expected,Assert.Single(frozen.Members,m=>m.UnitId==101));
            Assert.Equal(10,await scope.ScalarAsync("SELECT level FROM player_units WHERE user_id=@user_id AND unit_id=101",borrower.Id));
            clock.Now += TimeSpan.FromHours(3);
            await scope.ExecuteAsync("UPDATE player_units SET level=1 WHERE user_id=@user_id;",borrower.Id);
            using var rebuilt = scope.Factory(clock.Enable);
            var next = new ProtocolTestClient(rebuilt.CreateClient());
            var receipt = await Post(next,prefix,borrower,batch ? "expedition/finish_auto" : "expedition/finish",Finish(borrower,batch),"potential-rating");
            Assert.Equal(frozen.SuccessType.ToString(),batch ? receipt["success_info"]![0]!["success_type"]!.ToString() : receipt["success_type"]!.ToString());
        }
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses WHERE borrower_user_id=@user_id;", borrower.Id));
    }

    private static async Task<MercenarySupportRecord> Support(IServiceProvider services, SupportTestSession owner, int unit, int gear)
    {
        MercenarySupportSelection[] selected = [new(1, unit, [new(1, gear)])];
        var store = services.GetRequiredService<IMercenarySupportStore>();
        var saved = await store.SaveAsync(new(owner.StoreSession, selected, Guid.NewGuid().ToString("N"),
            MercenarySupportPolicy.Fingerprint(selected), DateTimeOffset.UtcNow),
            rows => MercenarySupportFlowService.BuildResponse(owner.Id, rows, true).ToJsonString(), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, saved.Status);
        return Assert.Single((await store.ReadAsync(owner.StoreSession, CancellationToken.None))!);
    }

    private static JsonObject Request(SupportTestSession borrower, SupportTestSession owner, MercenarySupportRecord support,
        bool batch, int ownedUnit = 101, int guestUnit = 201)
    {
        var selection = ExpeditionMercenaryPolicyTests.Body(checked((int)owner.Id), support.AuthId, guestUnit);
        selection["mercenary_info"]!["level"] = 99999; // Must never enter frozen state.
        selection["auth_id"] = checked((int)PermanentExpeditionPolicy.ResolveAuthId(borrower.Id)); selection["deck_id"] = 1;
        var decks = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, ownedUnit));
        if (batch) return new() { ["accept_info"] = new JsonArray(selection), ["decks"] = decks };
        selection["decks"] = decks; return selection;
    }
    private static JsonObject Finish(SupportTestSession s, bool batch)
    {
        var auth = checked((int)PermanentExpeditionPolicy.ResolveAuthId(s.Id));
        return batch ? new() { ["auth_ids"] = new JsonArray(auth) } : new() { ["auth_id"] = auth };
    }
    private static JsonObject Guest(JsonObject response) => Assert.Single(response["user_expedition_requests"]!.AsArray(),
        r => r!["status"]!.GetValue<string>() == "30")!["mercenary"]!.DeepClone().AsObject();
    private static void AssertTextScalars(JsonNode node)
    {
        if (node is JsonObject obj) { foreach (var field in obj) AssertTextScalars(field.Value!); }
        else if (node is JsonArray array) { foreach (var value in array) AssertTextScalars(value!); }
        else Assert.IsType<string>(node.GetValue<string>());
    }
    private static async Task<long> Coins(IServiceProvider services, SupportTestSession s) =>
        (await services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(s.Id, CancellationToken.None)).OrdinaryCoin;
    private static async Task<JsonObject> Post(ProtocolTestClient p, string prefix, SupportTestSession s, string route, JsonObject body, string? op = null)
    {
        var r = await p.PostEncryptedAsync($"{prefix}/{route}", s.Key, body.DeepClone().AsObject(), s.UserId, s.Token, s.SessionId, operationId: op);
        Assert.True(r.StatusCode == HttpStatusCode.OK, r.Envelope.ToJsonString()); return p.DecryptResponseBody(r, s.Key);
    }
    private static async Task Error(ProtocolTestClient p, string prefix, SupportTestSession s, string route, JsonObject body, string code)
    {
        var r = await p.PostEncryptedAsync($"{prefix}/{route}", s.Key, body.DeepClone().AsObject(), s.UserId, s.Token, s.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode); Assert.Equal(code, r.Envelope["error"]!["code"]!.GetValue<string>());
    }
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 9, 6, 5, 0, 0, TimeSpan.FromHours(9));
        public override DateTimeOffset GetUtcNow() => Now.ToUniversalTime();
        public void Enable(IWebHostBuilder b)
        {
            b.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
            b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            b.UseSetting("Events:EnablePublishedEvents", "false");
            b.UseSetting("LostFlag:CompatibilityServerTime", new DateTimeOffset(2026, 9, 6, 5, 0, 0, TimeSpan.FromHours(9)).ToString("O"));
            b.ConfigureServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(this); });
        }
    }
}
