using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinRescueTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task StaleSupportRefreshesAndRecoversWithoutLosingCommission(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var lender = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("UPDATE players SET user_name='Ruin Lender',user_rank=42 WHERE user_id=@user_id;", lender.Id);
        var mirrors = await Seed(scope, owner);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,12001,5,50);", lender.Id);
        await PostgresGameplayMercenaryTests.Save(factory.Services, lender, 12001);
        var low = Math.Min(owner.Id, lender.Id); var high = Math.Max(owner.Id, lender.Id);
        await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision) VALUES({low},{high},TRUE,'friend-relationships-local/v1');", owner.Id);
        async Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/rescue/" + route, user.Key, body,
                user.UserId, user.Token, user.SessionId);
            Assert.True(response.Envelope["error"] is null, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, user.Key);
        }
        async Task Reject(string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/rescue/" + route, helper.Key, body,
                helper.UserId, helper.Token, helper.SessionId);
            Assert.True(response.Envelope["error"] is JsonObject, response.Envelope.ToJsonString());
            Assert.Equal("4200", response.Envelope["error"]!["code"]!.ToString());
            Assert.Equal("rescue_mercenary_unavailable", response.Envelope["error"]!["reason"]!.ToString());
            Assert.Equal("50", response.Envelope["error"]!["btns"]![0]!["type"]!.ToString());
            Assert.Equal("代行助战不可用", response.Envelope["error"]!["cap"]!.ToString());
        }
        JsonObject Choice(JsonObject support) => new() { ["deck_id"] = 1, ["pos"] = 6,
            ["mercenary_id"] = support["mercenary_id"]!.DeepClone(), ["auth_id"] = support["auth_id"]!.DeepClone() };
        var posted = await Run(owner, "post_request", Post(60));
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        await Run(helper, "accept", identity);
        var list = await Run(helper, "mercenary_list_for_accept", new());
        var old = list["mercenaries"]!.AsArray().OfType<JsonObject>().Single(row => row["user_id"]!.ToString() == lender.Id.ToString());
        Assert.Equal("Ruin Lender", old["user_name"]!.ToString());
        Assert.Equal("42", old["user_rank"]!.ToString());
        Assert.NotNull(old["last_login_desc_order_id"]);
        var staleChoice = Choice(old);
        await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]), ["mercenary"] = staleChoice.DeepClone() });
        await scope.ExecuteAsync("UPDATE player_mercenary_supports SET auth_id=DEFAULT WHERE user_id=@user_id AND mercenary_id=1;", lender.Id);
        await Reject("battle_start", new() { ["stage_id"] = 0, ["deck_id"] = 1 });
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", owner.Id));
        // Cultivation holds the same lender asset lock. The refresh must wait
        // and then capture its coherent committed state, never mixed reads.
        await using var cultivation = new NpgsqlConnection(scope.ConnectionString);
        await cultivation.OpenAsync();
        await using var cultivationTx = await cultivation.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(cultivation, cultivationTx, lender.Id, default);
        await using (var update = new NpgsqlCommand("UPDATE player_units SET level=60 WHERE user_id=@user AND unit_id=12001;", cultivation, cultivationTx))
        {
            update.Parameters.AddWithValue("user", lender.Id);
            await update.ExecuteNonQueryAsync();
        }
        await using (var updateProfile = new NpgsqlCommand("UPDATE players SET user_name='Updated Lender',user_rank=43 WHERE user_id=@user;", cultivation, cultivationTx))
        {
            updateProfile.Parameters.AddWithValue("user", lender.Id);
            await updateProfile.ExecuteNonQueryAsync();
        }
        var refreshing = Run(helper, "mercenary_list_for_accept", new());
        await Task.Delay(150);
        Assert.False(refreshing.IsCompleted);
        await cultivationTx.CommitAsync();
        var refreshed = await refreshing.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.DoesNotContain(refreshed["mercenaries"]!.AsArray().OfType<JsonObject>(), row => row["auth_id"]!.ToString() == old["auth_id"]!.ToString());
        await Reject("battle_start", new() { ["stage_id"] = 0, ["deck_id"] = 1 });
        await Reject("save_decks", new() { ["decks"] = Deck(201, mirrors[0]), ["mercenary"] = staleChoice.DeepClone(), ["is_not_recalculate"] = true });
        var fresh = refreshed["mercenaries"]!.AsArray().OfType<JsonObject>().Single(row => row["user_id"]!.ToString() == lender.Id.ToString());
        Assert.Equal("60", fresh["mercenary_info"]!["level"]!.ToString());
        Assert.Equal("Updated Lender", fresh["user_name"]!.ToString());
        Assert.Equal("43", fresh["user_rank"]!.ToString());
        Assert.NotNull(fresh["last_login_desc_order_id"]);
        await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]), ["mercenary"] = Choice(fresh) });
        await scope.ExecuteAsync("UPDATE player_units SET level=70 WHERE user_id=@user_id AND unit_id=12001;", lender.Id);
        var again = await Run(helper, "mercenary_list_for_accept", new());
        Assert.Equal("60", again["mercenaries"]!.AsArray().OfType<JsonObject>().Single(row => row["user_id"]!.ToString() == lender.Id.ToString())["mercenary_info"]!["level"]!.ToString());
        await Run(helper, "battle_start", new() { ["stage_id"] = 0, ["deck_id"] = 1, ["prologue_unit_id"] = 201 });
        Assert.Equal(long.Parse(fresh["auth_id"]!.ToString()), await scope.ScalarAsync("SELECT (snapshot->'mercenary'->>'auth_id')::bigint FROM player_ruin_battles WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(60, await scope.ScalarAsync("SELECT (snapshot->'mercenary'->'mercenary_info'->>'level')::bigint FROM player_ruin_battles WHERE user_id=@user_id;", owner.Id));
        // A failed attempt remains editable, including a lender change before retry.
        await Run(helper, "battle_finish", new() { ["battle_result_type"] = 2 });
        await scope.ExecuteAsync("UPDATE player_mercenary_supports SET auth_id=DEFAULT WHERE user_id=@user_id AND mercenary_id=1;", lender.Id);
        var retryList = await Run(helper, "mercenary_list_for_accept", new());
        var retrySupport = retryList["mercenaries"]!.AsArray().OfType<JsonObject>().Single(row => row["user_id"]!.ToString() == lender.Id.ToString());
        Assert.NotEqual(fresh["auth_id"]!.ToString(), retrySupport["auth_id"]!.ToString());
        await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]), ["mercenary"] = Choice(retrySupport) });
        await Run(helper, "battle_start", new() { ["stage_id"] = 0, ["deck_id"] = 1, ["prologue_unit_id"] = 201 });
        await Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 });
        await Run(helper, "commit_rescue_result", identity);
        Assert.Equal(60, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=107;", owner.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT jsonb_array_length(deck_json->'units') FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=107;", owner.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id));
        Assert.Equal(100, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        await MercenarySupportTestScope.LoginAsync(protocol, prefix, owner.Uuid);
        await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
    }
}
