using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRaidRecoveryTests
{
    [Theory]
    [InlineData("/api", false, false)]
    [InlineData("/api0000", false, false)]
    [InlineData("/api", true, false)]
    [InlineData("/api0000", true, false)]
    [InlineData("/api", false, true)]
    [InlineData("/api0000", false, true)]
    [InlineData("/api", true, true)]
    [InlineData("/api0000", true, true)]
    public async Task ReloginAbandonsInterruptedRaidWithoutSpendingOrAwardingPendingPhases(
        string prefix, bool guest, bool retire)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var startsAt = DateTimeOffset.UtcNow.AddDays(-1);
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "true");
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            b.UseSetting("GameplayPublication:RaidId", "17");
            b.UseSetting("GameplayPublication:StartsAtUtc", startsAt.ToString("O"));
            b.UseSetting("GameplayPublication:EndsAtUtc", startsAt.AddMonths(1).ToString("O"));
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        foreach (var route in new[] { "user/preload", "user/home" })
            Assert.Null((await Ok(route, new()))["battle_in_progress_raid_info"]);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id); await scope.SeedAsync(owner.Id);
        await scope.ExecuteAsync("""
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,301,4,3),(@user_id,401,4,3),(@user_id,501,4,3),(@user_id,601,4,3)
            ON CONFLICT DO NOTHING;
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,19000941,10,NOW())
            ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=10;
            """, session.Id);
        var decks = new JsonArray(new[] { 101, 301, 401, 501, 601 }.Select((unit, i) =>
            (JsonNode)ExpeditionDeckPolicyTests.Deck(i + 1, unit)).ToArray());
        await Ok("deck/save_raid_decks", new() { ["deck_group_id"] = 1, ["decks"] = decks.DeepClone() }, "save");
        JsonObject? use = null;
        if (guest)
        {
            var support = await PostgresGameplayMercenaryTests.Save(factory.Services, owner, 201);
            var split = new JsonObject
            {
                ["mercenary_use_info"] = new JsonObject { ["user_id"] = (int)owner.Id,
                    ["mercenary_id"] = 1, ["auth_id"] = support.AuthId, ["pos"] = 6 },
                ["mercenary_info"] = new JsonObject { ["unit_id"] = 201 }
            };
            use = split["mercenary_use_info"]!.DeepClone().AsObject();
            GameplayMercenarySelection.Attach(decks[1]!["positions"]!.AsArray(), split, session.Id);
        }
        await Ok("raidboss/battle_start", Start(1, 1), "start-1");
        await Ok("raidboss/battle_finish", Finish(1), "finish-1");
        var interrupted = await Ok("raidboss/battle_start", Start(2, 2), "start-2");
        var battleId = interrupted["user_raid_boss_battle"]!["battle_id"]!.ToString();
        foreach (var route in new[] { "user/preload", "user/home" })
            Assert.Null((await Ok(route, new()))["battle_in_progress_raid_info"]);
        Assert.Equal(10, await scope.ScalarAsync("SELECT status FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);

        if (guest) await scope.ExecuteAsync("UPDATE player_raid_boss_battles SET updated_at=NOW()+INTERVAL '1 day' WHERE user_id=@user_id;", session.Id);
        var old = session;
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        foreach (var route in new[] { "user/preload", "user/home", "user/home" })
            Assert.Null((await Ok(route, new()))["battle_in_progress_raid_info"]);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND outcome='retired' AND status=3 AND result_json->>'reward_discarded'='true';", session.Id));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(10, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", session.Id));
        Assert.Equal(guest ? 1 : 0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND mode='raid';", session.Id));
        var stale = await protocol.PostEncryptedAsync(prefix + "/raidboss/battle_finish", old.Key, Finish(2), old.UserId, old.Token, old.SessionId);
        Assert.NotEqual(HttpStatusCode.OK, stale.StatusCode);
        var replayedStart = await Post("raidboss/battle_start", Start(2, 2), "start-2");
        Assert.Equal(guest ? "invalid_raid_phase" : "raid_battle_interrupted", replayedStart.Envelope["error"]!["code"]!.ToString());
        if (retire)
        {
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            Assert.Null((await Ok("user/preload", new()))["battle_in_progress_raid_info"]);
            Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        }
        var restarted = await Ok("raidboss/battle_start", Start(1, 1), "restart-new-run");
        Assert.NotEqual(battleId, restarted["user_raid_boss_battle"]!["battle_id"]!.ToString());
        Assert.Equal("1", restarted["user_raid_boss_battle"]!["current_phase_no"]!.ToString());
        JsonObject Start(int phase, int deck)
        {
            var body = new JsonObject { ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
                ["deck"] = new JsonObject { ["deck_group_id"] = 1, ["deck_id"] = deck }, ["decks"] = decks.DeepClone() };
            if (use is not null) body["mercenary_use_info"] = use.DeepClone();
            return body;
        }
        Task<ProtocolHttpResponse> Post(string route, JsonObject body, string? operation = null) =>
            protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body, session.UserId, session.Token, session.SessionId, operationId: guest ? null : operation);
        async Task<JsonObject> Ok(string route, JsonObject body, string? operation = null)
        {
            var response = await Post(route, body, operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, route + ": " + response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api", false, 1)]
    [InlineData("/api0000", false, 1)]
    [InlineData("/api", true, 1)]
    [InlineData("/api0000", true, 1)]
    [InlineData("/api", false, 17)]
    [InlineData("/api0000", false, 17)]
    public async Task LoginAbandonsFirstPhaseAndExistingBreakAcrossPeriodsWithoutCost(string prefix, bool phaseBreak, int raidId)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var anchor = now.AddMonths(1 - raidId).AddDays(-1);
        var clock = new RecoveryClock(now);
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "true");
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            b.UseSetting("GameplayPublication:RaidId", "1");
            b.UseSetting("GameplayPublication:StartsAtUtc", anchor.ToString("O"));
            b.UseSetting("GameplayPublication:EndsAtUtc", anchor.AddMonths(1).ToString("O"));
            b.ConfigureServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock); });
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        factory.Services.GetRequiredService<IConfiguration>()["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
        factory.Services.GetRequiredService<IConfiguration>()["GameplayPublication:RaidSequenceStartAtUtc"] = anchor.ToString("O");
        foreach (var options in new[] { factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value,
            factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue })
        { options.EnableRaidMonthlyCalendar = true; options.RaidSequenceStartAtUtc = anchor; }
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        var start = new JsonObject { ["raid_id"] = raidId, ["raid_level"] = 11, ["phase_no"] = 1, ["deck_id"] = 1,
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 101)) };
        var started = await Ok("raidboss/battle_start", start);
        if (phaseBreak)
        {
            var finish = Finish(1); finish["raid_id"] = raidId; finish["raid_level"] = 11;
            await Ok("raidboss/battle_finish", finish);
        }
        if (raidId == 1 && !phaseBreak)
            await scope.ExecuteAsync("UPDATE player_raid_boss_battles SET result_json=result_json-'_raid_attempt_session' WHERE user_id=@user_id;", session.Id);
        var before = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind LIKE 'raid%';", session.Id);
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        foreach (var route in new[] { "user/preload", "user/home" })
            Assert.Null((await Ok(route, new()))["battle_in_progress_raid_info"]);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND outcome='retired' AND result_json->>'reward_discarded'='true';", session.Id));
        clock.Now = anchor.AddMonths(raidId);
        foreach (var route in new[] { "user/preload", "user/home" })
            Assert.Null((await Ok(route, new()))["battle_in_progress_raid_info"]);
        clock.Now = anchor.AddMonths(raidId).AddDays(raidId == 17 ? 11 : 7);
        foreach (var route in new[] { "user/preload", "user/home" })
            Assert.Null((await Ok(route, new()))["battle_in_progress_raid_info"]);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        Assert.Equal(before, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind LIKE 'raid%';", session.Id));
        clock.Now = anchor.AddMonths(18);
        Assert.Null((await Ok("user/preload", new()))["battle_in_progress_raid_info"]);
        async Task<JsonObject> Ok(string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body,
                session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, route + ": " + response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    private sealed class RecoveryClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static JsonObject Finish(int phase) => new()
    {
        ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
        ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0,
            ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
    };
}
