using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed class PostgresContractVoiceEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task VoiceListAndHomeReadCurrentContractLevelsWithoutClaimingMissionsOrChangingPlayer(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = scope.CreateFactory();
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol,prefix);
        var user = long.Parse(session.UserId);
        var players = app.Services.GetRequiredService<IPlayerStore>();
        var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
        // Settle existing login/preload initialization before comparing read-only voice projections.
        await Post(protocol,session,"/user/home",new());
        await Post(protocol,session,"/user/preload",new());
        var balance = JsonSerializer.Serialize(await assets.GetAssetsAsync(user,CancellationToken.None));
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        foreach (var (promotion,rank) in new[] {(0,4),(1,4),(6,4),(7,4),(8,4),(9,4),(10,4),(10,5)})
        {
            await using var update = new NpgsqlCommand("UPDATE player_units SET promotion_level=@promotion,unit_rank=@rank WHERE user_id=@user AND unit_id=101;",c);
            update.Parameters.AddWithValue("promotion",promotion);
            update.Parameters.AddWithValue("rank",rank);
            update.Parameters.AddWithValue("user",user);
            Assert.Equal(1,await update.ExecuteNonQueryAsync());
            var before = JsonSerializer.Serialize(await players.GetByUserIdAsync(user,CancellationToken.None));
            var expected = new List<string> {"101001","101002","101003"};
            if (promotion>=1) expected.Add("101004");
            if (promotion>=7) expected.Add("101005");
            if (rank>=5) expected.Add("101006");
            if (promotion>=9) expected.Add("101007");
            if (promotion>=10) expected.Add("101008");
            expected.Sort(StringComparer.Ordinal);
            var voice = await Post(protocol,session,"/unit/voice_list",new() { ["unit_id"]=101, ["user_id"]=user, ["uuid"]=session.DeviceUuid });
            Assert.Equal(expected,voice["unlocked_unit_message_ids"]!.AsArray().Select(n=>n!.ToString()));
            Assert.Equal("1",voice["is_unlock_koikoi_voice"]!.ToString());
            foreach (var route in new[] {"/user/home","/user/preload"})
            {
                var home = await Post(protocol,session,route,new());
                Assert.Equal(expected.Concat(new[] {"201001","201002","201003"}),home["unlocked_unit_message_ids"]!.AsArray().Select(n=>n!.ToString()));
            }
            Assert.Equal(before,JsonSerializer.Serialize(await players.GetByUserIdAsync(user,CancellationToken.None)));
            Assert.Equal(balance,JsonSerializer.Serialize(await assets.GetAssetsAsync(user,CancellationToken.None)));
        }
        using var rebuilt = scope.CreateFactory();
        using var rebuiltClient = rebuilt.CreateClient();
        protocol = new ProtocolTestClient(rebuiltClient);
        session = await ReauthenticateAsync(protocol,prefix,session.DeviceUuid);
        Assert.Equal(8,(await Post(protocol,session,"/unit/voice_list",new() { ["unit_id"]=101, ["user_id"]=user, ["uuid"]=session.DeviceUuid }))["unlocked_unit_message_ids"]!.AsArray().Count);

        async Task<JsonObject> Post(ProtocolTestClient p, SessionCredentials s,string route,JsonObject body)
        {
            var response = await p.PostEncryptedAsync(prefix+route,s.CryptoKey,body,s.UserId,s.AccessToken,s.SessionId);
            Assert.Equal(HttpStatusCode.OK,response.StatusCode);
            return p.DecryptResponseBody(response,s.CryptoKey);
        }
    }
}
