using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresUnitExpItemZeroInventoryTests
{
    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task ExhaustedBooksReturnZeroAndReplayWithoutAnotherDebit(
        string prefix, bool explicitOperation)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject response;
        var bookIds = UnitExpItemProgressionPolicy.ExperienceByItemId.Keys.ToArray();
        var request = new JsonObject
        {
            ["unit_id"] = 201,
            ["items"] = new JsonArray(bookIds.Select(id => (JsonNode?)new JsonObject
                { ["item_id"] = id, ["item_num"] = 1 }).ToArray())
        };
        var operationId = explicitOperation ? "exhaust-books" : null;
        using (var factory = scope.Factory(Enable))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await scope.ExecuteAsync("UPDATE players SET user_rank=150 WHERE user_id=@user_id;", session.Id);
            foreach (var id in bookIds)
                await scope.ExecuteAsync("INSERT INTO player_asset_balances " +
                    "(user_id,assortment_type,asset_id,amount,updated_at) " +
                    $"VALUES(@user_id,{UnitExpItemProgressionPolicy.ItemAssortmentType},{id},1,NOW()) " +
                    "ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=1;", session.Id);
            response = await Use(protocol, session, request, operationId);
            foreach (var id in bookIds)
            {
                var item = Assert.Single(response["user_items"]!.AsArray(), item =>
                    item!["item_id"]!.GetValue<string>() == id.ToString(CultureInfo.InvariantCulture))!;
                Assert.Equal("0", item["item_num"]!.GetValue<string>());
            }
            Assert.True(JsonNode.DeepEquals(response, await Use(protocol, session, request, operationId)));
            var stale = await protocol.PostEncryptedAsync($"{prefix}/unit/use_exp_items", session.Key,
                request.DeepClone().AsObject(), session.UserId, session.Token, session.SessionId,
                operationId: "stale-books");
            Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
            Assert.Equal("insufficient_exp_items", stale.Envelope["error"]!["code"]!.GetValue<string>());
        }
        using (var factory = scope.Factory(Enable))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            if (explicitOperation)
                Assert.True(JsonNode.DeepEquals(response, await Use(protocol, session, request, operationId)));
        }
        Assert.Equal(bookIds.Length, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id=@user_id AND source_kind='unit_exp_item_use' AND delta=-1;", session.Id));
        foreach (var id in bookIds)
            Assert.Equal(0, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
                $"WHERE user_id=@user_id AND assortment_type={UnitExpItemProgressionPolicy.ItemAssortmentType} " +
                $"AND asset_id={id};", session.Id));

        async Task<JsonObject> Use(ProtocolTestClient protocol, SupportTestSession current,
            JsonObject body, string? operation)
        {
            var result = await protocol.PostEncryptedAsync($"{prefix}/unit/use_exp_items", current.Key,
                body.DeepClone().AsObject(), current.UserId, current.Token, current.SessionId,
                operationId: operation);
            Assert.Equal(HttpStatusCode.OK, result.StatusCode);
            return protocol.DecryptResponseBody(result, current.Key);
        }
    }

    private static void Enable(IWebHostBuilder builder)
    {
        builder.UseEnvironment("ReleaseCandidate");
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.UseSetting("Unit:EnableExpItemUse", "true");
    }
}
