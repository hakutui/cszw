using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendFlowServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoginDisplayRepairsLegacyStoredReceiptFields(bool unixDisplay)
    {
        var realNow = new DateTimeOffset(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
        var serverNow = new DateTimeOffset(2020, 4, 15, 16, 30, 0, TimeSpan.FromHours(9));
        var login = realNow.AddHours(-26);
        var stored = new JsonObject
        {
            ["last_login_time"] = unixDisplay ? login.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture) : ProtocolTime.Format(login),
            ["last_login_desc_order_id"] = ProtocolTime.Format(login)
        };
        var response = (JsonObject)stored.DeepClone();
        FriendFlowService.ProjectLoginTime(response, realNow, serverNow);
        Assert.Equal(ProtocolTime.Format(serverNow.AddHours(-26)), response["last_login_time"]!.ToString());
        Assert.Equal(login.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), response["last_login_desc_order_id"]!.ToString());
        Assert.Equal(ProtocolTime.Format(login), stored["last_login_desc_order_id"]!.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    public void LoginDisplayRepairsLegacyEmptyReceiptFields(string value)
    {
        var row = new JsonObject { ["last_login_time"] = value, ["last_login_desc_order_id"] = value };
        FriendFlowService.ProjectLoginTime(row, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(-6));
        Assert.Equal("", row["last_login_time"]!.ToString());
        Assert.Equal("0", row["last_login_desc_order_id"]!.ToString());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(120)]
    [InlineData(1560)]
    [InlineData(10380)]
    public void LoginDisplayPreservesRealElapsedAgeOnHistoricalHeaderClock(int minutes)
    {
        var realNow = new DateTimeOffset(2026, 10, 22, 12, 0, 0, TimeSpan.Zero);
        var serverNow = new DateTimeOffset(2020, 4, 15, 16, 30, 0, TimeSpan.FromHours(9));
        var login = realNow.AddMinutes(-minutes);
        var user = new FriendPublicUser(2, "Friend", "L2", 1, 100101, false, login, 0, 0, 0, 0, 0);
        var row = FriendFlowService.BuildUser(user);
        Assert.True(ProtocolTime.TryParse(row["last_login_time"]!.ToString(), out var unprojected));
        Assert.True(unprojected > serverNow);
        FriendFlowService.ProjectLoginTime(row, realNow, serverNow);
        Assert.True(ProtocolTime.TryParse(row["last_login_time"]!.ToString(), out var projected));
        Assert.Equal(TimeSpan.FromMinutes(minutes), serverNow - projected);
        Assert.Equal(login.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture), row["last_login_desc_order_id"]!.ToString());
        var never = FriendFlowService.BuildUser(user with { LastLoginAt = null });
        FriendFlowService.ProjectLoginTime(never, realNow, serverNow);
        Assert.Equal("", never["last_login_time"]!.ToString());
        Assert.Equal("0", never["last_login_desc_order_id"]!.ToString());
    }

    [Fact]
    public async Task ApplyNormalizesRouteAndReplaysAnExplicitOperation()
    {
        var (players, player) = await CreatePlayerAsync();
        var social = new FakeFriendSocialStore();
        var flow = new FriendFlowService(players, social, TimeProvider.System);
        var request = CreateRequest(
            player,
            new JsonObject { ["friend_user_id"] = "2", ["request_type"] = 4 },
            operationId: "friend-apply-1");

        var first = await flow.ApplyAsync(request, CancellationToken.None);
        var replay = await flow.ApplyAsync(request, CancellationToken.None);

        Assert.Equal("friend/friend_apply", social.LastMutation!.Route);
        Assert.Equal(FriendRelationshipOperation.Apply, social.LastMutation.Operation);
        Assert.Equal(4, social.LastMutation.RequestType);
        Assert.Equal(2, social.LastMutation.TargetUserId);
        Assert.Equal("0", first.Body["over_limit_status"]!.GetValue<string>());
        Assert.Equal("0", first.Body["is_deleted_friend"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(first.Body, replay.Body));
        Assert.Equal(1, social.ReplayCount);
    }

    [Fact]
    public async Task HeaderlessOperationsAreIndependentAndUseDomainOnlyFingerprints()
    {
        var (players, player) = await CreatePlayerAsync();
        var social = new FakeFriendSocialStore();
        var flow = new FriendFlowService(players, social, TimeProvider.System);

        await flow.ApplyAsync(
            CreateRequest(player, new JsonObject { ["friend_user_id"] = 2, ["request_type"] = 3 }),
            CancellationToken.None);
        var first = social.LastMutation!;
        await flow.ApplyAsync(
            CreateRequest(
                player,
                new JsonObject
                {
                    ["uuid"] = player.DeviceUuid,
                    ["user_id"] = player.UserId.ToString(),
                    ["friend_user_id"] = "2",
                    ["request_type"] = "3"
                }),
            CancellationToken.None);
        var second = social.LastMutation!;

        Assert.NotEqual(first.OperationId, second.OperationId);
        Assert.Equal(first.RequestFingerprint, second.RequestFingerprint);
        Assert.Equal(2, social.CompletedMutationCount);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("float_target")]
    [InlineData("standalone_user_id")]
    public async Task ApplyRejectsUnknownOrInvalidNativeBodies(string kind)
    {
        var (players, player) = await CreatePlayerAsync();
        var flow = new FriendFlowService(players, new FakeFriendSocialStore(), TimeProvider.System);
        var body = new JsonObject { ["friend_user_id"] = 2, ["request_type"] = 1 };
        switch (kind)
        {
            case "unknown":
                body["unexpected"] = "value";
                break;
            case "float_target":
                body["friend_user_id"] = 2.5;
                break;
            case "standalone_user_id":
                body["user_id"] = player.UserId;
                break;
        }

        var exception = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.ApplyAsync(CreateRequest(player, body), CancellationToken.None));

        Assert.Equal("invalid_friend_apply_body", exception.Code);
    }

    [Fact]
    public async Task ForgedSessionIsRejectedBeforeTheSocialStore()
    {
        var (players, player) = await CreatePlayerAsync();
        var social = new FakeFriendSocialStore();
        var flow = new FriendFlowService(players, social, TimeProvider.System);
        var forged = CreateRequest(
            player,
            new JsonObject { ["friend_user_id"] = 2, ["request_type"] = 1 }) with
        {
            Header = new ProtocolHeader
            {
                AccessToken = player.AccessToken,
                SessionId = $"{player.SessionId}-forged"
            }
        };

        var exception = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.ApplyAsync(forged, CancellationToken.None));

        Assert.Equal("unauthorized", exception.Code);
        Assert.Null(social.LastMutation);
    }

    [Fact]
    public async Task ConfigureMapsPublicInformationAndValidation()
    {
        var (players, player) = await CreatePlayerAsync();
        var social = new FakeFriendSocialStore();
        var flow = new FriendFlowService(players, social, TimeProvider.System);

        var response = await flow.ConfigureAsync(
            CreateRequest(
                player,
                new JsonObject { ["profile_settings"] = "1", ["friend_request_settings"] = 2 },
                operationId: "friend-config-1"),
            CancellationToken.None);

        var settings = social.LastSettings ?? throw new InvalidOperationException("Configuration was not stored.");
        Assert.Equal(1, settings.ProfileSettings);
        Assert.Equal(2, settings.FriendRequestSettings);
        var information = response.Body["user_public_information"]!.AsObject();
        Assert.Equal("2", information["user_id"]!.GetValue<string>());
        Assert.Equal("L0000000000002", information["friend_code"]!.GetValue<string>());
        Assert.Equal("0", information["is_deleted"]!.GetValue<string>());
        Assert.Empty(information["mercenaries"]!.AsArray());
    }

    private static async Task<(InMemoryPlayerStore Players, PlayerRecord Player)> CreatePlayerAsync()
    {
        var players = new InMemoryPlayerStore();
        var pending = await players.GetOrCreatePendingAsync($"friend-flow-{Guid.NewGuid():N}", CancellationToken.None);
        var player = await players.LoginAsync(pending.UserId, CancellationToken.None);
        return (players, player);
    }

    private static ProtocolRequest CreateRequest(
        PlayerRecord player,
        JsonObject body,
        string? operationId = null) =>
        new(
            new ProtocolHeader { AccessToken = player.AccessToken, SessionId = player.SessionId },
            body,
            IsEncrypted: true,
            EncryptionKey: player.CryptoKey,
            Player: player)
        {
            OperationId = operationId
        };

    private sealed class FakeFriendSocialStore : IFriendSocialStore
    {
        private readonly FriendListSnapshot snapshot = new([], [], [], []);
        private readonly FriendPublicUser publicUser = new(
            2,
            "Friend",
            "L2",
            1,
            100101,
            false,
            DateTimeOffset.FromUnixTimeSeconds(1),
            0,
            0,
            0,
            0,
            0);
        private readonly Dictionary<string, (string Fingerprint, string Response)> mutations = [];
        private readonly Dictionary<string, (string Fingerprint, string Response)> configurations = [];

        public FriendMutationCommand? LastMutation { get; private set; }

        public FriendSettingsCommand? LastSettings { get; private set; }

        public int ReplayCount { get; private set; }

        public int CompletedMutationCount { get; private set; }

        public Task<FriendPublicUser?> ReadSelfAsync(FriendSession session, CancellationToken cancellationToken) =>
            Task.FromResult<FriendPublicUser?>(publicUser);

        public Task<FriendListSnapshot?> ReadListAsync(FriendSession session, CancellationToken cancellationToken) =>
            Task.FromResult<FriendListSnapshot?>(snapshot);

        public Task<FriendDirectoryResult> FindAsync(
            FriendSession session,
            string? friendCode,
            CancellationToken cancellationToken) =>
            Task.FromResult(new FriendDirectoryResult(true, friendCode is null ? [publicUser] : [publicUser]));

        public Task<FriendSocialResult> MutateAsync(
            FriendMutationCommand command,
            Func<FriendListSnapshot, string> responseFactory,
            CancellationToken cancellationToken)
        {
            LastMutation = command;
            if (mutations.TryGetValue(command.OperationId, out var existing))
            {
                if (!string.Equals(existing.Fingerprint, command.RequestFingerprint, StringComparison.Ordinal))
                {
                    return Task.FromResult(new FriendSocialResult(FriendSocialStatus.Conflict));
                }

                ReplayCount++;
                return Task.FromResult(new FriendSocialResult(FriendSocialStatus.Replayed, existing.Response));
            }

            var response = responseFactory(snapshot);
            mutations.Add(command.OperationId, (command.RequestFingerprint, response));
            CompletedMutationCount++;
            return Task.FromResult(new FriendSocialResult(FriendSocialStatus.Completed, response));
        }

        public Task<FriendSocialResult> ConfigureAsync(
            FriendSettingsCommand command,
            Func<FriendPublicUser, string> responseFactory,
            CancellationToken cancellationToken)
        {
            LastSettings = command;
            if (configurations.TryGetValue(command.OperationId, out var existing))
            {
                return Task.FromResult(
                    new FriendSocialResult(
                        string.Equals(existing.Fingerprint, command.RequestFingerprint, StringComparison.Ordinal)
                            ? FriendSocialStatus.Replayed
                            : FriendSocialStatus.Conflict,
                        existing.Response));
            }

            var response = responseFactory(publicUser);
            configurations.Add(command.OperationId, (command.RequestFingerprint, response));
            return Task.FromResult(new FriendSocialResult(FriendSocialStatus.Completed, response));
        }

        public Task<bool> CanReadProfileAsync(
            FriendSession session,
            long targetUserId,
            CancellationToken cancellationToken) =>
            Task.FromResult(targetUserId == session.UserId || targetUserId == publicUser.UserId);
    }
}
