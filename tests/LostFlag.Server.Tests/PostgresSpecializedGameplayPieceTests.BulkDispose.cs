using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresSpecializedGameplayPieceTests
{
    [Fact]
    public async Task BulkDisposalFreezes7011PiecesSkipsProtectedAndReplaysAfterRestart()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject confirmation;
        JsonObject settled;
        using (var factory = scope.Factory(SelectEvents))
        {
            using var client = factory.CreateClient();
            session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
            await scope.ExecuteAsync("""
                INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                    totalwar_piece_effect_id,effect_size,effect_value,assessment_score,is_locked,is_in_kaleidoscope,got_at,updated_at)
                SELECT 1500000000+n,@user_id,5,1,1,10,1,1,10,1,n=7012,n=7013,NOW(),NOW()
                FROM generate_series(1,7013) n;
                INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                    totalwar_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
                VALUES(1500009000,@user_id,4,1,5,10,1,1,10,5,NOW(),NOW());
                """, session.Id);
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var preview = await Run(flow, session, "totalwar_bulk_dispose_preview", null, DateTimeOffset.UtcNow,
                new JsonObject { ["totalwar_id"] = 5 });
            Assert.Equal("7011", preview["sale_count"]!.GetValue<string>());
            Assert.Equal("70110", preview["reward"]!.GetValue<string>());
            Assert.Equal("1", preview["skipped_locked_count"]!.GetValue<string>());
            Assert.Equal("1", preview["skipped_in_use_count"]!.GetValue<string>());
            Assert.Null(preview["pieces"]);
            confirmation = new JsonObject { ["totalwar_id"] = 5,
                ["preview_token"] = preview["preview_token"]!.DeepClone() };
            await scope.ExecuteAsync("""
                INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                    totalwar_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
                VALUES(1500008000,@user_id,5,1,5,10,1,1,10,5,NOW(),NOW());
                """, session.Id);
            // The manual endpoint is deliberately still bounded to 1000.
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
                "totalwar_dispose_totalwar_pieces", "manual-7011", DateTimeOffset.UtcNow,
                new JsonObject { ["totalwar_id"] = 5, ["auth_ids"] = new JsonArray(Enumerable.Range(1,7011)
                    .Select(n => (JsonNode)JsonValue.Create(1500000000+n)!).ToArray()) }));
            Assert.Equal("invalid_specialized_pieces", error.Code);
            settled = await Run(flow, session, "totalwar_bulk_dispose", "first-operation",
                DateTimeOffset.UtcNow, confirmation);
            Assert.False(settled["replayed"]!.GetValue<bool>());
            Assert.Equal(7011, settled["updated_user_data"]!["user_totalwar_pieces"]!.AsArray().Count);
            Assert.Equal(70110, await scope.ScalarAsync(
                "SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(4, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NULL;", session.Id));
            await scope.ExecuteAsync(
                "UPDATE player_totalwar_statuses SET another_point=another_point+123,total_another_point=total_another_point+123 WHERE user_id=@user_id AND totalwar_id=5;",session.Id);
        }
        using (var factory = scope.Factory(SelectEvents))
        {
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            // Different operation IDs and a later sampled time still replay the
            // same token's durable receipt rather than selling later acquisitions.
            var replays = await Task.WhenAll(
                Run(flow, session, "totalwar_bulk_dispose", null, DateTimeOffset.UtcNow.AddHours(1), confirmation),
                Run(flow, session, "totalwar_bulk_dispose", "new-operation", DateTimeOffset.UtcNow.AddHours(1), confirmation));
            foreach (var replay in replays)
            {
                Assert.True(replay["replayed"]!.GetValue<bool>());
                Assert.Null(replay["updated_user_data"]!["user_totalwar_status"]);
                replay["replayed"] = false;
                var safeExpected = settled.DeepClone().AsObject();
                safeExpected["updated_user_data"]!.AsObject().Remove("user_totalwar_status");
                Assert.True(JsonNode.DeepEquals(safeExpected, replay));
            }
            Assert.Equal(1, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-totalwar-piece';", session.Id));
            Assert.Equal(70233, await scope.ScalarAsync(
                "SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(1, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND auth_id=1500008000 AND disposed_at IS NULL;", session.Id));
        }
    }

    [Theory]
    [InlineData("is_locked=true")]
    [InlineData("is_in_kaleidoscope=true")]
    [InlineData("rarity=5")]
    [InlineData("disposed_at=NOW()")]
    public async Task BulkDisposalProtectionOrOwnershipChangeInvalidatesWholePreview(string change)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedTotalWarPieces(scope, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var preview = await Run(flow, session, "totalwar_bulk_dispose_preview", null, DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 5 });
        await scope.ExecuteAsync($"UPDATE player_totalwar_pieces SET {change} WHERE user_id=@user_id AND auth_id=1400000011;", session.Id);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session, "totalwar_bulk_dispose", null,
            DateTimeOffset.UtcNow, new JsonObject { ["totalwar_id"] = 5, ["preview_token"] = preview["preview_token"]!.DeepClone() }));
        Assert.Equal("specialized_bulk_dispose_refresh", error.Code);
        Assert.Equal(77, await scope.ScalarAsync(
            "SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-totalwar-piece';", session.Id));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/totalwar_bulk_dispose';", session.Id));
        var fresh = await Run(flow, session, "totalwar_bulk_dispose_preview", null, DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 5 });
        Assert.NotEqual(preview["preview_token"]!.GetValue<string>(), fresh["preview_token"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task BulkDisposalNativeRoutesBindOwnerPeriodTokenAndRejectExpiry(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        var other = await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        await SeedTotalWarPieces(scope,session.Id);
        var response = await protocol.PostEncryptedAsync(prefix+"/totalwar/bulk_dispose_preview", session.Key,
            new JsonObject { ["totalwar_id"] = 5 },session.UserId,session.Token,session.SessionId);
        Assert.Equal(System.Net.HttpStatusCode.OK,response.StatusCode);
        var preview = protocol.DecryptResponseBody(response,session.Key);
        var confirmation = new JsonObject { ["totalwar_id"] = 5, ["preview_token"] = preview["preview_token"]!.DeepClone() };
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var ownerError = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow,other,
            "totalwar_bulk_dispose",null,DateTimeOffset.UtcNow,confirmation));
        Assert.Equal("specialized_bulk_dispose_refresh",ownerError.Code);
        await scope.ExecuteAsync("""
            UPDATE player_operations SET response_json=jsonb_set(response_json::jsonb,'{expires_at}',
                '"2000-01-01T00:00:00Z"'::jsonb)::text
            WHERE user_id=@user_id AND route='specialized/totalwar-bulk-dispose-snapshot';
            """,session.Id);
        var expiryError = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow,session,
            "totalwar_bulk_dispose",null,DateTimeOffset.UtcNow,confirmation));
        Assert.Equal("specialized_bulk_dispose_refresh",expiryError.Code);
        var freshResponse = await protocol.PostEncryptedAsync(prefix+"/totalwar/bulk_dispose_preview",session.Key,
            new JsonObject { ["totalwar_id"] = 5 },session.UserId,session.Token,session.SessionId);
        var fresh = protocol.DecryptResponseBody(freshResponse,session.Key);
        confirmation["preview_token"] = fresh["preview_token"]!.DeepClone();
        var sale = await protocol.PostEncryptedAsync(prefix+"/totalwar/bulk_dispose",session.Key,confirmation,
            session.UserId,session.Token,session.SessionId);
        Assert.Equal(System.Net.HttpStatusCode.OK,sale.StatusCode);
        var body = protocol.DecryptResponseBody(sale,session.Key);
        Assert.Equal("5",body["sale_count"]!.GetValue<string>());
        Assert.Equal("1440",body["reward"]!.GetValue<string>());
        Assert.Equal("1517",body["updated_user_data"]!["user_totalwar_status"]!["another_point"]!.GetValue<string>());
        Assert.Equal(1,await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NULL;",session.Id));
    }

    [Fact]
    public async Task BulkDisposalRejectsBattleAtPreviewAndConfirmationAndAllowsRetryAfterItEnds()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client),"/api");
        await SeedTotalWarPieces(scope,session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var preview = await Run(flow,session,"totalwar_bulk_dispose_preview",null,DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 5 });
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,started_at,updated_at)
            VALUES('73100000-0000-0000-0000-000000000001',@user_id,5,1,1,1,NOW(),NOW());
            """,session.Id);
        var confirm = new JsonObject { ["totalwar_id"] = 5,["preview_token"] = preview["preview_token"]!.DeepClone() };
        foreach (var route in new[] { "totalwar_bulk_dispose_preview","totalwar_bulk_dispose" })
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow,session,route,null,
                DateTimeOffset.UtcNow,route.EndsWith("preview") ? new JsonObject { ["totalwar_id"] = 5 } : confirm));
            Assert.Equal("specialized_battle_running",error.Code);
        }
        Assert.Equal(77,await scope.ScalarAsync(
            "SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;",session.Id));
        await scope.ExecuteAsync("UPDATE player_totalwar_battles SET completed_at=NOW(),outcome='retired' WHERE user_id=@user_id;",session.Id);
        var settled = await Run(flow,session,"totalwar_bulk_dispose",null,DateTimeOffset.UtcNow,confirm);
        Assert.Equal("5",settled["sale_count"]!.GetValue<string>());
    }

    [Fact]
    public async Task BulkDisposalKeepsEmptyProtectedInventory()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client),"/api");
        await SeedTotalWarPieces(scope,session.Id);
        await scope.ExecuteAsync("UPDATE player_totalwar_pieces SET is_locked=true WHERE user_id=@user_id;",session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var preview = await Run(flow,session,"totalwar_bulk_dispose_preview",null,DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 5 });
        Assert.Equal("0",preview["sale_count"]!.GetValue<string>());
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow,session,"totalwar_bulk_dispose",null,
            DateTimeOffset.UtcNow,new JsonObject { ["totalwar_id"] = 5,["preview_token"] = preview["preview_token"]!.DeepClone() }));
        Assert.Equal("specialized_bulk_dispose_empty",error.Code);
        Assert.Equal(6,await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NULL;",session.Id));
        Assert.Equal(0,await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-totalwar-piece';",session.Id));
    }

    [Fact]
    public async Task BulkDisposalKeepsPublicationGraceAndPermanentReceiptAfterWindowCloses()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new BulkPieceClock { Now = DateTimeOffset.Parse("2026-10-21T00:00:00Z") };
        var anchor = clock.Now.AddMonths(-4).AddDays(-5);
        using var factory = scope.Factory(builder =>
        {
            SelectEvents(builder);
            builder.UseSetting("GameplayPublication:EnforceWindow","true");
            builder.UseSetting("GameplayPublication:EnableTotalWar","true");
            builder.UseSetting("GameplayPublication:EnableTotalWarMonthlyCalendar","true");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc",anchor.ToString("O"));
            builder.UseSetting("GameplayPublication:StartsAtUtc",anchor.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc",anchor.AddMonths(1).ToString("O"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client),"/api");
        await SeedTotalWarPieces(scope,session.Id);
        // Seed within the simulated event. Wall-clock NOW() can be months after the frozen sale.
        await scope.ExecuteAsync("""
            UPDATE player_totalwar_pieces SET got_at='2026-10-20T00:00:00Z',updated_at='2026-10-20T00:00:00Z'
            WHERE user_id=@user_id;
            UPDATE player_totalwar_statuses SET created_at='2026-10-20T00:00:00Z',updated_at='2026-10-20T00:00:00Z'
            WHERE user_id=@user_id;
            """, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        async Task<JsonObject> Preview(int period) => await Run(flow,session,"totalwar_bulk_dispose_preview",null,
            clock.Now,new JsonObject { ["totalwar_id"] = period });
        var unpublished = await Assert.ThrowsAsync<ProtocolException>(() => Preview(3));
        Assert.Equal("specialized_event_unpublished",unpublished.Code);
        var expired = await Preview(5);
        clock.Now = clock.Now.AddMinutes(11);
        var expiredError = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow,session,"totalwar_bulk_dispose",null,
            clock.Now,new JsonObject { ["totalwar_id"] = 5,["preview_token"] = expired["preview_token"]!.DeepClone() }));
        Assert.Equal("specialized_bulk_dispose_refresh",expiredError.Code);
        // Conversion retains the original seven-day assessment/exchange grace.
        clock.Now = anchor.AddMonths(5).AddDays(1);
        var preview = await Preview(5);
        var confirm = new JsonObject { ["totalwar_id"] = 5,["preview_token"] = preview["preview_token"]!.DeepClone() };
        var wrongPeriod = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow,session,"totalwar_bulk_dispose",null,
            clock.Now,new JsonObject { ["totalwar_id"] = 4,["preview_token"] = preview["preview_token"]!.DeepClone() }));
        Assert.Equal("specialized_event_unpublished",wrongPeriod.Code);
        var settled = await Run(flow,session,"totalwar_bulk_dispose",null,clock.Now,confirm);
        Assert.False(settled["replayed"]!.GetValue<bool>());
        clock.Now = anchor.AddMonths(5).AddDays(8);
        var replay = await Run(flow,session,"totalwar_bulk_dispose",null,clock.Now,confirm);
        Assert.True(replay["replayed"]!.GetValue<bool>());
        Assert.Null(replay["updated_user_data"]!["user_totalwar_status"]);
        var closed = await Assert.ThrowsAsync<ProtocolException>(() => Preview(5));
        Assert.Equal("specialized_event_unpublished",closed.Code);
    }

    [Fact]
    public async Task BulkDisposalCannotConvertAfterKaleidoscopeAssessment()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client),"/api");
        await SeedTotalWarPieces(scope,session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var preview = await Run(flow,session,"totalwar_bulk_dispose_preview",null,DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 5 });
        await scope.ExecuteAsync("UPDATE player_totalwar_statuses SET status=50 WHERE user_id=@user_id AND totalwar_id=5;",session.Id);
        foreach (var route in new[] { "totalwar_bulk_dispose_preview","totalwar_bulk_dispose" })
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow,session,route,null,DateTimeOffset.UtcNow,
                new JsonObject { ["totalwar_id"] = 5,["preview_token"] = preview["preview_token"]!.DeepClone() }));
            Assert.Equal("kaleidoscope_already_assessed",error.Code);
        }
        Assert.Equal(77,await scope.ScalarAsync(
            "SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;",session.Id));
        Assert.Equal(0,await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;",session.Id));
    }

    private sealed class BulkPieceClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
