using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRaidMissionQuantityTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 6, 13, 9, 24, TimeSpan.Zero);
    private const int VictoryMission = 501510402;
    private const int ContributionMission = 501510413;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PieceCapBulkMissionFailureRollsBackEveryPieceAndClaim(string prefix)
    {
        await using var test = await Fixture.CreateAsync(prefix);
        await test.Scope.ExecuteAsync("""
            INSERT INTO player_raid_pieces(user_id,raid_id,raid_piece_element_id,rarity,cost,
                raid_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,1,101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,2998);
            """, test.Session.Id);
        var result = await test.Send("mission/reward_gain", Missions(VictoryMission, ContributionMission), "cap-mission");
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.Equal("4200", result.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("specialized_piece_capacity_reached",
            test.Protocol.DecryptResponseBody(result, test.Session.Key)["lostflag_error_reason"]!.ToString());
        Assert.Equal(2999, await test.Count("SELECT count(*) FROM player_raid_pieces WHERE user_id=@user_id;"));
        Assert.Equal(0, await test.Count("SELECT count(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id IN(501510402,501510413);"));
        Assert.Equal(0, await test.Count("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission' AND source_id IN(501510402,501510413);"));
        Assert.Equal(0, await test.Count("SELECT count(*) FROM player_operations WHERE user_id=@user_id AND operation_id='cap-mission';"));
    }

    [Theory]
    [InlineData("/api", false, false)]
    [InlineData("/api", true, true)]
    [InlineData("/api0000", false, true)]
    [InlineData("/api0000", true, false)]
    public async Task NativeQuantityCreatesIndependentPiecesAndStableSingleOrBulkReceipts(
        string prefix, bool bulk, bool legacy)
    {
        await using var test = await Fixture.CreateAsync(prefix);
        var receipts = new List<JsonObject>();
        foreach (var ids in bulk ? new[] { new[] { VictoryMission, ContributionMission } }
                     : new[] { new[] { VictoryMission }, new[] { ContributionMission } })
        {
            var operation = legacy ? null : "quantity-" + ids[0];
            var receipt = await test.Ok("mission/reward_gain", Missions(ids), operation);
            receipts.Add(receipt);
            var replay = await test.Ok("mission/reward_gain", Missions(ids), operation);
            foreach (var key in new[] { "rewards", "user_raid_pieces", "user_missions" })
                Assert.True(JsonNode.DeepEquals(receipt[key], replay[key]), key);
        }

        var pieces = receipts.SelectMany(r => r["user_raid_pieces"]!.AsArray()).OfType<JsonObject>().ToArray();
        var rewards = receipts.SelectMany(r => r["rewards"]!.AsArray()).OfType<JsonObject>().ToArray();
        Assert.Equal(3, pieces.Length);
        Assert.Equal(3, pieces.Select(p => S(p, "auth_id")).Distinct().Count());
        Assert.Equal(3, rewards.Length);
        Assert.Equal(2, rewards.Count(r => S(r, "any_id") == "102052"));
        Assert.Single(rewards, r => S(r, "any_id") == "102053");
        foreach (var reward in rewards)
        {
            Assert.Equal("7011", S(reward, "any_type"));
            Assert.Equal("1", S(reward, "any_num"));
            var piece = Assert.Single(pieces, p => S(p, "auth_id") == S(reward, "uq"));
            AssertFixedPiece(piece, S(reward, "any_id") == "102052" ? 2 : 3);
        }
        await test.AssertEconomyAsync();

        // A new operation cannot pay an already claimed mission again. Native
        // claim-all accepts paid rows but must return no additional instances.
        var paid = await test.Send("mission/reward_gain", Missions(VictoryMission, ContributionMission), "paid-again");
        Assert.Equal(HttpStatusCode.OK, paid.StatusCode);
        Assert.Empty(test.Protocol.DecryptResponseBody(paid, test.Session.Key)["rewards"]!.AsArray());
        await test.AssertEconomyAsync();

        test.Session = await MercenarySupportTestScope.LoginAsync(test.Protocol, prefix, test.Session.Uuid);
        var board = await test.Ok("mission/list");
        foreach (var id in new[] { 501510401, VictoryMission, 501510412, ContributionMission })
            Assert.Equal("3", S(FindMission(board, id), "status"));
        var top = await test.Ok("raid/top", new() { ["raid_id"] = 1 });
        var owned = top["user_raid_pieces"]!.AsArray().OfType<JsonObject>().ToArray();
        Assert.Equal(4, owned.Length);
        Assert.Equal(4, owned.Select(p => S(p, "auth_id")).Distinct().Count());
        foreach (var piece in pieces)
        {
            var persisted = Assert.Single(owned, o => S(o, "auth_id") == S(piece, "auth_id"));
            AssertFixedPiece(persisted, int.Parse(S(piece, "rarity"), CultureInfo.InvariantCulture));
        }
        await test.AssertEconomyAsync();
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LaterLedgerFailureRollsBackEveryPieceClaimAndOperation(string prefix)
    {
        await using var test = await Fixture.CreateAsync(prefix);
        await test.Scope.ExecuteAsync("""
            CREATE FUNCTION reject_quantity_reward() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.source_kind='specialized-mission' AND NEW.source_id=501510413 THEN
                    RAISE EXCEPTION 'injected later raid reward failure';
                END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER reject_quantity_reward BEFORE INSERT ON player_asset_ledger
                FOR EACH ROW EXECUTE FUNCTION reject_quantity_reward();
            """, test.Session.Id);
        var body = Missions(VictoryMission, ContributionMission);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            test.Send("mission/reward_gain", body, "quantity-rollback"));
        Assert.Equal(1, await test.Count("SELECT count(*) FROM player_raid_pieces WHERE user_id=@user_id;"));
        Assert.Equal(0, await test.Count("SELECT count(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id IN(501510402,501510413);"));
        Assert.Equal(0, await test.Count("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission' AND source_id IN(501510402,501510413);"));
        Assert.Equal(0, await test.Count("SELECT count(*) FROM player_operations WHERE user_id=@user_id AND operation_id='quantity-rollback';"));
        var board = await test.Ok("mission/list");
        Assert.Equal("2", S(FindMission(board, VictoryMission), "status"));
        Assert.Equal("2", S(FindMission(board, ContributionMission), "status"));
        await test.Scope.ExecuteAsync("DROP TRIGGER reject_quantity_reward ON player_asset_ledger; DROP FUNCTION reject_quantity_reward();", test.Session.Id);
        var retry = await test.Ok("mission/reward_gain", body, "quantity-rollback");
        Assert.Equal(3, retry["user_raid_pieces"]!.AsArray().Count);
        await test.AssertEconomyAsync();
    }

    private static JsonObject Missions(params int[] ids) => new()
    { ["mission_ids"] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()) };
    private static string S(JsonNode node, string key) => node[key]!.ToString();
    private static JsonObject FindMission(JsonObject response, int id) => response["missions"]!.AsObject()
        .SelectMany(section => section.Value!.AsArray()).OfType<JsonObject>()
        .Single(row => S(row, "mission_id") == id.ToString(CultureInfo.InvariantCulture));
    private static void AssertFixedPiece(JsonObject piece, int rarity)
    {
        Assert.Equal("1", S(piece, "raid_id"));
        Assert.Equal("205", S(piece, "raid_piece_element_id"));
        Assert.Equal("1", S(piece, "status"));
        Assert.Equal("0", S(piece, "is_locked"));
        Assert.Equal("0", S(piece, "is_in_kaleidoscope"));
        Assert.Equal(rarity.ToString(CultureInfo.InvariantCulture), S(piece, "rarity"));
        Assert.Equal(rarity.ToString(CultureInfo.InvariantCulture), S(piece, "assessment_score"));
        Assert.Equal("3", S(piece, "cost"));
        Assert.Equal("100101", S(piece, "raid_piece_effect_id"));
        Assert.Equal(rarity == 2 ? "240" : "360", S(piece, "effect_size"));
        Assert.Equal(rarity == 2 ? "720" : "1080", S(piece, "effect_value"));
    }

    private sealed class Fixture(MercenarySupportTestScope scope, WebApplicationFactory<Program> factory,
        HttpClient client, ProtocolTestClient protocol, SupportTestSession session, string prefix) : IAsyncDisposable
    {
        internal MercenarySupportTestScope Scope { get; } = scope;
        internal ProtocolTestClient Protocol { get; } = protocol;
        internal SupportTestSession Session { get; set; } = session;
        internal static async Task<Fixture> CreateAsync(string prefix)
        {
            var scope = await MercenarySupportTestScope.CreateAsync();
            var factory = scope.Factory(builder =>
            {
                builder.UseSetting("GameplayPublication:RaidId", "1");
                builder.UseSetting("GameplayPublication:EnableRaid", "true");
                builder.UseSetting("GameplayPublication:EnforceWindow", "true");
                builder.UseSetting("GameplayPublication:StartsAtUtc", Start.ToString("O"));
                builder.UseSetting("GameplayPublication:EndsAtUtc", Start.AddMonths(1).ToString("O"));
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(new FixedClock());
                });
            });
            var client = factory.CreateClient();
            var config = factory.Services.GetRequiredService<IConfiguration>();
            config["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
            config["GameplayPublication:RaidSequenceStartAtUtc"] = Start.ToString("O");
            foreach (var options in new[]
                     { factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value,
                       factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue })
            {
                options.EnableRaidMonthlyCalendar = true;
                options.RaidSequenceStartAtUtc = Start;
                options.EnforceWindow = true;
                options.EnableRaid = true;
            }
            var protocol = new ProtocolTestClient(client);
            var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var fixture = new Fixture(scope, factory, client, protocol, session, prefix);
            // Isolated fixture data is inside period 1, independent of wall clock.
            await scope.ExecuteAsync("""
                INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,
                    max_phase_no,status,remaining_boss_hp,revision,started_at,updated_at,completed_at,outcome)
                SELECT gen_random_uuid(),@user_id,1,1,1,3,3,30,0,'quantity-fixture',
                    '2026-10-06T13:10:00Z'::timestamptz,'2026-10-06T13:11:00Z'::timestamptz,
                    '2026-10-06T13:11:00Z'::timestamptz,'finished' FROM generate_series(1,9);
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                VALUES(@user_id,'quantity-contribution','specialized-event',1,1031,16,1070,'2026-10-06T13:11:00Z');
                """, session.Id);
            await fixture.Ok("mission/reward_gain", Missions(501510401, 501510412), "quantity-prerequisites");
            return fixture;
        }
        internal Task<ProtocolHttpResponse> Send(string route, JsonObject body, string? operation = null) =>
            Protocol.PostEncryptedAsync(prefix + "/" + route, Session.Key, body, Session.UserId,
                Session.Token, Session.SessionId, operationId: operation);
        internal async Task<JsonObject> Ok(string route, JsonObject? body = null, string? operation = null)
        {
            var result = await Send(route, body ?? new JsonObject(), operation);
            Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
            return Protocol.DecryptResponseBody(result, Session.Key);
        }
        internal Task<long> Count(string sql) => Scope.ScalarAsync(sql, Session.Id);
        internal async Task AssertEconomyAsync()
        {
            Assert.Equal(4, await Count("SELECT count(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=1;"));
            Assert.Equal(4, await Count("SELECT count(DISTINCT auth_id) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=1;"));
            Assert.Equal(4, await Count("SELECT count(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id IN(501510401,501510402,501510412,501510413);"));
            Assert.Equal(1, await Count("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission' AND source_id=501510402 AND assortment_type=7011 AND asset_id=102052 AND delta=2;"));
            Assert.Equal(1, await Count("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission' AND source_id=501510413 AND assortment_type=7011 AND asset_id=102053 AND delta=1;"));
            Assert.Equal(3, await Count("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission' AND assortment_type=7011;"));
            Assert.Equal(4, await Count("SELECT sum(delta) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission' AND assortment_type=7011;"));
        }
        public async ValueTask DisposeAsync()
        { client.Dispose(); factory.Dispose(); await Scope.DisposeAsync(); }
    }
    private sealed class FixedClock : TimeProvider
    { public override DateTimeOffset GetUtcNow() => Start.AddDays(1); }
}
