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
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// PostgreSQL-only acceptance coverage for the encrypted two-player social flow.
/// The disposable schema is deliberately created by the guarded PostgreSQL runner.
/// </summary>
public sealed class PostgresFriendSocialEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeLengthCodeAndLegacyAliasFindTheSamePlayerAndRespectBlocks(string prefix)
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "friend-code-a");
        var b = await EstablishSessionAsync(protocol, prefix, "friend-code-b");
        await scope.SetAliasAsync(b.UserId, "L1183");
        b = await ReauthenticateAsync(protocol, prefix, b.DeviceUuid, b.CryptoKey);
        Assert.Equal("L0000000001183", b.FriendCode);
        var assetsBefore = await scope.AssetLedgerCountAsync();

        var profile = await ProfileAsync(protocol, prefix, a, b.UserId);
        RequireOk(profile);
        Assert.Equal(b.FriendCode, RequiredString(
            protocol.DecryptResponseBody(profile, a.CryptoKey), "friend_code"));

        foreach (var code in new[] { "L1183", "L0000000001183" })
        {
            var search = await PostAsync(protocol, prefix, "/friend/friend_search", a,
                new JsonObject { ["friend_code"] = code });
            RequireOk(search);
            AssertPublicUser(protocol.DecryptResponseBody(search, a.CryptoKey)["friend_data"]!.AsObject(), b);
        }

        RequireOk(await BlacklistAsync(protocol, prefix, b, a.UserId));
        foreach (var code in new[] { "L1183", "L0000000001183" })
        {
            var search = await PostAsync(protocol, prefix, "/friend/friend_search", a,
                new JsonObject { ["friend_code"] = code });
            RequireOk(search);
            Assert.Null(protocol.DecryptResponseBody(search, a.CryptoKey)["friend_data"]);
        }
        RequireOk(await BlacklistAsync(protocol, prefix, b, a.UserId));

        foreach (var code in new[] { a.FriendCode, "L0000000000000", "L00000000a1183", "L000000001183" })
        {
            var search = await PostAsync(protocol, prefix, "/friend/friend_search", a,
                new JsonObject { ["friend_code"] = code });
            RequireOk(search);
            Assert.Null(protocol.DecryptResponseBody(search, a.CryptoKey)["friend_data"]);
        }

        await scope.SetAliasAsync(b.UserId, "ABCD1234567890");
        b = await ReauthenticateAsync(protocol, prefix, b.DeviceUuid, b.CryptoKey);
        Assert.Equal("ABCD1234567890", b.FriendCode);
        var customSearch = await PostAsync(protocol, prefix, "/friend/friend_search", a,
            new JsonObject { ["friend_code"] = b.FriendCode });
        RequireOk(customSearch);
        AssertPublicUser(protocol.DecryptResponseBody(customSearch, a.CryptoKey)["friend_data"]!.AsObject(), b);
        Assert.Equal(assetsBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadOpensTheNativeFriendEntryWhenSocialServiceIsAvailable(string prefix)
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix, "friend-home-entry");

        var preload = await PostAsync(protocol, prefix, "/user/preload", session, new JsonObject());
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray();
        var gate = Assert.Single(settings, setting =>
            setting!["key_category"]!.GetValue<string>() == "friend_start_date");
        Assert.Equal("7005", gate!["id"]!.GetValue<string>());
        Assert.Equal("0", gate["key_id"]!.GetValue<string>());
        Assert.Equal("1", gate["value"]!.GetValue<string>());
        Assert.Equal(settings.Count,
            settings.Select(setting => setting!["id"]!.GetValue<string>()).Distinct().Count());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedLifecyclePersistsListsReplaysAndReleases(string prefix)
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "friend-lifecycle-a");
        var b = await EstablishSessionAsync(protocol, prefix, "friend-lifecycle-b");
        var assetLedgerBefore = await scope.AssetLedgerCountAsync();

        var searchable = await PostAsync(
            protocol, prefix, "/friend/friend_search", a,
            new JsonObject { ["friend_code"] = b.FriendCode });
        Assert.Equal(HttpStatusCode.OK, searchable.StatusCode);
        AssertPublicUser(
            protocol.DecryptResponseBody(searchable, a.CryptoKey)["friend_data"]!.AsObject(), b);

        const string applyOperation = "friend-lifecycle-apply";
        var applied = await ApplyAsync(protocol, prefix, a, b.UserId, 4, applyOperation);
        var applyReplay = await ApplyAsync(protocol, prefix, a, b.UserId, 4, applyOperation);
        Assert.Equal(HttpStatusCode.OK, applied.StatusCode);
        Assert.Equal(HttpStatusCode.OK, applyReplay.StatusCode);
        var appliedBody = protocol.DecryptResponseBody(applied, a.CryptoKey);
        Assert.True(JsonNode.DeepEquals(
            appliedBody, protocol.DecryptResponseBody(applyReplay, a.CryptoKey)));
        Assert.Equal("0", RequiredString(appliedBody, "over_limit_status"));
        Assert.Equal("0", RequiredString(appliedBody, "is_deleted_friend"));
        AssertLists(appliedBody, friends: 0, outgoing: b.UserId, incoming: 0, blacklist: 0);

        var requested = await ListAsync(protocol, prefix, b);
        AssertLists(protocol.DecryptResponseBody(requested, b.CryptoKey), 0, 0, a.UserId, 0);
        var home = await PostAsync(protocol, prefix, "/user/home", b, new JsonObject());
        Assert.Equal("1", protocol.DecryptResponseBody(home, b.CryptoKey)["notifications"]!.AsArray()
            .Single(row => row!["type"]!.ToString() == "50")!["data"]![0]!["count"]!.ToString());
        Assert.Equal(1, await scope.PendingCountAsync(a.UserId, b.UserId, a.UserId));
        Assert.Equal(1, await scope.OperationCountAsync(a.UserId, "friend/friend_apply"));

        const string approvalOperation = "friend-lifecycle-approval";
        var approved = await ApprovalAsync(protocol, prefix, b, a.UserId, 1, approvalOperation);
        var approvalReplay = await ApprovalAsync(protocol, prefix, b, a.UserId, 1, approvalOperation);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            protocol.DecryptResponseBody(approved, b.CryptoKey),
            protocol.DecryptResponseBody(approvalReplay, b.CryptoKey)));
        AssertLists(protocol.DecryptResponseBody(approved, b.CryptoKey), a.UserId, 0, 0, 0);
        Assert.Equal("0", protocol.DecryptResponseBody(approved, b.CryptoKey)["notifications"]!.AsArray()
            .Single(row => row!["type"]!.ToString() == "50")!["data"]![0]!["count"]!.ToString());
        AssertLists(
            protocol.DecryptResponseBody(await ListAsync(protocol, prefix, a), a.CryptoKey),
            b.UserId, 0, 0, 0);
        Assert.Equal(1, await scope.FriendCountAsync(a.UserId, b.UserId));
        Assert.Equal(1, await scope.OperationCountAsync(b.UserId, "friend/friend_approval"));

        const string releaseOperation = "friend-lifecycle-release";
        var released = await ReleaseAsync(protocol, prefix, a, b.UserId, releaseOperation);
        var releaseReplay = await ReleaseAsync(protocol, prefix, a, b.UserId, releaseOperation);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            protocol.DecryptResponseBody(released, a.CryptoKey),
            protocol.DecryptResponseBody(releaseReplay, a.CryptoKey)));
        AssertLists(protocol.DecryptResponseBody(released, a.CryptoKey), 0, 0, 0, 0);
        Assert.Equal(0, await scope.FriendCountAsync(a.UserId, b.UserId));
        Assert.Equal(0, await scope.PendingCountAsync(a.UserId, b.UserId, a.UserId));
        Assert.Equal(1, await scope.OperationCountAsync(a.UserId, "friend/friend_release"));
        Assert.Equal(assetLedgerBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DecisionsPrivacyBlocksAndProtocolFailuresUseDurableSocialState(string prefix)
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "friend-decisions-a");
        var b = await EstablishSessionAsync(protocol, prefix, "friend-decisions-b");
        var c = await EstablishSessionAsync(protocol, prefix, "friend-decisions-c");
        var assetLedgerBefore = await scope.AssetLedgerCountAsync();

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/friend/friend_list", a.CryptoKey, new JsonObject(),
            a.UserId.ToString(CultureInfo.InvariantCulture), a.AccessToken);
        AssertProtocolError(missingSession, HttpStatusCode.BadRequest, "unauthorized");
        var forgedSession = await PostAsync(
            protocol, prefix, "/friend/friend_list", a, new JsonObject(),
            sessionId: $"{a.SessionId}-forged");
        AssertProtocolError(forgedSession, HttpStatusCode.BadRequest, "unauthorized");

        foreach (var body in new JsonObject[]
                 {
                     new(),
                     new() { ["friend_user_id"] = a.UserId },
                     new() { ["friend_user_id"] = -1, ["request_type"] = 4 },
                     new() { ["friend_user_id"] = b.UserId, ["request_type"] = true },
                     new() { ["friend_user_id"] = b.UserId, ["request_type"] = 4, ["extra"] = 1 }
                 })
        {
            var invalid = await PostAsync(protocol, prefix, "/friend/friend_apply", a, body);
            AssertProtocolError(invalid, HttpStatusCode.BadRequest, "invalid_friend_apply_body");
        }

        var missingTarget = await ApplyAsync(protocol, prefix, a, 999_999_999, 4);
        Assert.NotEqual(HttpStatusCode.OK, missingTarget.StatusCode);
        Assert.NotNull(missingTarget.Envelope["error"]);
        Assert.Equal(0, await scope.RelationshipCountAsync(a.UserId, 999_999_999));

        await ApplyAndRequireOkAsync(protocol, prefix, a, c.UserId, 4, "cancel-apply");
        var cancelled = await ApplyAsync(protocol, prefix, a, c.UserId, 0, "cancel");
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        AssertLists(protocol.DecryptResponseBody(cancelled, a.CryptoKey), 0, 0, 0, 0);
        Assert.Equal(0, await scope.RelationshipCountAsync(a.UserId, c.UserId));

        await ApplyAndRequireOkAsync(protocol, prefix, a, c.UserId, 4, "reject-apply");
        var rejected = await ApprovalAsync(protocol, prefix, c, a.UserId, 0, "reject");
        var rejectedNoop = await ApprovalAsync(protocol, prefix, c, a.UserId, 0, "reject-noop");
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        Assert.Equal(HttpStatusCode.OK, rejectedNoop.StatusCode);
        AssertLists(protocol.DecryptResponseBody(rejectedNoop, c.CryptoKey), 0, 0, 0, 0);
        Assert.Equal(0, await scope.RelationshipCountAsync(a.UserId, c.UserId));

        var configuredPartial = await ConfigureAsync(protocol, prefix, b, 1, 1, "config-partial");
        Assert.Equal(HttpStatusCode.OK, configuredPartial.StatusCode);
        AssertPublicSettings(
            protocol.DecryptResponseBody(configuredPartial, b.CryptoKey)["user_public_information"]!.AsObject(),
            b, 1, 1);
        Assert.Equal((1, 1), await scope.SettingsAsync(b.UserId));

        var profileDenied = await ProfileAsync(protocol, prefix, a, b.UserId);
        Assert.NotEqual(HttpStatusCode.OK, profileDenied.StatusCode);
        var rankingRejected = await ApplyAsync(protocol, prefix, a, b.UserId, 1);
        Assert.NotEqual(HttpStatusCode.OK, rankingRejected.StatusCode);
        Assert.Equal(0, await scope.RelationshipCountAsync(a.UserId, b.UserId));
        await ApplyAndRequireOkAsync(protocol, prefix, a, b.UserId, 2, "partial-nice");
        await ApplyAndRequireOkAsync(protocol, prefix, a, b.UserId, 0, "partial-cancel");

        RequireOk(await ConfigureAsync(protocol, prefix, b, 1, 2, "config-code-only"));
        Assert.Equal((1, 2), await scope.SettingsAsync(b.UserId));
        var recommendedRejected = await ApplyAsync(protocol, prefix, a, b.UserId, 3);
        Assert.NotEqual(HttpStatusCode.OK, recommendedRejected.StatusCode);
        await ApplyAndRequireOkAsync(protocol, prefix, a, b.UserId, 4, "code-only-apply");
        RequireOk(await ApprovalAsync(protocol, prefix, b, a.UserId, 1, "code-only-approval"));

        var profileAllowed = await ProfileAsync(protocol, prefix, a, b.UserId);
        Assert.Equal(HttpStatusCode.OK, profileAllowed.StatusCode);
        Assert.Equal(
            b.UserId.ToString(CultureInfo.InvariantCulture),
            RequiredString(
                protocol.DecryptResponseBody(profileAllowed, a.CryptoKey)["profile_user_status"]!.AsObject(),
                "user_id"));

        const string firstBlacklistOperation = "blacklist-first";
        var blocked = await BlacklistAsync(protocol, prefix, a, b.UserId, firstBlacklistOperation);
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);
        AssertLists(protocol.DecryptResponseBody(blocked, a.CryptoKey), 0, 0, 0, b.UserId);
        Assert.Equal(1, await scope.BlockCountAsync(a.UserId, b.UserId));
        Assert.Equal(0, await scope.BlockCountAsync(b.UserId, a.UserId));
        Assert.Equal(0, await scope.FriendCountAsync(a.UserId, b.UserId));
        Assert.NotEqual(HttpStatusCode.OK, (await ProfileAsync(protocol, prefix, a, b.UserId)).StatusCode);

        var unblockedHeaderless = await BlacklistAsync(protocol, prefix, a, b.UserId);
        Assert.Equal(HttpStatusCode.OK, unblockedHeaderless.StatusCode);
        AssertLists(protocol.DecryptResponseBody(unblockedHeaderless, a.CryptoKey), 0, 0, 0, 0);
        Assert.Equal(0, await scope.BlockCountAsync(a.UserId, b.UserId));
        var blacklistReplay = await BlacklistAsync(protocol, prefix, a, b.UserId, firstBlacklistOperation);
        Assert.Equal(HttpStatusCode.OK, blacklistReplay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            protocol.DecryptResponseBody(blocked, a.CryptoKey),
            protocol.DecryptResponseBody(blacklistReplay, a.CryptoKey)));
        Assert.Equal(0, await scope.BlockCountAsync(a.UserId, b.UserId));
        Assert.Equal(2, await scope.OperationCountAsync(a.UserId, "friend/friend_blacklist"));

        RequireOk(await BlacklistAsync(protocol, prefix, b, a.UserId));
        Assert.Equal(1, await scope.BlockCountAsync(b.UserId, a.UserId));
        Assert.Equal(0, await scope.BlockCountAsync(a.UserId, b.UserId));
        RequireOk(await BlacklistAsync(protocol, prefix, b, a.UserId));
        Assert.Equal(0, await scope.BlockCountAsync(b.UserId, a.UserId));

        await ApplyAndRequireOkAsync(protocol, prefix, a, b.UserId, 4, "same-id-apply");
        var operationConflict = await ApplyAsync(protocol, prefix, a, c.UserId, 4, "same-id-apply");
        AssertProtocolError(operationConflict, HttpStatusCode.BadRequest, "friend_operation_conflict");
        Assert.Equal(1, await scope.PendingCountAsync(a.UserId, b.UserId, a.UserId));
        Assert.Equal(0, await scope.RelationshipCountAsync(a.UserId, c.UserId));
        Assert.Equal(assetLedgerBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ConcurrentRequestsAndLimitContentionLeaveOneCanonicalDurableOutcome(string prefix)
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory(new FriendSocialLimits(1, 1, 2, 1, 20));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "friend-concurrent-a");
        var b = await EstablishSessionAsync(protocol, prefix, "friend-concurrent-b");
        var c = await EstablishSessionAsync(protocol, prefix, "friend-concurrent-c");
        var d = await EstablishSessionAsync(protocol, prefix, "friend-concurrent-d");
        var e = await EstablishSessionAsync(protocol, prefix, "friend-concurrent-e");
        var f = await EstablishSessionAsync(protocol, prefix, "friend-concurrent-f");
        var assetLedgerBefore = await scope.AssetLedgerCountAsync();

        var duplicateApply = await Task.WhenAll(
            ApplyAsync(protocol, prefix, a, b.UserId, 4, "duplicate-apply-a"),
            ApplyAsync(protocol, prefix, a, b.UserId, 4, "duplicate-apply-b"));
        Assert.All(duplicateApply, RequireOk);
        Assert.Equal(1, await scope.PendingCountAsync(a.UserId, b.UserId, a.UserId));
        Assert.Equal(1, await scope.RelationshipCountAsync(a.UserId, b.UserId));

        var oppositePending = await ApplyAsync(protocol, prefix, b, a.UserId, 4, "opposite-pending");
        Assert.NotEqual(HttpStatusCode.OK, oppositePending.StatusCode);
        Assert.Equal(1, await scope.PendingCountAsync(a.UserId, b.UserId, a.UserId));
        Assert.Equal(0, await scope.FriendCountAsync(a.UserId, b.UserId));

        var duplicateApproval = await Task.WhenAll(
            ApprovalAsync(protocol, prefix, b, a.UserId, 1, "duplicate-approval-a"),
            ApprovalAsync(protocol, prefix, b, a.UserId, 1, "duplicate-approval-b"));
        Assert.All(duplicateApproval, RequireOk);
        Assert.Equal(1, await scope.FriendCountAsync(a.UserId, b.UserId));
        Assert.Equal(1, await scope.RelationshipCountAsync(a.UserId, b.UserId));

        await ApplyAndRequireOkAsync(protocol, prefix, c, d.UserId, 4, "contention-c");
        var outgoingLimited = await ApplyAsync(protocol, prefix, c, e.UserId, 4, "outgoing-limit");
        Assert.NotEqual(HttpStatusCode.OK, outgoingLimited.StatusCode);
        Assert.Equal(1, await scope.PendingForRequesterAsync(c.UserId));
        await ApplyAndRequireOkAsync(protocol, prefix, e, d.UserId, 4, "contention-e");
        var incomingLimited = await ApplyAsync(protocol, prefix, f, d.UserId, 4, "incoming-limit");
        Assert.NotEqual(HttpStatusCode.OK, incomingLimited.StatusCode);
        Assert.Equal(2, await scope.PendingForTargetAsync(d.UserId));
        var approvals = await Task.WhenAll(
            ApprovalAsync(protocol, prefix, d, c.UserId, 1, "contention-approve-c"),
            ApprovalAsync(protocol, prefix, d, e.UserId, 1, "contention-approve-e"));
        Assert.Single(approvals, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(approvals, response => response.StatusCode != HttpStatusCode.OK);
        Assert.Equal(1, await scope.FriendsForAsync(d.UserId));
        Assert.Equal(1, await scope.FriendCountAsync(c.UserId, d.UserId) +
                        await scope.FriendCountAsync(e.UserId, d.UserId));

        RequireOk(await BlacklistAsync(protocol, prefix, c, a.UserId, "blacklist-limit-first"));
        var blacklistLimited = await BlacklistAsync(protocol, prefix, c, b.UserId, "blacklist-limit-second");
        Assert.NotEqual(HttpStatusCode.OK, blacklistLimited.StatusCode);
        Assert.Equal(1, await scope.BlacklistForAsync(c.UserId));
        Assert.Equal(assetLedgerBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FactoryRebuildRestoresSettingsThenNewLoginInvalidatesTheOldSession(string prefix)
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        SessionCredentials a;
        SessionCredentials b;
        JsonObject approvalBeforeRebuild;
        long assetLedgerBefore;
        using (var factory = scope.CreateFactory())
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            a = await EstablishSessionAsync(protocol, prefix, "friend-rebuild-a");
            b = await EstablishSessionAsync(protocol, prefix, "friend-rebuild-b");
            assetLedgerBefore = await scope.AssetLedgerCountAsync();
            RequireOk(await ConfigureAsync(protocol, prefix, b, 1, 2, "rebuild-config"));
            await ApplyAndRequireOkAsync(protocol, prefix, a, b.UserId, 4, "rebuild-apply");
            var approval = await ApprovalAsync(protocol, prefix, b, a.UserId, 1, "rebuild-approval");
            RequireOk(approval);
            approvalBeforeRebuild = protocol.DecryptResponseBody(approval, b.CryptoKey);
        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        // Replay before rotating authentication: application reconstruction must preserve the response.
        var replay = await ApprovalAsync(rebuiltProtocol, prefix, b, a.UserId, 1, "rebuild-approval");
        RequireOk(replay);
        Assert.True(JsonNode.DeepEquals(approvalBeforeRebuild,
            rebuiltProtocol.DecryptResponseBody(replay, b.CryptoKey)));
        Assert.Equal(1, await scope.OperationCountAsync(b.UserId, "friend/friend_approval"));
        var rotatedA = await ReauthenticateAsync(rebuiltProtocol, prefix, a.DeviceUuid, a.CryptoKey);
        var rotatedB = await ReauthenticateAsync(rebuiltProtocol, prefix, b.DeviceUuid, b.CryptoKey);

        var stale = await PostAsync(rebuiltProtocol, prefix, "/friend/friend_list", b, new JsonObject());
        AssertProtocolError(stale, HttpStatusCode.BadRequest, "unauthorized");
        var preload = await PostAsync(rebuiltProtocol, prefix, "/user/preload", rotatedB, new JsonObject());
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var preloadBody = rebuiltProtocol.DecryptResponseBody(preload, rotatedB.CryptoKey);
        Assert.Equal("1", RequiredString(preloadBody, "profile_settings"));
        Assert.Equal("2", RequiredString(preloadBody, "friend_request_settings"));
        Assert.Equal((1, 2), await scope.SettingsAsync(rotatedB.UserId));
        AssertLists(
            rebuiltProtocol.DecryptResponseBody(
                await ListAsync(rebuiltProtocol, prefix, rotatedA), rotatedA.CryptoKey),
            rotatedB.UserId, 0, 0, 0);
        var profile = await ProfileAsync(rebuiltProtocol, prefix, rotatedA, rotatedB.UserId);
        Assert.Equal(HttpStatusCode.OK, profile.StatusCode);
        Assert.Equal(assetLedgerBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DirectoryUsesRealPlayersAndExcludesPendingBlockedAndCodeOnlyTargets(string prefix)
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "directory-a");
        var b = await EstablishSessionAsync(protocol, prefix, "directory-b");
        var c = await EstablishSessionAsync(protocol, prefix, "directory-c");
        var d = await EstablishSessionAsync(protocol, prefix, "directory-d");
        Assert.Equal(0, await scope.SettingsRowCountAsync());
        var initial = await PostAsync(protocol, prefix, "/friend/friend_recommended_list", a, new JsonObject());
        RequireOk(initial);
        Assert.Equal(new[] { b.UserId, c.UserId, d.UserId },
            UserIds(protocol.DecryptResponseBody(initial, a.CryptoKey)["friend_recommended_list"]!.AsArray()));
        Assert.Equal(0, await scope.SettingsRowCountAsync());
        RequireOk(await ConfigureAsync(protocol, prefix, b, 0, 2, "directory-code-only"));
        await ApplyAndRequireOkAsync(protocol, prefix, a, c.UserId, 4, "directory-pending");
        var filtered = await PostAsync(protocol, prefix, "/friend/friend_recommended_list", a, new JsonObject());
        RequireOk(filtered);
        Assert.Equal(new[] { d.UserId },
            UserIds(protocol.DecryptResponseBody(filtered, a.CryptoKey)["friend_recommended_list"]!.AsArray()));
        RequireOk(await BlacklistAsync(protocol, prefix, d, a.UserId, "directory-opposite-block"));
        var blockedSearch = await PostAsync(protocol, prefix, "/friend/friend_search", a,
            new JsonObject { ["friend_code"] = d.FriendCode });
        RequireOk(blockedSearch);
        Assert.Null(protocol.DecryptResponseBody(blockedSearch, a.CryptoKey)["friend_data"]);
        var noCandidates = await PostAsync(protocol, prefix, "/friend/friend_recommended_list", a, new JsonObject());
        RequireOk(noCandidates);
        Assert.Empty(protocol.DecryptResponseBody(noCandidates, a.CryptoKey)["friend_recommended_list"]!.AsArray());
        Assert.Empty(protocol.DecryptResponseBody(await ListAsync(protocol, prefix, a), a.CryptoKey)["blacklist"]!.AsArray());
        var codeOnlySearch = await PostAsync(protocol, prefix, "/friend/friend_search", a,
            new JsonObject { ["friend_code"] = b.FriendCode });
        RequireOk(codeOnlySearch);
        AssertPublicUser(protocol.DecryptResponseBody(codeOnlySearch, a.CryptoKey)["friend_data"]!.AsObject(), b);
    }

    [Fact]
    public async Task ResponseSnapshotFailureRollsBackRelationshipSettingsAndOperationClaim()
    {
        await using var scope = await PostgresFriendSocialEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, "/api", "rollback-a");
        var b = await EstablishSessionAsync(protocol, "/api", "rollback-b");
        var social = factory.Services.GetRequiredService<IFriendSocialStore>();
        var session = new FriendSession(a.UserId, a.AccessToken, a.SessionId, a.DeviceUuid);
        var command = new FriendMutationCommand(session, b.UserId, FriendRelationshipOperation.Apply,
            4, "friend/friend_apply", "rollback-apply", "rollback-apply-v1", DateTimeOffset.UtcNow);
        var ledgerBefore = await scope.AssetLedgerCountAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => social.MutateAsync(command,
            _ => throw new InvalidOperationException("test response failure"), CancellationToken.None));
        Assert.Equal(0, await scope.RelationshipCountAsync(a.UserId, b.UserId));
        Assert.Equal(0, await scope.OperationRowCountAsync(a.UserId));
        var settings = new FriendSettingsCommand(session, 1, 2, "rollback-settings", "rollback-settings-v1", DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<InvalidOperationException>(() => social.ConfigureAsync(settings,
            _ => throw new InvalidOperationException("test response failure"), CancellationToken.None));
        Assert.Equal(0, await scope.SettingsRowCountAsync());
        Assert.Equal(0, await scope.OperationRowCountAsync(a.UserId));
        var retried = await social.MutateAsync(command, _ => "{}", CancellationToken.None);
        Assert.Equal(FriendSocialStatus.Completed, retried.Status);
        Assert.Equal(1, await scope.PendingCountAsync(a.UserId, b.UserId, a.UserId));
        Assert.Equal(1, await scope.OperationRowCountAsync(a.UserId));
        Assert.Equal(ledgerBefore, await scope.AssetLedgerCountAsync());
    }

    private static async Task ApplyAndRequireOkAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, int requestType,
        string operationId) => RequireOk(await ApplyAsync(protocol, prefix, session, target, requestType, operationId));

    private static Task<ProtocolHttpResponse> ApplyAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, int requestType,
        string? operationId = null) =>
        PostAsync(protocol, prefix, "/friend/friend_apply", session, new JsonObject
        {
            ["friend_user_id"] = target,
            ["request_type"] = requestType
        }, operationId);

    private static Task<ProtocolHttpResponse> ApprovalAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, int isApproval,
        string? operationId = null) =>
        PostAsync(protocol, prefix, "/friend/friend_approval", session, new JsonObject
        {
            ["friend_user_id"] = target,
            ["is_approval"] = isApproval
        }, operationId);

    private static Task<ProtocolHttpResponse> ReleaseAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, string? operationId = null) =>
        PostAsync(protocol, prefix, "/friend/friend_release", session,
            new JsonObject { ["friend_user_id"] = target }, operationId);

    private static Task<ProtocolHttpResponse> BlacklistAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, string? operationId = null) =>
        PostAsync(protocol, prefix, "/friend/friend_blacklist", session,
            new JsonObject { ["friend_user_id"] = target }, operationId);

    private static Task<ProtocolHttpResponse> ConfigureAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, int profileSettings,
        int requestSettings, string? operationId = null) =>
        PostAsync(protocol, prefix, "/friend/friend_config", session, new JsonObject
        {
            ["profile_settings"] = profileSettings,
            ["friend_request_settings"] = requestSettings
        }, operationId);

    private static Task<ProtocolHttpResponse> ListAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session) =>
        PostAsync(protocol, prefix, "/friend/friend_list", session, new JsonObject());

    private static Task<ProtocolHttpResponse> ProfileAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target) =>
        PostAsync(protocol, prefix, "/user/profile", session,
            new JsonObject { ["request_user_id"] = target });

    private static Task<ProtocolHttpResponse> PostAsync(
        ProtocolTestClient protocol, string prefix, string route, SessionCredentials session, JsonObject body,
        string? operationId = null, string? sessionId = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}{route}", session.CryptoKey, body,
            session.UserId.ToString(CultureInfo.InvariantCulture), session.AccessToken,
            sessionId ?? session.SessionId, operationId: operationId);

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol, string prefix, string label)
    {
        var uuid = $"postgres-friend-{label}-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = long.Parse(RequiredString(authBody, "user_id"), CultureInfo.InvariantCulture);
        var cryptoKey = RequiredString(authBody, "crypto_key");
        Assert.Equal($"L{userId:D13}", RequiredString(authBody, "user_alias_id"));
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid },
            userId.ToString(CultureInfo.InvariantCulture), accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.Equal($"L{userId:D13}", RequiredString(
            protocol.DecryptResponseBody(create, ProtocolCrypto.FixedKey), "user_alias_id"));
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid },
            userId.ToString(CultureInfo.InvariantCulture), accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        var preload = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload", cryptoKey, new JsonObject(),
            userId.ToString(CultureInfo.InvariantCulture),
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        Assert.Equal($"L{userId:D13}", RequiredString(
            protocol.DecryptResponseBody(preload, cryptoKey), "friend_code"));
        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid,
            RequiredString(protocol.DecryptResponseBody(preload, cryptoKey), "friend_code"));
    }

    private static async Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol, string prefix, string uuid, string cryptoKey)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = long.Parse(RequiredString(authBody, "user_id"), CultureInfo.InvariantCulture);
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid },
            userId.ToString(CultureInfo.InvariantCulture), accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        var session = new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid,
            string.Empty);
        var preload = await PostAsync(protocol, prefix, "/user/preload", session, new JsonObject());
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        Assert.Equal(RequiredString(authBody, "user_alias_id"),
            RequiredString(protocol.DecryptResponseBody(preload, cryptoKey), "friend_code"));
        return session with
        {
            FriendCode = RequiredString(protocol.DecryptResponseBody(preload, cryptoKey), "friend_code")
        };
    }

    private static void RequireOk(ProtocolHttpResponse response) =>
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

    private static void AssertProtocolError(
        ProtocolHttpResponse response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    private static void AssertLists(
        JsonObject body, long friends, long outgoing, long incoming, long blacklist) =>
        AssertLists(
            body,
            friends == 0 ? Array.Empty<long>() : [friends],
            outgoing == 0 ? Array.Empty<long>() : [outgoing],
            incoming == 0 ? Array.Empty<long>() : [incoming],
            blacklist == 0 ? Array.Empty<long>() : [blacklist]);

    private static void AssertLists(
        JsonObject body, IReadOnlyList<long> friends, IReadOnlyList<long> outgoing,
        IReadOnlyList<long> incoming, IReadOnlyList<long> blacklist)
    {
        Assert.Equal(friends, UserIds(body["friend"]!.AsArray()));
        Assert.Equal(outgoing, UserIds(body["request"]!.AsArray()));
        Assert.Equal(incoming, UserIds(body["requested"]!.AsArray()));
        Assert.Equal(blacklist, UserIds(body["blacklist"]!.AsArray()));
    }

    private static long[] UserIds(JsonArray users) =>
        users.Select(user => long.Parse(
                RequiredString(user!.AsObject(), "user_id"), CultureInfo.InvariantCulture))
            .OrderBy(userId => userId)
            .ToArray();

    private static void AssertPublicUser(JsonObject user, SessionCredentials expected) =>
        AssertPublicSettings(user, expected, profileSettings: null, requestSettings: null);

    private static void AssertPublicSettings(
        JsonObject user, SessionCredentials expected, int? profileSettings, int? requestSettings)
    {
        var fields = new[]
        {
            "user_id", "user_name", "friend_code", "user_rank", "favorite_unit_id",
            "is_view_promotion", "last_login_time", "last_login_desc_order_id", "friend_num",
            "friend_requested_num", "profile_settings", "friend_request_settings", "friend_status",
            "is_deleted", "mercenaries"
        };
        Assert.All(fields, field => Assert.True(user.ContainsKey(field), $"Missing public field {field}."));
        Assert.Equal(expected.UserId.ToString(CultureInfo.InvariantCulture), RequiredString(user, "user_id"));
        Assert.Equal(expected.FriendCode, RequiredString(user, "friend_code"));
        Assert.Empty(user["mercenaries"]!.AsArray());
        if (profileSettings is not null)
        {
            Assert.Equal(profileSettings.Value.ToString(CultureInfo.InvariantCulture), RequiredString(user, "profile_settings"));
        }

        if (requestSettings is not null)
        {
            Assert.Equal(requestSettings.Value.ToString(CultureInfo.InvariantCulture), RequiredString(user, "friend_request_settings"));
        }
    }

    private static string RequiredString(JsonObject body, string property) =>
        body[property]?.GetValue<string>() ??
        throw new InvalidOperationException($"Expected '{property}' to be a string.");

    private sealed record SessionCredentials(
        long UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid,
        string FriendCode);

    private sealed class PostgresFriendSocialEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresFriendSocialEndpointScope(
            string schemaConnectionString, string schemaName, string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresFriendSocialEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_friend_social_endpoint_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($"CREATE SCHEMA \"{schemaName}\";", connection);
                await command.ExecuteNonQueryAsync();
                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                return new PostgresFriendSocialEndpointScope(
                    schemaConnectionString, schemaName, connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public PostgresFriendSocialEndpointFactory CreateFactory(FriendSocialLimits? limits = null) =>
            new(ConnectionString, limits);

        public async Task SetAliasAsync(long userId, string alias)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE players SET alias_id = @alias WHERE user_id = @user_id;", connection);
            command.Parameters.AddWithValue("alias", alias);
            command.Parameters.AddWithValue("user_id", userId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public Task<long> RelationshipCountAsync(long first, long second) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM friend_relationships WHERE low_user_id = @low AND high_user_id = @high;",
                first, second);

        public Task<long> PendingCountAsync(long first, long second, long requester) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM friend_relationships WHERE low_user_id = @low AND high_user_id = @high AND requester_user_id = @requester AND NOT is_friend;",
                first, second, requester: requester);

        public Task<long> FriendCountAsync(long first, long second) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM friend_relationships WHERE low_user_id = @low AND high_user_id = @high AND is_friend;",
                first, second);

        public Task<long> BlockCountAsync(long owner, long target) =>
            owner < target
                ? ScalarAsync(
                    "SELECT COUNT(*) FROM friend_relationships WHERE low_user_id = @low AND high_user_id = @high AND low_user_blocked;",
                    owner, target)
                : ScalarAsync(
                    "SELECT COUNT(*) FROM friend_relationships WHERE low_user_id = @low AND high_user_id = @high AND high_user_blocked;",
                    owner, target);

        public Task<long> FriendsForAsync(long userId) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM friend_relationships WHERE is_friend AND (low_user_id = @user_id OR high_user_id = @user_id);",
                userId: userId);

        public Task<long> PendingForRequesterAsync(long userId) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM friend_relationships WHERE requester_user_id = @user_id AND NOT is_friend;",
                userId: userId);

        public Task<long> PendingForTargetAsync(long userId) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM friend_relationships WHERE requester_user_id <> @user_id AND (low_user_id = @user_id OR high_user_id = @user_id) AND NOT is_friend;",
                userId: userId);

        public Task<long> BlacklistForAsync(long userId) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM friend_relationships WHERE (low_user_id = @user_id AND low_user_blocked) OR (high_user_id = @user_id AND high_user_blocked);",
                userId: userId);

        public Task<long> OperationCountAsync(long userId, string route) =>
            ScalarAsync(
                "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = @route AND state = 'completed';",
                userId: userId, route: route);

        public Task<long> AssetLedgerCountAsync() =>
            ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger;");

        public Task<long> SettingsRowCountAsync() =>
            ScalarAsync("SELECT COUNT(*) FROM friend_social_settings;");

        public Task<long> OperationRowCountAsync(long userId) =>
            ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id;", userId: userId);

        public async Task<(int ProfileSettings, int RequestSettings)> SettingsAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT profile_settings, friend_request_settings FROM friend_social_settings WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync(), "Expected persisted friend settings.");
            return (reader.GetInt32(0), reader.GetInt32(1));
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

        private async Task<long> ScalarAsync(
            string sql, long? first = null, long? second = null, long? requester = null,
            long? userId = null, string? route = null)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            if (first is not null)
            {
                command.Parameters.AddWithValue("low", Math.Min(first.Value, second!.Value));
                command.Parameters.AddWithValue("high", Math.Max(first.Value, second.Value));
            }

            if (requester is not null)
            {
                command.Parameters.AddWithValue("requester", requester.Value);
            }

            if (userId is not null)
            {
                command.Parameters.AddWithValue("user_id", userId.Value);
            }

            if (route is not null)
            {
                command.Parameters.AddWithValue("route", route);
            }

            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        private static async Task DropSchemaAsync(string schemaConnectionString, string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PostgresFriendSocialEndpointFactory(
        string connectionString, FriendSocialLimits? limits) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

            if (limits is not null)
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<FriendSocialLimits>();
                    services.AddSingleton(limits);
                });
            }
        }
    }
}
