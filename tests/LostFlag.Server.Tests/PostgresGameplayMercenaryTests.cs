using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresGameplayMercenaryTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TotalWarGuestFreezesAuthoritativeStatsAndRestoresAfterOwnerReplacement(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.ConfigureServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(new Clock()); });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id);
        await scope.SeedAsync(owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4) ON CONFLICT DO NOTHING;", borrower.Id);
        var support = await Save(factory.Services, owner, 201);
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();
        var stage = catalog.Phases(1)[0].StageIds[0];
        var body = new JsonObject { ["stage_id"] = stage, ["deck"] = ExpeditionDeckPolicyTests.Deck(1,101,0) };
        body["deck"]!.AsObject().Remove("ruin_id");
        body["mercenary_use_info"] = new JsonObject { ["user_id"] = (int)owner.Id, ["mercenary_id"] = 1, ["auth_id"] = support.AuthId, ["pos"] = 2 };
        body["mercenary_info"] = new JsonObject { ["unit_id"] = 201, ["level"] = 99999, ["total_power"] = int.MaxValue };
        await Ok("totalwar/battle_start", body);
        await Ok("totalwar/battle_start", body);
        await Save(factory.Services, owner, 101);
        var score = new JsonObject { ["chunk_36_25"] = 0L, ["chunk_24_13"] = 0L, ["chunk_12_1"] = 15000000L };
        var finish = new JsonObject { ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stage,
            ["boss_level"] = 1, ["score"] = score.DeepClone(), ["in_battle_detail"] = new JsonObject
            { ["score"] = score, ["boss_level"] = 1, ["used_cost"] = 0, ["remaining_time_limit"] = 0, ["mvp_unit_id"] = 201 } };
        var result = await Ok("totalwar/battle_finish", finish);
        Assert.True(SameBattleReceipt(result, await Ok("totalwar/battle_finish", finish)));
        var deck = result["user_totalwar_stage_deck_info"]!["deck"]!;
        var guest = Assert.Single(deck["positions"]!.AsArray(), p => p!["mercenary"] is not null)!["mercenary"]!;
        Assert.Equal("201", guest["mercenary_info"]!["unit_id"]!.ToString());
        Assert.NotEqual("99999", guest["mercenary_info"]!["level"]!.ToString());
        Assert.NotEqual(int.MaxValue.ToString(), guest["mercenary_info"]!["total_power"]!.ToString());
        Assert.Equal(support.AuthId.ToString(), guest["auth_id"]!.ToString());
        Assert.NotNull(deck["mercenary_user_info"]);
        borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix, borrower.Uuid);
        var top = await Ok("totalwar/top");
        Assert.True(SameBattleReceipt(deck, Assert.Single(top["user_totalwar_stage_deck_infos"]!.AsArray())!["deck"]));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        var otherOwner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(otherOwner.Id);
        var otherSupport = await Save(factory.Services, otherOwner, 201);
        var nextStage = catalog.Phases(1)[0].StageIds[1];
        var next = new JsonObject { ["stage_id"] = nextStage, ["deck"] = ExpeditionDeckPolicyTests.Deck(2,301,0) };
        next["deck"]!.AsObject().Remove("ruin_id"); AddSplit(next, otherOwner, otherSupport, 201);
        var rejected = await protocol.PostEncryptedAsync(prefix + "/totalwar/battle_start", borrower.Key, next, borrower.UserId, borrower.Token, borrower.SessionId);
        Assert.NotEqual(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Contains("totalwar_stage_mercenary_used", rejected.Envelope.ToJsonString());
        next.Remove("mercenary_info"); next.Remove("mercenary_use_info");
        await Ok("totalwar/battle_start", next);
        var nextFinish = finish.DeepClone().AsObject(); nextFinish["stage_id"] = nextStage;
        nextFinish["in_battle_detail"]!["mvp_unit_id"] = 301;
        await Ok("totalwar/battle_finish", nextFinish);
        var commit = new JsonObject { ["totalwar_id"] = 1, ["event_phase"] = 1 };
        Assert.True(SameBattleReceipt(await Ok("totalwar/commit_score", commit), await Ok("totalwar/commit_score", commit)));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        var rewards = factory.Services.GetRequiredService<IMercenaryRewardStore>();
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => rewards.ReceiveAsync(owner.StoreSession, "totalwar-reward", CancellationToken.None)));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE owner_user_id=@user_id AND claimed_at IS NOT NULL;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id));

        async Task<JsonObject> Ok(string route, JsonObject? request = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, borrower.Key, request ?? new(),
                borrower.UserId, borrower.Token, borrower.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, borrower.Key);
        }
    }

    [Theory]
    [InlineData("/api", 0)]
    [InlineData("/api0000", 0)]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 2)]
    [InlineData("/api", 3)]
    [InlineData("/api0000", 3)]
    [InlineData("/api", 4)]
    [InlineData("/api0000", 4)]
    public async Task RuinFailureRetreatAndReplayDoNotConsumeBorrowThenVictoryConsumesOnce(string prefix, int result)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("Ruin:EnableExploration", "true");
            b.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id); await scope.SeedAsync(owner.Id);
        var support = await Save(factory.Services, owner, 201);
        var body = new JsonObject { ["ruin_id"] = 101, ["ruin_level"] = 1, ["prologue_unit_id"] = 101,
            ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101,
                ["equipments"] = new JsonArray() }) };
        AddSplit(body, owner, support, 201);
        var first = await Ok("ruin/battle_start", body, "start-failed");
        Assert.True(SameBattleReceipt(first, await Ok("ruin/battle_start", body, "start-failed")));
        Assert.Empty((await Ok("friend/mercenary_list", new(), "directory-active"))["user_mercenary_use_infos"]!.AsArray());
        var failed = await Ok("ruin/battle_finish", new() { ["battle_result_type"] = result }, "finish-failed");
        Assert.True(SameBattleReceipt(failed, await Ok("ruin/battle_finish", new() { ["battle_result_type"] = result }, "finish-failed")));
        Assert.Empty((await Ok("friend/mercenary_list", new(), "directory-failed"))["user_mercenary_use_infos"]!.AsArray());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        await Ok("ruin/battle_start", body, "start-victory");
        var victory = await Ok("ruin/battle_finish", new() { ["battle_result_type"] = 1 }, "finish-victory");
        Assert.True(SameBattleReceipt(victory, await Ok("ruin/battle_finish", new() { ["battle_result_type"] = 1 }, "finish-victory")));
        var use = Assert.Single((await Ok("friend/mercenary_list", new(), "directory-victory"))["user_mercenary_use_infos"]!.AsArray())!;
        Assert.Equal("1", use["use_count"]!.ToString());
        Assert.NotEmpty(use["last_use_time_ruin"]!.ToString());
        var blocked = await protocol.PostEncryptedAsync(prefix + "/ruin/battle_start", borrower.Key, body,
            borrower.UserId, borrower.Token, borrower.SessionId, operationId: "start-blocked");
        Assert.Contains("ruin_mercenary_used", blocked.Envelope.ToJsonString());
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));

        async Task<JsonObject> Ok(string route, JsonObject request, string operation)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, borrower.Key, request,
                borrower.UserId, borrower.Token, borrower.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, borrower.Key);
        }
    }

    [Theory]
    [InlineData("/api", false, false)]
    [InlineData("/api0000", false, false)]
    [InlineData("/api", true, false)]
    [InlineData("/api0000", true, false)]
    [InlineData("/api", true, true)]
    [InlineData("/api0000", true, true)]
    public async Task RaidRetreatIncludingPaidPartialClearAllowsSameSupportAgain(string prefix, bool clearPhase, bool paid)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "false");
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            b.UseSetting("GameplayPublication:RaidId", "17");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id); await scope.SeedAsync(owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4),(@user_id,401,4) ON CONFLICT DO NOTHING; INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,2201,19000941,10,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=10;", borrower.Id);
        var support = await Save(factory.Services, owner, 201);
        var decks = new JsonArray(new[] {101,301,401}.Select((unit,index) => (JsonNode)ExpeditionDeckPolicyTests.Deck(index+1,unit,0)).ToArray());
        var split = new JsonObject(); AddSplit(split, owner, support, 201);
        GameplayMercenarySelection.Attach(decks[0]!["positions"]!.AsArray(), split, borrower.Id);
        var start = new JsonObject { ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = 1,
            ["deck"] = new JsonObject { ["deck_group_id"] = 1, ["deck_id"] = 1 }, ["decks"] = decks,
            ["mercenary_use_info"] = split["mercenary_use_info"]!.DeepClone() };
        await Ok("raidboss/battle_start", start, "start-retreat");
        Assert.Empty((await Ok("friend/mercenary_list", new(), "active-list"))["user_mercenary_use_infos"]!.AsArray());
        if (clearPhase)
            await Ok("raidboss/battle_finish", new() { ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = 1,
                ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0, ["berserk_gauge"] = 0,
                    ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() } }, "phase-one");
        var retireBody = new JsonObject { ["raid_id"] = 17, ["is_use_ticket"] = paid ? 1 : 0 };
        var retired = await Ok("raidboss/battle_retire", retireBody, "retire");
        Assert.True(SameBattleReceipt(retired, await Ok("raidboss/battle_retire", retireBody, "retire")));
        Assert.Empty((await Ok("friend/mercenary_list", new(), "retreat-list"))["user_mercenary_use_infos"]!.AsArray());
        Assert.Equal(paid ? 1 : 0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        await Ok("raidboss/battle_start", start, "start-again");
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        await Ok("raidboss/battle_retire", new() { ["raid_id"] = 17, ["is_use_ticket"] = 0 }, "cleanup-retreat");
        var rewards = await factory.Services.GetRequiredService<IMercenaryRewardStore>().ReceiveAsync(owner.StoreSession, "claim", CancellationToken.None);
        var rows = JsonNode.Parse(rewards.ResponseJson!)!["mercenary_rewards"]!.AsArray();
        if (paid) Assert.Equal("1000", Assert.Single(rows)!["reward_ordinary_coin"]!.ToString());
        else Assert.Empty(rows);

        async Task<JsonObject> Ok(string route, JsonObject request, string operation)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, borrower.Key, request,
                borrower.UserId, borrower.Token, borrower.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, borrower.Key);
        }
    }

    internal static async Task<MercenarySupportRecord> Save(IServiceProvider services, SupportTestSession owner, int unit)
    {
        MercenarySupportPolicy.TryNormalize([new(1, unit, [])], out var normalized);
        var store = services.GetRequiredService<IMercenarySupportStore>();
        var result = await store.SaveAsync(new(owner.StoreSession, normalized, Guid.NewGuid().ToString("N"),
            MercenarySupportPolicy.Fingerprint(normalized), DateTimeOffset.UtcNow),
            rows => MercenarySupportFlowService.BuildResponse(owner.Id, rows, true).ToJsonString(), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, result.Status);
        return Assert.Single((await store.ReadAsync(owner.StoreSession, CancellationToken.None))!);
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task RuinGuestIsFrozenExcludedFromExplorationAndHonorsDailyLimitSwitch(string prefix, bool enableDailyLimit)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("Ruin:EnableExploration", "true");
            b.UseSetting("Mercenary:EnableDailyBorrowLimit", enableDailyLimit.ToString());
            b.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id); await scope.SeedAsync(owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4) ON CONFLICT DO NOTHING;", borrower.Id);
        var support = await Save(factory.Services, owner, 201);
        var body = new JsonObject { ["ruin_id"] = 101, ["ruin_level"] = 1, ["prologue_unit_id"] = 201,
            ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 301, ["equipments"] = new JsonArray(), ["mercenary"] = null }) };
        AddSplit(body, owner, support, 201);
        var start = await Ok("ruin/battle_start", body);
        Assert.True(SameBattleReceipt(start, await Ok("ruin/battle_start", body)));
        Assert.Equal("201", start["prologues"]!["ally"]!["unit_id"]!.ToString());
        var replacement = await Save(factory.Services, owner, 101);
        var finish = new JsonObject { ["battle_result_type"] = 1 };
        Assert.True(SameBattleReceipt(await Ok("ruin/battle_finish", finish), await Ok("ruin/battle_finish", finish)));
        var exploration = await Ok("ruin/exploration_start", new() { ["is_update"] = true });
        Assert.NotNull(exploration["running_user_ruins"]);
        Assert.Equal(1, await scope.ScalarAsync("SELECT jsonb_array_length(deck_json->'units') FROM player_ruin_explorations WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(201, await scope.ScalarAsync("SELECT (snapshot->'mercenary'->'mercenary_info'->>'unit_id')::bigint FROM player_ruin_battles WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        AddSplit(body, owner, replacement, 101); body["prologue_unit_id"] = 301; body["ruin_level"] = 2;
        var blocked = await Post("ruin/battle_start", body);
        if (enableDailyLimit)
        {
            Assert.NotEqual(HttpStatusCode.OK, blocked.StatusCode);
            Assert.Contains("ruin_mercenary_used", blocked.Envelope.ToJsonString());
        }
        else
        {
            Assert.True(blocked.StatusCode == HttpStatusCode.OK, blocked.Envelope.ToJsonString());
            await Ok("ruin/battle_finish", finish);
        }
        borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix, borrower.Uuid);
        var list = await Ok("friend/mercenary_list");
        var use = Assert.Single(list["user_mercenary_use_infos"]!.AsArray());
        if (enableDailyLimit) Assert.NotEmpty(use!["last_use_time_ruin"]!.ToString());
        else Assert.Equal("", use!["last_use_time_ruin"]!.ToString());
        Assert.Equal(replacement.AuthId.ToString(), use["auth_id"]!.ToString());
        var rewards = factory.Services.GetRequiredService<IMercenaryRewardStore>();
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => rewards.ReceiveAsync(owner.StoreSession, "ruin-reward", CancellationToken.None)));
        Assert.Equal(enableDailyLimit ? 1 : 2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE owner_user_id=@user_id AND claimed_at IS NOT NULL;", owner.Id));

        Task<ProtocolHttpResponse> Post(string route, JsonObject? request = null) => protocol.PostEncryptedAsync(prefix + "/" + route,
            borrower.Key, request ?? new(), borrower.UserId, borrower.Token, borrower.SessionId);
        async Task<JsonObject> Ok(string route, JsonObject? request = null)
        {
            var response = await Post(route, request);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, borrower.Key);
        }
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task RaidGuestIsConsumedOnlyWhenItsDeckSortiesAndHonorsDailyLimitSwitch(string prefix, bool enableDailyLimit)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "false");
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            b.UseSetting("GameplayPublication:RaidId", "17");
            b.UseSetting("Mercenary:EnableDailyBorrowLimit", enableDailyLimit.ToString());
        });
        using var client = factory.CreateClient(); var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id); await scope.SeedAsync(owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4),(@user_id,401,4),(@user_id,501,4),(@user_id,601,4),(@user_id,701,4),(@user_id,801,4) ON CONFLICT DO NOTHING; INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at) VALUES(@user_id,2201,19000941,10,NOW()) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=10;", borrower.Id);
        var support = await Save(factory.Services, owner, 201);
        var decks = new JsonArray(new[] {101,301,401}.Select((unit,index) => (JsonNode)ExpeditionDeckPolicyTests.Deck(index+1,unit,0)).ToArray());
        // The native sixth slot adds support to five owned raid participants.
        foreach (var (unit, pos) in new[] { (501, 2), (601, 3), (701, 4), (801, 5) })
            decks[1]!["positions"]!.AsArray().Add(new JsonObject
                { ["pos"] = pos, ["unit_id"] = unit, ["equipments"] = new JsonArray() });
        var split = new JsonObject(); AddSplit(split, owner, support, 201);
        split["mercenary_use_info"]!["pos"] = 6;
        GameplayMercenarySelection.Attach(decks[1]!["positions"]!.AsArray(), split, borrower.Id);
        for (var phase = 1; phase <= 3; phase++)
        {
            var start = new JsonObject { ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
                ["deck"] = new JsonObject { ["deck_group_id"] = 1, ["deck_id"] = phase }, ["decks"] = decks.DeepClone() };
            // Native Raid reports the support across all included decks,
            // including phases using a different selected deck.
            start["mercenary_use_info"] = split["mercenary_use_info"]!.DeepClone();
            var responses = await Task.WhenAll(Ok("raidboss/battle_start", start), Ok("raidboss/battle_start", start));
            Assert.True(SameBattleReceipt(responses[0], responses[1]));
            var guestDeck = Assert.Single(responses[0]["user_raid_boss_battle"]!["temporary_decks"]!.AsArray()
                .OfType<JsonObject>(), d => d["deck_id"]!.ToString() == "2");
            var frozenPositions = guestDeck["positions"]!.AsArray();
            Assert.Equal(6, frozenPositions.Count);
            Assert.Equal(5, frozenPositions.OfType<JsonObject>().Count(p => p["unit_id"]!.ToString() != "0"));
            var frozenGuest = Assert.Single(frozenPositions.OfType<JsonObject>(), p => p["mercenary"] is not null);
            Assert.Equal("6", frozenGuest["pos"]!.ToString());
            Assert.Equal("201", frozenGuest["mercenary"]!["mercenary_info"]!["unit_id"]!.ToString());
            Assert.Equal(phase == 1 ? 0 : 1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));
            if (phase == 1) await Save(factory.Services, owner, 101);
            var finish = new JsonObject { ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
                ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0, ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() } };
            Assert.True(SameBattleReceipt(await Ok("raidboss/battle_finish", finish), await Ok("raidboss/battle_finish", finish)));
        }
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND settled_at IS NOT NULL;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", owner.Id));
        Assert.Equal(9, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", borrower.Id));

        var ranking = await Ok("raid/max_level_ranking_detail", new JsonObject
            { ["raid_id"] = 17, ["rank_top"] = 1, ["rank_bottom"] = 100 });
        var record = Assert.Single(ranking["max_level_ranking"]!["records"]!.AsArray());
        var rankedDeck = record!["deck_infos"]!.AsArray()[1]!;
        Assert.Equal(6, rankedDeck["positions"]!.AsArray().Count);

        var replacement = await Save(factory.Services, owner, 201);
        var nextDecks = new JsonArray(new[] {101,301,401}.Select((unit,index) => (JsonNode)ExpeditionDeckPolicyTests.Deck(index+1,unit,0)).ToArray());
        var nextSplit = new JsonObject(); AddSplit(nextSplit, owner, replacement, 201);
        GameplayMercenarySelection.Attach(nextDecks[0]!["positions"]!.AsArray(), nextSplit, borrower.Id);
        var nextStart = new JsonObject { ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = 1,
            ["deck"] = new JsonObject { ["deck_group_id"] = 1, ["deck_id"] = 1 }, ["decks"] = nextDecks,
            ["mercenary_use_info"] = nextSplit["mercenary_use_info"]!.DeepClone() };
        var nextResponse = await protocol.PostEncryptedAsync(prefix + "/raidboss/battle_start", borrower.Key,
            nextStart, borrower.UserId, borrower.Token, borrower.SessionId);
        if (enableDailyLimit)
        {
            Assert.Equal(HttpStatusCode.BadRequest, nextResponse.StatusCode);
            Assert.Contains("raid_mercenary_used", nextResponse.Envelope.ToJsonString());
        }
        else Assert.True(nextResponse.StatusCode == HttpStatusCode.OK, nextResponse.Envelope.ToJsonString());
        Assert.Equal(enableDailyLimit ? 1 : 2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));

        async Task<JsonObject> Ok(string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, borrower.Key, body, borrower.UserId, borrower.Token, borrower.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, borrower.Key);
        }
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task RaidSkipGuestUsesFrozenSupportOnceAndHonorsDailyLimitSwitch(string prefix, bool enableDailyLimit)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "false");
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            b.UseSetting("GameplayPublication:RaidId", "17");
            b.UseSetting("Mercenary:EnableDailyBorrowLimit", enableDailyLimit.ToString());
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(borrower.Id); await scope.SeedAsync(owner.Id);
        var support = await Save(factory.Services, owner, 201);
        await scope.ExecuteAsync("UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id; INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,301,4,3) ON CONFLICT DO NOTHING;", borrower.Id);
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,
                max_phase_no,status,remaining_boss_hp,revision,started_at,updated_at,completed_at,outcome)
            VALUES(gen_random_uuid(),@user_id,17,1,1,3,3,30,0,'skip-fixture',NOW(),NOW(),NOW(),'finished');
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,
                '{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}'::jsonb,
                'specialized-decks-local/v1');
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,2,
                '{"DeckId":2,"Positions":[{"Pos":1,"UnitId":301,"Equipments":[]}]}'::jsonb,
                'specialized-decks-local/v1');
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,19000941,10,NOW()),(@user_id,2201,30000006,10,NOW())
            ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=10;
            """, borrower.Id);
        var body = new JsonObject { ["raid_id"] = 17, ["raid_level"] = 1, ["deck_id"] = 1,
            ["skip_num"] = 1, ["mercenary_deck_id"] = 2 };
        AddSplit(body, owner, support, 201);
        var first = await Post(body, "skip-guest");
        Assert.True(first.StatusCode == HttpStatusCode.OK, first.Envelope.ToJsonString());
        var reply = protocol.DecryptResponseBody(first, borrower.Key);
        Assert.True(SameBattleReceipt(reply, protocol.DecryptResponseBody(await Post(body, "skip-guest"), borrower.Key)));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND mode='raid' AND settled_at IS NOT NULL;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id));
        Assert.Equal(900, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=301;", borrower.Id));
        var blocked = await Post(body, "skip-guest-again");
        if (enableDailyLimit)
        {
            Assert.NotEqual(HttpStatusCode.OK, blocked.StatusCode);
            Assert.Contains("raid_mercenary_used", blocked.Envelope.ToJsonString());
        }
        else Assert.True(blocked.StatusCode == HttpStatusCode.OK, blocked.Envelope.ToJsonString());
        Assert.Equal(enableDailyLimit ? 9 : 8, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=30000006;", borrower.Id));
        Assert.Equal(enableDailyLimit ? 1 : 2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND mode='raid' AND settled_at IS NOT NULL;", borrower.Id));

        Task<ProtocolHttpResponse> Post(JsonObject request, string operation) =>
            protocol.PostEncryptedAsync(prefix + "/raidboss/battle_skip", borrower.Key, request,
                borrower.UserId, borrower.Token, borrower.SessionId, operationId: operation);
    }

    private static bool SameBattleReceipt(JsonNode? first, JsonNode? second)
    {
        // The shared protocol exit refreshes stamina and the empty-birthday
        // fallback on every request, including replay. Compare durable gameplay.
        var a = first?.DeepClone(); var b = second?.DeepClone();
        foreach (var body in new[] { a, b })
            if (body?["user_status"] is JsonObject status)
                foreach (var field in new[] { "stamina", "max_stamina", "stamina_last_recovery_time", "stamina_full_recovery_time", "birthday" })
                    status.Remove(field);
        Assert.True(JsonNode.DeepEquals(a, b), $"Replay changed durable gameplay: {a} / {b}");
        return true;
    }

    private static void AddSplit(JsonObject body, SupportTestSession owner, MercenarySupportRecord support, int unit)
    {
        body["mercenary_use_info"] = new JsonObject { ["user_id"] = (int)owner.Id, ["mercenary_id"] = 1, ["auth_id"] = support.AuthId, ["pos"] = 2 };
        body["mercenary_info"] = new JsonObject { ["unit_id"] = unit, ["level"] = 99999, ["total_power"] = int.MaxValue };
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 2, 0, 0, 0, TimeSpan.Zero);
    }
}
