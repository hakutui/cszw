using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendNiceFlowServiceTests
{
    [Fact]
    public async Task SendUsesDomainOnlyFingerprintAndReplaysExplicitOperation()
    {
        var (players, player) = await CreatePlayerAsync();
        var store = new FakeFriendNiceStore();
        var now = new DateTimeOffset(2026, 9, 5, 1, 2, 3, TimeSpan.Zero);
        var flow = new FriendNiceFlowService(players, store, new FixedTimeProvider(now));
        var request = CreateRequest(player, new JsonObject { ["nice_user_id"] = "3" }, "nice-1");

        var first = await flow.SendAsync(request, CancellationToken.None);
        var replay = await flow.SendAsync(request, CancellationToken.None);

        Assert.Equal("nice-1", store.LastCommand!.OperationId);
        Assert.Equal(3, store.LastCommand.TargetUserId);
        Assert.Equal(now, store.LastCommand.RequestedAtUtc);
        Assert.Equal(1, store.ReplayCount);
        Assert.True(JsonNode.DeepEquals(first.Body, replay.Body));
        Assert.Equal(2, first.Body.Count);
        Assert.Equal(["2", "3"], first.Body["sent_user_ids"]!.AsArray().Select(value => value!.GetValue<string>()));
        Assert.Equal("0", first.Body["is_deleted_friend"]!.GetValue<string>());

        await flow.SendAsync(
            CreateRequest(player, new JsonObject { ["nice_user_id"] = 3 }),
            CancellationToken.None);
        var headerlessFirst = store.LastCommand!;
        await flow.SendAsync(
            CreateRequest(
                player,
                new JsonObject
                {
                    ["uuid"] = player.DeviceUuid,
                    ["user_id"] = player.UserId.ToString(),
                    ["nice_user_id"] = "3"
                }),
            CancellationToken.None);
        var headerlessSecond = store.LastCommand!;

        Assert.NotEqual(headerlessFirst.OperationId, headerlessSecond.OperationId);
        Assert.Equal(headerlessFirst.RequestFingerprint, headerlessSecond.RequestFingerprint);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("float")]
    [InlineData("bool")]
    [InlineData("overflow")]
    [InlineData("self")]
    [InlineData("unknown")]
    public async Task SendRejectsMalformedNativeBodies(string kind)
    {
        var (players, player) = await CreatePlayerAsync();
        var store = new FakeFriendNiceStore();
        var flow = new FriendNiceFlowService(players, store, TimeProvider.System);
        var body = new JsonObject { ["nice_user_id"] = 3 };
        switch (kind)
        {
            case "missing":
                body.Remove("nice_user_id");
                break;
            case "float":
                body["nice_user_id"] = 3.5;
                break;
            case "bool":
                body["nice_user_id"] = true;
                break;
            case "overflow":
                body["nice_user_id"] = "2147483648";
                break;
            case "self":
                body["nice_user_id"] = player.UserId;
                break;
            case "unknown":
                body["unexpected"] = "value";
                break;
        }

        var exception = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.SendAsync(CreateRequest(player, body), CancellationToken.None));

        Assert.Equal("invalid_friend_nice_body", exception.Code);
        Assert.Null(store.LastCommand);
    }

    [Fact]
    public async Task SendRequiresEncryptedExactSessionAndMapsStoreErrors()
    {
        var (players, player) = await CreatePlayerAsync();
        var store = new FakeFriendNiceStore();
        var flow = new FriendNiceFlowService(players, store, TimeProvider.System);
        var request = CreateRequest(player, new JsonObject { ["nice_user_id"] = 3 });

        var unencrypted = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.SendAsync(request with { IsEncrypted = false }, CancellationToken.None));
        Assert.Equal("friend_requires_encryption", unencrypted.Code);

        var forged = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.SendAsync(
                request with { Header = new ProtocolHeader { AccessToken = player.AccessToken, SessionId = "forged" } },
                CancellationToken.None));
        Assert.Equal("unauthorized", forged.Code);
        Assert.Null(store.LastCommand);

    }

    [Theory]
    [InlineData((int)FriendSocialStatus.Unauthorized, "unauthorized")]
    [InlineData((int)FriendSocialStatus.TargetNotFound, "friend_target_unavailable")]
    [InlineData((int)FriendSocialStatus.Conflict, "friend_operation_conflict")]
    [InlineData((int)FriendSocialStatus.Blocked, "friend_relationship_blocked")]
    [InlineData((int)FriendSocialStatus.LimitExceeded, "friend_limit_exceeded")]
    public async Task SendMapsStoreBusinessStatuses(int status, string expectedCode)
    {
        var (players, player) = await CreatePlayerAsync();
        var store = new FakeFriendNiceStore { ForcedStatus = (FriendSocialStatus)status };
        var flow = new FriendNiceFlowService(players, store, TimeProvider.System);

        var exception = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.SendAsync(
                CreateRequest(player, new JsonObject { ["nice_user_id"] = 3 }),
                CancellationToken.None));

        Assert.Equal(expectedCode, exception.Code);
    }

    [Fact]
    public async Task HistoryHasExactNativeShapeAndStableUtcTimestamp()
    {
        var (players, player) = await CreatePlayerAsync();
        var store = new FakeFriendNiceStore
        {
            History = new FriendNiceHistorySnapshot(
                101,
                4,
                5,
                [new FriendNiceHistoryEntry(
                    new FriendPublicUser(3, "Sender", "hidden", 6, 100101, true, null, 7, 8, 1, 2, 9),
                    new DateTimeOffset(2026, 9, 5, 1, 2, 3, TimeSpan.Zero))])
        };
        var flow = new FriendNiceFlowService(players, store, TimeProvider.System);

        var response = await flow.HistoryAsync(CreateRequest(player, new JsonObject()), CancellationToken.None);

        Assert.Equal(3, response.Body.Count);
        Assert.Equal("101", response.Body["nice_num"]!.GetValue<string>());
        var info = response.Body["user_friend_info"]!.AsObject();
        Assert.Equal(2, info.Count);
        Assert.Equal("4", info["friend_num"]!.GetValue<string>());
        Assert.Equal("5", info["friend_request_num"]!.GetValue<string>());
        var row = Assert.IsType<JsonObject>(Assert.Single(response.Body["user_nice_history_list"]!.AsArray()));
        Assert.Equal(
            ["sent_user_id", "received_date", "user_name", "user_rank", "favorite_unit_id", "is_view_promotion",
                "friend_status", "friend_num", "friend_requested_num", "profile_settings", "friend_request_settings", "is_deleted"],
            row.Select(pair => pair.Key));
        Assert.All(row, pair => Assert.IsType<string>(pair.Value!.GetValue<string>()));
        Assert.Equal("2026-09-05 01:02:03", row["received_date"]!.GetValue<string>());
        Assert.False(row.ContainsKey("friend_code"));
        Assert.False(row.ContainsKey("last_login_time"));
    }

    private static async Task<(InMemoryPlayerStore Players, PlayerRecord Player)> CreatePlayerAsync()
    {
        var players = new InMemoryPlayerStore();
        var pending = await players.GetOrCreatePendingAsync($"friend-nice-flow-{Guid.NewGuid():N}", CancellationToken.None);
        await players.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        return (players, await players.LoginAsync(pending.UserId, CancellationToken.None));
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

    private sealed class FakeFriendNiceStore : IFriendNiceStore
    {
        private readonly Dictionary<string, (string Fingerprint, string Response)> operations = [];

        public FriendNiceCommand? LastCommand { get; private set; }

        public int ReplayCount { get; private set; }

        public FriendSocialStatus? ForcedStatus { get; set; }

        public FriendNiceHistorySnapshot? History { get; set; } =
            new(0, 0, 0, []);

        public Task<IReadOnlyList<long>?> ReadSentNiceAsync(
            FriendSession session,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<long>?>([2, 3]);

        public Task<FriendNiceHistorySnapshot?> ReadNiceHistoryAsync(
            FriendSession session,
            CancellationToken cancellationToken) =>
            Task.FromResult(History);

        public Task<FriendSocialResult> SendNiceAsync(
            FriendNiceCommand command,
            Func<IReadOnlyList<long>, string> responseFactory,
            CancellationToken cancellationToken)
        {
            LastCommand = command;
            if (ForcedStatus is { } status)
            {
                return Task.FromResult(new FriendSocialResult(status));
            }

            if (operations.TryGetValue(command.OperationId, out var existing))
            {
                if (!string.Equals(existing.Fingerprint, command.RequestFingerprint, StringComparison.Ordinal))
                {
                    return Task.FromResult(new FriendSocialResult(FriendSocialStatus.Conflict));
                }

                ReplayCount++;
                return Task.FromResult(new FriendSocialResult(FriendSocialStatus.Replayed, existing.Response));
            }

            var response = responseFactory([3, 2]);
            operations.Add(command.OperationId, (command.RequestFingerprint, response));
            return Task.FromResult(new FriendSocialResult(FriendSocialStatus.Completed, response));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
