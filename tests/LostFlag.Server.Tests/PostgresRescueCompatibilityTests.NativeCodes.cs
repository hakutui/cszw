using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed partial class PostgresRescueCompatibilityTests
{
    [Fact]
    public void GeneratedHumanCodesFitNativeEntryAlphabet()
    {
        for (var i = 0; i < 128; i++)
        {
            var code = RescueFlowService.GenerateNativeRescueCode();
            Assert.Equal(9, code.Length);
            Assert.All(code, character => Assert.Contains(character, "23458defhjmnrtABDEFGHJLMNQRT"));
        }
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task NativeCodesKeepLegacySearchIdentityVisibilityAndReplay(string prefix, bool legacy)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, requester);
        await SeedAsync(scope, stranger);
        var low = Math.Min(requester.Id, helper.Id);
        var high = Math.Max(requester.Id, helper.Id);
        await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision) VALUES({low},{high},TRUE,'friend-relationships-local/v1');", requester.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        Task<JsonObject> Do(SupportTestSession user, string route, JsonObject body, string? operation = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body.DeepClone().AsObject(), operation, DateTimeOffset.UtcNow, CancellationToken.None);
        var body = Post(); body["public_type"] = 2;
        if (legacy) body["rescue_code"] = "ABCDEF012345";
        var post = await Do(requester, "post_request", body, "native-code-post");
        var native = post["rescue_code"]!.GetValue<string>();
        Assert.True(RescueFlowService.IsNativeRescueCode(native));
        Assert.Equal(native, post["rescue_request"]!["rescue_code"]!.GetValue<string>());
        var original = legacy ? "ABCDEF012345" : native;
        foreach (var code in new[] { original, native }.Distinct())
        {
            var search = new JsonObject { ["rescue_code"] = code };
            var found = Assert.Single((await Do(helper, "search_request", search))["rescue_requests"]!.AsArray());
            Assert.Equal(post["auth_id"]!.GetValue<string>(), found!["auth_id"]!.GetValue<string>());
            Assert.Equal(native, found["rescue_code"]!.GetValue<string>());
            Assert.Empty((await Do(stranger, "search_request", search))["rescue_requests"]!.AsArray());
            Assert.Empty((await Do(requester, "search_request", search))["rescue_requests"]!.AsArray());
        }
        await scope.ExecuteAsync($"UPDATE friend_relationships SET low_user_blocked=TRUE,is_friend=FALSE WHERE low_user_id={low} AND high_user_id={high};", requester.Id);
        foreach (var code in new[] { original, native }.Distinct())
            Assert.Empty((await Do(helper, "search_request", new() { ["rescue_code"] = code }))["rescue_requests"]!.AsArray());
        await scope.ExecuteAsync($"UPDATE friend_relationships SET low_user_blocked=FALSE,is_friend=TRUE WHERE low_user_id={low} AND high_user_id={high};", requester.Id);
        await Do(helper, "accept", new() { ["rescue_code"] = native }, "native-code-accept");
        await Do(helper, "cancel_accept", new() { ["rescue_code"] = original }, "native-code-cancel");

        if (legacy)
        {
            await scope.ExecuteAsync("""
                UPDATE player_operations SET response_json=jsonb_set(jsonb_set(jsonb_set(response_json::jsonb,
                    '{rescue_code}','"ABCDEF012345"'::jsonb),'{rescue_request,rescue_code}','"ABCDEF012345"'::jsonb),
                    '{user_rescue_request,rescue_code}','"ABCDEF012345"'::jsonb)::text
                WHERE user_id=@user_id AND route='rescue/post_request';
                """, requester.Id);
            var replay = await Do(requester, "post_request", body, "native-code-post");
            Assert.Equal(native, replay["rescue_code"]!.GetValue<string>());
            Assert.Equal(native, replay["rescue_request"]!["rescue_code"]!.GetValue<string>());
            Assert.Equal(native, replay["user_rescue_request"]!["rescue_code"]!.GetValue<string>());
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/post_request' AND response_json::jsonb->>'rescue_code'='ABCDEF012345';", requester.Id));
        }

        var collision = Post(); collision["rescue_code"] = native;
        Assert.Equal("rescue_code_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Do(stranger, "post_request", collision, "native-code-collision"))).Code);
        if (legacy)
        {
            collision["rescue_code"] = original;
            Assert.Equal("rescue_code_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
                Do(stranger, "post_request", collision, "legacy-code-collision"))).Code);
        }
        collision["rescue_code"] = "RTQNMJHGF";
        var custom = await Do(stranger, "post_request", collision, "native-code-custom");
        Assert.Equal("RTQNMJHGF", custom["rescue_code"]!.GetValue<string>());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id AND rescue_code=native_rescue_code;", stranger.Id));
    }
}
