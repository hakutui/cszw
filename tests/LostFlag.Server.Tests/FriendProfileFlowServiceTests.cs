using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendProfileFlowServiceTests
{
    [Theory]
    [InlineData(203, 10)]
    [InlineData(202, 3)]
    [InlineData(0, 3)]
    public async Task OtherProfileUsesViewingRequestsVersion(int version, int count)
    {
        var store = new InMemoryPlayerStore();
        var actor = await CreateSessionPlayerAsync(store, "actor");
        var target = await CreateSessionPlayerAsync(store, "target");
        var profile = ProfileTenLayerTests.CreateProfile();
        Assert.NotNull(await store.SetProfileSettingAsync(target.UserId, target.AccessToken,
            target.SessionId, profile, CancellationToken.None, 203));
        var context = new DefaultHttpContext();
        context.Request.Headers["X-LostFlag-Version-Code"] = version.ToString();
        var flow = new ProfileFlowService(store, Options.Create(new LostFlagOptions()),
            new FriendSocialServiceProvider(new FakeFriendSocialStore(true)),
            new HttpContextAccessor { HttpContext = context });

        var response = await flow.GetAsync(CreateRequest(actor, target.UserId.ToString()), CancellationToken.None);

        var characters = response.Body["profile"]!["character_info"]!.AsArray();
        Assert.Equal(count, characters.Count);
        Assert.Equal(Enumerable.Range(0, count).Select(i => i.ToString()),
            characters.Select(character => character!["layer_type"]!.GetValue<string>()));
        Assert.Equal(actor.UserId, response.Player!.UserId);
        Assert.Equal(10, (await store.GetByUserIdAsync(target.UserId, CancellationToken.None))!
            .ProfileSetting!.Characters.Count);
    }

    [Fact]
    public async Task AllowedTargetUsesTargetProfileButKeepsActorResponseIdentity()
    {
        var store = new InMemoryPlayerStore();
        var actor = await CreateSessionPlayerAsync(store, "actor");
        var target = await CreateSessionPlayerAsync(store, "target");
        target = (await store.SetUserNameAsync(
            target.UserId,
            target.AccessToken,
            target.SessionId,
            "Target Player",
            CancellationToken.None))!;
        var socialStore = new FakeFriendSocialStore(canReadProfile: true);
        var flow = CreateFlow(store, socialStore);

        var response = await flow.GetAsync(
            CreateRequest(actor, target.UserId.ToString(), includeCommonIdentity: true),
            CancellationToken.None);

        Assert.Equal(actor.UserId, response.Player!.UserId);
        Assert.Equal(
            target.UserId.ToString(),
            response.Body["profile_user_status"]!["user_id"]!.GetValue<string>());
        Assert.Equal(
            "Target Player",
            response.Body["profile_user_status"]!["user_name"]!.GetValue<string>());
        Assert.Equal(actor.UserId, socialStore.LastSession!.UserId);
        Assert.Equal(target.UserId, socialStore.LastTargetUserId);
        Assert.Equal($"L{target.UserId:D13}", response.Body["friend_code"]!.GetValue<string>());
    }

    [Fact]
    public async Task DeniedTargetUsesTheExternalUnavailableError()
    {
        var store = new InMemoryPlayerStore();
        var actor = await CreateSessionPlayerAsync(store, "actor");
        var target = await CreateSessionPlayerAsync(store, "target");
        var socialStore = new FakeFriendSocialStore(canReadProfile: false);
        var flow = CreateFlow(store, socialStore);

        var error = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.GetAsync(
                CreateRequest(actor, target.UserId.ToString(), includeUuid: true),
                CancellationToken.None));

        Assert.Equal("profile_unavailable", error.Code);
        Assert.Equal(target.UserId, socialStore.LastTargetUserId);
    }

    [Fact]
    public async Task MissingTargetUsesTheSameExternalUnavailableErrorWithoutPrivacyCheck()
    {
        var store = new InMemoryPlayerStore();
        var actor = await CreateSessionPlayerAsync(store, "actor");
        var socialStore = new FakeFriendSocialStore(canReadProfile: true);
        var flow = CreateFlow(store, socialStore);

        var error = await Assert.ThrowsAsync<ProtocolException>(
            () => flow.GetAsync(
                CreateRequest(actor, int.MaxValue.ToString()),
                CancellationToken.None));

        Assert.Equal("profile_unavailable", error.Code);
        Assert.Null(socialStore.LastTargetUserId);
    }

    private static ProfileFlowService CreateFlow(
        IPlayerStore playerStore,
        IFriendSocialStore friendSocialStore) =>
        new(
            playerStore,
            Options.Create(new LostFlagOptions()),
            new FriendSocialServiceProvider(friendSocialStore));

    private static async Task<PlayerRecord> CreateSessionPlayerAsync(
        InMemoryPlayerStore store,
        string suffix)
    {
        var pending = await store.GetOrCreatePendingAsync(
            $"friend-profile-{suffix}-{Guid.NewGuid():N}",
            CancellationToken.None);
        var created = await store.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            CancellationToken.None);
        return await store.LoginAsync(created!.UserId, CancellationToken.None);
    }

    private static ProtocolRequest CreateRequest(
        PlayerRecord actor,
        string requestedUserId,
        bool includeCommonIdentity = false,
        bool includeUuid = false)
    {
        var body = new JsonObject { ["request_user_id"] = requestedUserId };
        if (includeCommonIdentity)
        {
            body["uuid"] = actor.DeviceUuid;
            body["user_id"] = actor.UserId.ToString();
        }
        else if (includeUuid)
        {
            body["uuid"] = actor.DeviceUuid;
        }

        return new ProtocolRequest(
            new ProtocolHeader
            {
                UserId = actor.UserId.ToString(),
                AccessToken = actor.AccessToken,
                SessionId = actor.SessionId
            },
            body,
            IsEncrypted: true,
            EncryptionKey: actor.CryptoKey,
            Player: actor);
    }

    private sealed class FriendSocialServiceProvider(IFriendSocialStore friendSocialStore) :
        IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            serviceType == typeof(IFriendSocialStore) ? friendSocialStore : null;
    }

    private sealed class FakeFriendSocialStore(bool canReadProfile) : IFriendSocialStore
    {
        public FriendSession? LastSession { get; private set; }
        public long? LastTargetUserId { get; private set; }

        public Task<bool> CanReadProfileAsync(
            FriendSession session,
            long targetUserId,
            CancellationToken cancellationToken)
        {
            LastSession = session;
            LastTargetUserId = targetUserId;
            return Task.FromResult(canReadProfile);
        }

        public Task<FriendPublicUser?> ReadSelfAsync(
            FriendSession session,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<FriendListSnapshot?> ReadListAsync(
            FriendSession session,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<FriendDirectoryResult> FindAsync(
            FriendSession session,
            string? friendCode,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<FriendSocialResult> MutateAsync(
            FriendMutationCommand command,
            Func<FriendListSnapshot, string> responseFactory,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<FriendSocialResult> ConfigureAsync(
            FriendSettingsCommand command,
            Func<FriendPublicUser, string> responseFactory,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
