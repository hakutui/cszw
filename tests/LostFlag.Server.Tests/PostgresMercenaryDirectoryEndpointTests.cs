using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenaryDirectoryEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FriendAndSupportLoginAgeMatchesEachEncryptedResponseHeader(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await PrepareOwnerAsync(scope, protocol, prefix);
        var storedLogin = ProtocolTime.TruncateToSecond(DateTimeOffset.UtcNow.AddHours(-26));
        await scope.ExecuteAsync($"UPDATE players SET last_login_at=TIMESTAMPTZ '{storedLogin:O}' WHERE user_id={owner.Id};", owner.Id);
        var self = DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner, "user/profile",
            new JsonObject { ["request_user_id"] = owner.UserId }));
        var code = self["friend_code"]!.GetValue<string>();
        Check(await PostAsync(protocol, prefix, viewer, "friend/friend_recommended_list", new()), "friend_recommended_list", true);
        await SetRelationshipAsync(scope, viewer.Id, owner.Id, isFriend: true);
        Check(await PostAsync(protocol, prefix, viewer, "friend/friend_list", new()), "friend", true);
        Check(await PostAsync(protocol, prefix, viewer, "friend/friend_search", new JsonObject { ["friend_code"] = code }), "friend_data", false);
        Check(await PostAsync(protocol, prefix, viewer, "friend/mercenary_list", new()), "friend_datas", true);
        var persisted = await factory.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(owner.Id, CancellationToken.None);
        Assert.Equal(storedLogin, persisted!.LastLoginAt);

        void Check(ProtocolHttpResponse response, string key, bool array)
        {
            var body = DecryptOk(protocol, viewer, response);
            var row = array ? Assert.Single(body[key]!.AsArray())!.AsObject() : body[key]!.AsObject();
            Assert.True(ProtocolTime.TryParse(response.Envelope["header"]!["server_time"]!.ToString(), out var headerNow));
            Assert.True(ProtocolTime.TryParse(row["last_login_time"]!.ToString(), out var projected));
            var realAge = DateTimeOffset.UtcNow - storedLogin;
            Assert.InRange((headerNow - projected).TotalSeconds, realAge.TotalSeconds - 3, realAge.TotalSeconds + 3);
            Assert.Equal(storedLogin.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), row["last_login_desc_order_id"]!.ToString());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FriendPagesShowSavedSupportAndFollowReplacementClearAndRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        await ConfigureSnapshotAsync(scope, owner.Id, gear);
        DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner, "mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection((1, 101, gear, 0))));
        var self = DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner, "user/profile",
            new JsonObject { ["request_user_id"] = owner.UserId }));
        var code = self["friend_code"]!.GetValue<string>();
        var recommended = DecryptOk(protocol, viewer, await PostAsync(protocol, prefix, viewer,
            "friend/friend_recommended_list", new JsonObject()));
        Assert.Single(Assert.Single(recommended["friend_recommended_list"]!.AsArray())!["mercenaries"]!.AsArray());
        await SetRelationshipAsync(scope, viewer.Id, owner.Id, isFriend: true);
        var before = await ReadViewerAssetsAsync(scope, viewer.Id);
        async Task AssertPages(string? unitId)
        {
            var list = DecryptOk(protocol, viewer, await PostAsync(protocol, prefix, viewer, "friend/friend_list", new()));
            var search = DecryptOk(protocol, viewer, await PostAsync(protocol, prefix, viewer, "friend/friend_search",
                new JsonObject { ["friend_code"] = code }));
            var profile = DecryptOk(protocol, viewer, await PostAsync(protocol, prefix, viewer, "user/profile",
                new JsonObject { ["request_user_id"] = owner.UserId }));
            var arrays = new[] { Assert.Single(list["friend"]!.AsArray())!["mercenaries"]!.AsArray(),
                search["friend_data"]!["mercenaries"]!.AsArray(), profile["mercenaries"]!.AsArray() };
            Assert.All(arrays, rows =>
            {
                if (unitId is null) Assert.Empty(rows);
                else Assert.Equal(unitId, Assert.Single(rows)!["mercenary_info"]!["unit_id"]!.GetValue<string>());
            });
            Assert.True(JsonNode.DeepEquals(arrays[0], arrays[1]));
            Assert.True(JsonNode.DeepEquals(arrays[0], FriendFlowService.BuildDisplayMercenaries(arrays[2])));
        }
        await AssertPages("101");
        Assert.True(JsonNode.DeepEquals(self["mercenaries"],
            (await ReadDirectoryAsync(protocol, prefix, viewer))["friend_datas"]![0]!["mercenaries"]));
        DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner, "mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection((1, 201, gear, 0))));
        await AssertPages("201");
        viewer = await MercenarySupportTestScope.LoginAsync(protocol, prefix, viewer.Uuid);
        await AssertPages("201");
        DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner, "mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection()));
        await AssertPages(null);
        Assert.Equal(before, await ReadViewerAssetsAsync(scope, viewer.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TargetedSupportProfilesRespectPrivateFriendAndMutualBlockBoundaries(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await PrepareOwnerAsync(scope, protocol, prefix);
        await SetProfileAsync(scope, owner.Id, 1);
        AssertError(await PostAsync(protocol, prefix, viewer, "user/profile",
            new JsonObject { ["request_user_id"] = owner.UserId }), "profile_unavailable");
        await SetRelationshipAsync(scope, viewer.Id, owner.Id, isFriend: true);
        var profile = DecryptOk(protocol, viewer, await PostAsync(protocol, prefix, viewer, "user/profile",
            new JsonObject { ["request_user_id"] = owner.UserId }));
        Assert.Single(profile["mercenaries"]!.AsArray());
        foreach (var blocker in new[] { viewer.Id, owner.Id })
        {
            var low = Math.Min(viewer.Id, owner.Id);
            await scope.ExecuteAsync($"UPDATE friend_relationships SET is_friend=FALSE,low_user_blocked={blocker == low}," +
                $"high_user_blocked={blocker != low} WHERE low_user_id={low} AND high_user_id={Math.Max(viewer.Id, owner.Id)};", viewer.Id);
            AssertError(await PostAsync(protocol, prefix, viewer, "user/profile",
                new JsonObject { ["request_user_id"] = owner.UserId }), "profile_unavailable");
            var directory = factory.Services.GetRequiredService<IMercenaryDirectoryStore>();
            Assert.Empty((await directory.ReadOwnersAsync(viewer.StoreSession, [owner.Id], CancellationToken.None)).Entries);
        }
        Assert.Single((await factory.Services.GetRequiredService<IMercenaryDirectoryStore>()
            .ReadOwnersAsync(owner.StoreSession, [owner.Id], CancellationToken.None)).Entries);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DirectoryReturnsActualLockedSupportSnapshotUpdatesClearsAndSurvivesRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession viewer;
        SupportTestSession owner;
        JsonObject restored;
        using (var factory = scope.Factory())
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            viewer = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(owner.Id))[0];
            await ConfigureSnapshotAsync(scope, owner.Id, gear);

            var saved = DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner,
                "mercenary/start", PostgresMercenarySupportEndpointTests.Selection((1, 101, gear, 0))));
            var supportAuthId = Assert.Single(saved["user_mercenaries"]!.AsArray())!["auth_id"]!.GetValue<string>();
            var before = await ReadViewerAssetsAsync(scope, viewer.Id);

            var directory = await ReadDirectoryAsync(protocol, prefix, viewer);
            Assert.Empty(directory["user_mercenary_use_infos"]!.AsArray());
            Assert.Empty(directory["expedition_use_mercenaries"]!.AsArray());
            var friendData = Assert.Single(directory["friend_datas"]!.AsArray())!.AsObject();
            AssertFriendData(friendData, owner.Id);
            var mercenary = Assert.Single(friendData["mercenaries"]!.AsArray())!.AsObject();
            AssertMercenary(mercenary, owner.Id, supportAuthId, 4_590, 5);
            Assert.Equal(before, await ReadViewerAssetsAsync(scope, viewer.Id));

            await scope.ExecuteAsync(
                "UPDATE player_unit_skills SET skill_level=6 WHERE user_id=@user_id AND unit_id=101 " +
                "AND learning_type=0 AND skill_slot=1;", owner.Id);
            var updated = await ReadDirectoryAsync(protocol, prefix, viewer);
            var updatedInfo = Assert.Single(updated["friend_datas"]!.AsArray())!
                ["mercenaries"]!.AsArray()[0]!["mercenary_info"]!.AsObject();
            Assert.Equal("4600", updatedInfo["total_power"]!.GetValue<string>());
            Assert.Equal("16", updatedInfo["skill_level_sum"]!.GetValue<string>());
            Assert.Equal(["6", "7", "9"], updatedInfo["skills"]!.AsArray()
                .Select(skill => skill!["skill_level"]!.GetValue<string>()));

            DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner,
                "mercenary/start", PostgresMercenarySupportEndpointTests.Selection()));
            Assert.Empty((await ReadDirectoryAsync(protocol, prefix, viewer))["friend_datas"]!.AsArray());

            restored = DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner,
                "mercenary/start", PostgresMercenarySupportEndpointTests.Selection((1, 101, gear, 0))));
        }

        using var rebuiltFactory = scope.Factory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var renewedViewer = await MercenarySupportTestScope.LoginAsync(rebuiltProtocol, prefix, viewer.Uuid);
        var persisted = await ReadDirectoryAsync(rebuiltProtocol, prefix, renewedViewer);
        var persistedMercenary = Assert.Single(Assert.Single(persisted["friend_datas"]!.AsArray())!
            ["mercenaries"]!.AsArray())!.AsObject();
        Assert.Equal(restored["user_mercenaries"]![0]!["auth_id"]!.GetValue<string>(),
            persistedMercenary["auth_id"]!.GetValue<string>());
        AssertMercenary(persistedMercenary, owner.Id,
            persistedMercenary["auth_id"]!.GetValue<string>(), 4_600, 6);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DirectoryHonorsPrivacyAndBlacklistAndRejectsForgedIdentityWithoutGrantingAssets(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var viewer = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var acceptedFriend = await PrepareOwnerAsync(scope, protocol, prefix);
        var privateNonfriend = await PrepareOwnerAsync(scope, protocol, prefix);
        var blockedByViewer = await PrepareOwnerAsync(scope, protocol, prefix);
        var blockedByOwner = await PrepareOwnerAsync(scope, protocol, prefix);

        await SetProfileAsync(scope, acceptedFriend.Id, 1);
        await SetProfileAsync(scope, privateNonfriend.Id, 1);
        await SetRelationshipAsync(scope, viewer.Id, acceptedFriend.Id, isFriend: true);
        await SetRelationshipAsync(scope, viewer.Id, blockedByViewer.Id, firstUserBlocked: true);
        await SetRelationshipAsync(scope, viewer.Id, blockedByOwner.Id, secondUserBlocked: true);

        var emptyBody = await ReadDirectoryAsync(protocol, prefix, viewer);
        var pairedIdentity = await ReadDirectoryAsync(protocol, prefix, viewer, new JsonObject
        {
            ["uuid"] = viewer.Uuid,
            ["user_id"] = viewer.UserId
        });
        Assert.True(JsonNode.DeepEquals(emptyBody, pairedIdentity));
        foreach (var identity in new[] {
            new JsonObject { ["user_id"] = viewer.UserId },
            new JsonObject { ["uuid"] = viewer.Uuid } })
            Assert.True(JsonNode.DeepEquals(emptyBody, await ReadDirectoryAsync(protocol, prefix, viewer, identity)));
        var visible = Assert.Single(emptyBody["friend_datas"]!.AsArray())!.AsObject();
        AssertFriendData(visible, acceptedFriend.Id);
        Assert.Equal("5", visible["friend_status"]!.GetValue<string>());
        Assert.Equal("1", visible["profile_settings"]!.GetValue<string>());
        var visibleMercenary = Assert.Single(visible["mercenaries"]!.AsArray())!.AsObject();
        Assert.Equal(acceptedFriend.UserId, visibleMercenary["user_id"]!.GetValue<string>());
        Assert.Equal("1", visibleMercenary["mercenary_id"]!.GetValue<string>());
        Assert.Equal("0", visibleMercenary["pos"]!.GetValue<string>());
        Assert.Equal(string.Empty, visibleMercenary["end_time"]!.GetValue<string>());
        Assert.DoesNotContain(emptyBody["friend_datas"]!.AsArray(), node =>
            node!["user_id"]!.GetValue<string>() == privateNonfriend.UserId ||
            node!["user_id"]!.GetValue<string>() == blockedByViewer.UserId ||
            node!["user_id"]!.GetValue<string>() == blockedByOwner.UserId);

        var before = await ReadViewerAssetsAsync(scope, viewer.Id);
        foreach (var body in new[]
                 {
                     new JsonObject { ["uuid"] = acceptedFriend.Uuid, ["user_id"] = acceptedFriend.UserId },
                     new JsonObject { ["uuid"] = viewer.Uuid, ["user_id"] = acceptedFriend.UserId },
                     new JsonObject { ["uuid"] = $"{viewer.Uuid}-forged" },
                     new JsonObject { ["user_id"] = acceptedFriend.UserId },
                     new JsonObject { ["unsupported"] = true }
                 })
        {
            AssertError(await PostAsync(protocol, prefix, viewer, "friend/mercenary_list", body),
                "invalid_friend_mercenary_list_body");
        }
        AssertError(await PostAsync(protocol, prefix, viewer, "friend/mercenary_list", new JsonObject(),
            $"{viewer.SessionId}-forged"), "unauthorized");
        Assert.Equal(before, await ReadViewerAssetsAsync(scope, viewer.Id));
    }

    private static async Task<SupportTestSession> PrepareOwnerAsync(
        MercenarySupportTestScope scope, ProtocolTestClient protocol, string prefix)
    {
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        DecryptOk(protocol, owner, await PostAsync(protocol, prefix, owner, "mercenary/start",
            PostgresMercenarySupportEndpointTests.Selection((1, 101, gear, 0))));
        return owner;
    }

    private static Task ConfigureSnapshotAsync(MercenarySupportTestScope scope, long ownerId, int gear) =>
        scope.ExecuteAsync(
            "UPDATE player_units SET level=50, promotion_level=2, unit_rank=4 WHERE user_id=@user_id AND unit_id=101; " +
            "UPDATE player_equipments SET status=1 WHERE user_id=@user_id AND auth_id=@auth_id; " +
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES " +
            $"(@user_id,101,0,1,400010101,5),(@user_id,101,0,2,100010101,7),(@user_id,101,0,3,{TestCatalogLookup.RankPassive(101)},9) " +
            "ON CONFLICT(user_id,unit_id,learning_type,skill_slot) DO UPDATE SET " +
            "skill_id=EXCLUDED.skill_id,skill_level=EXCLUDED.skill_level;", ownerId, gear);

    private static Task SetProfileAsync(MercenarySupportTestScope scope, long userId, int profileSettings) =>
        scope.ExecuteAsync($"INSERT INTO friend_social_settings(user_id,profile_settings,friend_request_settings) " +
            $"VALUES({userId},{profileSettings},0) ON CONFLICT(user_id) DO UPDATE " +
            "SET profile_settings=EXCLUDED.profile_settings;", userId);

    private static Task SetRelationshipAsync(
        MercenarySupportTestScope scope,
        long firstUserId,
        long secondUserId,
        bool isFriend = false,
        bool firstUserBlocked = false,
        bool secondUserBlocked = false)
    {
        var low = Math.Min(firstUserId, secondUserId);
        var high = Math.Max(firstUserId, secondUserId);
        var firstIsLow = firstUserId == low;
        var lowBlocked = firstIsLow ? firstUserBlocked : secondUserBlocked;
        var highBlocked = firstIsLow ? secondUserBlocked : firstUserBlocked;
        return scope.ExecuteAsync(
            $"INSERT INTO friend_relationships(low_user_id,high_user_id,requester_user_id,is_friend," +
            $"low_user_blocked,high_user_blocked,revision) VALUES({low},{high},NULL," +
            $"{isFriend.ToString().ToUpperInvariant()},{lowBlocked.ToString().ToUpperInvariant()}," +
            $"{highBlocked.ToString().ToUpperInvariant()},'{FriendRelationshipPolicy.Revision}');", firstUserId);
    }

    private static async Task<JsonObject> ReadDirectoryAsync(
        ProtocolTestClient protocol, string prefix, SupportTestSession session, JsonObject? body = null) =>
        DecryptOk(protocol, session, await PostAsync(protocol, prefix, session, "friend/mercenary_list", body ?? new JsonObject()));

    private static Task<ProtocolHttpResponse> PostAsync(
        ProtocolTestClient protocol,
        string prefix,
        SupportTestSession session,
        string route,
        JsonObject body,
        string? sessionId = null) =>
        protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key, body.DeepClone().AsObject(), session.UserId,
            session.Token, sessionId ?? session.SessionId);

    private static JsonObject DecryptOk(
        ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static void AssertError(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    private static void AssertFriendData(JsonObject friendData, long ownerId)
    {
        Assert.Equal(
            ["favorite_unit_id", "friend_code", "friend_num", "friend_request_settings", "friend_requested_num",
                "friend_status", "is_deleted", "is_view_promotion", "last_login_desc_order_id", "last_login_time",
                "mercenaries", "profile_settings", "user_id", "user_name", "user_rank"],
            friendData.Select(property => property.Key).OrderBy(key => key));
        Assert.All(friendData.Where(property => property.Key != "mercenaries"), property =>
            AssertString(property.Value));
        Assert.Equal(ownerId.ToString(CultureInfo.InvariantCulture), friendData["user_id"]!.GetValue<string>());
    }

    private static void AssertMercenary(
        JsonObject mercenary, long ownerId, string authId, int totalPower, int activeSkillLevel)
    {
        Assert.Equal(
            ["auth_id", "end_time", "mercenary_id", "mercenary_info", "original_mercenary_info", "pos", "user_id"],
            mercenary.Select(property => property.Key).OrderBy(key => key));
        Assert.Equal(ownerId.ToString(CultureInfo.InvariantCulture), mercenary["user_id"]!.GetValue<string>());
        Assert.Equal("1", mercenary["mercenary_id"]!.GetValue<string>());
        Assert.Equal(authId, mercenary["auth_id"]!.GetValue<string>());
        Assert.Equal("0", mercenary["pos"]!.GetValue<string>());
        Assert.Equal(string.Empty, mercenary["end_time"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(mercenary["mercenary_info"], mercenary["original_mercenary_info"]));

        var info = mercenary["mercenary_info"]!.AsObject();
        Assert.Equal(
            ["equipments", "is_view_promotion", "level", "promotion_level", "skill_level_sum", "skill_max_step",
                "skills", "synonym_attack", "synonym_max_hp", "synonyms", "total_power", "unit_id", "unit_rank"],
            info.Select(property => property.Key).OrderBy(key => key));
        Assert.Equal(totalPower.ToString(CultureInfo.InvariantCulture), info["total_power"]!.GetValue<string>());
        Assert.Equal("101", info["unit_id"]!.GetValue<string>());
        Assert.Equal("50", info["level"]!.GetValue<string>());
        Assert.Equal("4", info["unit_rank"]!.GetValue<string>());
        Assert.Equal("2", info["promotion_level"]!.GetValue<string>());
        Assert.Equal("0", info["is_view_promotion"]!.GetValue<string>());
        Assert.Equal("16", info["skill_level_sum"]!.GetValue<string>());
        Assert.Equal(CompatibilityPlayerDefaults.StarterSkillMaxStep.ToString(CultureInfo.InvariantCulture),
            info["skill_max_step"]!.GetValue<string>());
        Assert.Equal("0", info["synonym_max_hp"]!.GetValue<string>());
        Assert.Equal("0", info["synonym_attack"]!.GetValue<string>());
        Assert.Empty(info["synonyms"]!.AsArray());
        Assert.Equal(["1", "2", "3"], info["skills"]!.AsArray()
            .Select(skill => skill!["slot"]!.GetValue<string>()));
        Assert.Equal(["400010101", "100010101", TestCatalogLookup.RankPassive(101).ToString()], info["skills"]!.AsArray()
            .Select(skill => skill!["skill_id"]!.GetValue<string>()));
        Assert.Equal([activeSkillLevel.ToString(CultureInfo.InvariantCulture), "7", "9"], info["skills"]!.AsArray()
            .Select(skill => skill!["skill_level"]!.GetValue<string>()));
        Assert.Equal(2, info["equipments"]!.AsArray().Count);
        Assert.Equal("0", info["equipments"]![1]!["equipment_id"]!.GetValue<string>());
        var equipment = info["equipments"]![0]!.AsObject();
        Assert.Equal("1", equipment["slot"]!.GetValue<string>());
        Assert.Equal("11001", equipment["equipment_id"]!.GetValue<string>());
        Assert.Equal("1", equipment["level"]!.GetValue<string>());
        Assert.Equal("0", equipment["extended_count"]!.GetValue<string>());
        Assert.Equal("0", equipment["additional_parameters"]!["max_hp"]!.GetValue<string>());
        Assert.Equal("0", equipment["additional_parameters"]!["attack"]!.GetValue<string>());
        Assert.Empty(equipment["skills"]!.AsArray());
        AssertNoAuthId(info);
    }

    private static void AssertNoAuthId(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject value:
                Assert.DoesNotContain(value, property => property.Key == "auth_id");
                foreach (var property in value) AssertNoAuthId(property.Value);
                break;
            case JsonArray value:
                foreach (var item in value) AssertNoAuthId(item);
                break;
        }
    }

    private static void AssertString(JsonNode? node)
    {
        var value = Assert.IsAssignableFrom<JsonValue>(node);
        Assert.True(value.TryGetValue<string>(out _));
    }

    private static async Task<(long Units, long Equipment, long Ledger)> ReadViewerAssetsAsync(
        MercenarySupportTestScope scope, long viewerId) =>
        (
            await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id", viewerId),
            await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id", viewerId),
            await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", viewerId));

}
