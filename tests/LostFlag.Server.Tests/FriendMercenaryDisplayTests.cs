using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendMercenaryDisplayTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(11001, 0)]
    [InlineData(0, 11002)]
    [InlineData(11001, 11002)]
    public void DisplayOmitsEmptyMirrorsWithoutMovingSlotsOrChangingGuestSnapshot(int first, int second)
    {
        var info = new JsonObject
        {
            ["unit_id"] = "201", ["level"] = "40", ["total_power"] = "5493",
            ["equipments"] = new JsonArray(Mirror(1, first), Mirror(2, second))
        };
        var supports = new JsonArray(new JsonObject
        {
            ["mercenary_id"] = "3", ["auth_id"] = "12345",
            ["mercenary_info"] = info, ["original_mercenary_info"] = info.DeepClone()
        });
        var before = supports.ToJsonString();

        var display = FriendFlowService.BuildDisplayMercenaries(supports);

        Assert.Equal(before, supports.ToJsonString());
        var row = Assert.Single(display)!;
        Assert.Equal("3", row["mercenary_id"]!.GetValue<string>());
        Assert.Equal("12345", row["auth_id"]!.GetValue<string>());
        foreach (var key in new[] { "mercenary_info", "original_mercenary_info" })
        {
            var projected = row[key]!;
            var mirrors = projected["equipments"]!.AsArray();
            var expected = info["equipments"]!.AsArray()
                .Where(mirror => mirror!["equipment_id"]!.GetValue<string>() != "0").ToArray();
            Assert.Equal(expected.Select(mirror => mirror!.ToJsonString()), mirrors.Select(mirror => mirror!.ToJsonString()));
            Assert.Equal("5493", projected["total_power"]!.GetValue<string>());
            Assert.Equal("40", projected["level"]!.GetValue<string>());
        }
        Assert.True(JsonNode.DeepEquals(row["mercenary_info"], row["original_mercenary_info"]));
        Assert.NotSame(row["mercenary_info"], row["original_mercenary_info"]);
    }

    [Fact]
    public void DisplayKeepsNoSupportEmpty() =>
        Assert.Empty(FriendFlowService.BuildDisplayMercenaries(new JsonArray()));

    [Theory]
    [InlineData("list")]
    [InlineData("search")]
    [InlineData("recommended")]
    [InlineData("configure")]
    public async Task FriendResponsesUseDisplayCopyWhileDirectoryRetainsGuestPositions(string route)
    {
        var players = new InMemoryPlayerStore();
        var pending = await players.GetOrCreatePendingAsync($"friend-display-{Guid.NewGuid():N}", CancellationToken.None);
        var created = await players.MarkCreatedAsync(pending.UserId, pending.AccessToken, CancellationToken.None);
        var actor = await players.LoginAsync(created!.UserId, CancellationToken.None);
        var user = new FriendPublicUser(2, "Friend", "L2", 40, 101, false, DateTimeOffset.UnixEpoch, 1, 0, 0, 0, 2);
        var unit = new PlayerUnitRecord(101, DateTimeOffset.UnixEpoch, 50, 0, 2, 4, 2, false, 0, 0);
        var snapshot = new MercenaryDirectorySnapshot(true, [new(user, [new(2, 1, 123, unit, [], [])])]);
        var root = ContentRoot();
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(root);
        var directory = new MercenaryDirectoryFlowService(players, new DirectoryStore(snapshot),
            new NativeUnitParameterCalculator(units, UnitRankUpCatalog.LoadFromContentRoot(root, units),
                UnitPromotionCatalog.LoadFromContentRoot(root, units)),
            UnitSkillLevelUpCatalog.LoadFromContentRoot(root, units));
        var flow = new FriendFlowService(players, new SocialStore(user), TimeProvider.System, new Services(directory));
        var body = route switch
        {
            "search" => new JsonObject { ["friend_code"] = "L2" },
            "configure" => new JsonObject { ["profile_settings"] = 0, ["friend_request_settings"] = 0 },
            _ => new JsonObject()
        };
        var request = new ProtocolRequest(new ProtocolHeader { AccessToken = actor.AccessToken, SessionId = actor.SessionId },
            body, true, actor.CryptoKey, actor);
        var response = route switch
        {
            "list" => await flow.ListAsync(request, CancellationToken.None),
            "search" => await flow.SearchAsync(request, CancellationToken.None),
            "recommended" => await flow.RecommendedAsync(request, CancellationToken.None),
            _ => await flow.ConfigureAsync(request, CancellationToken.None)
        };
        var target = route switch
        {
            "list" => response.Body["friend"]![0]!,
            "search" => response.Body["friend_data"]!,
            "recommended" => response.Body["friend_recommended_list"]![0]!,
            _ => response.Body["user_public_information"]!
        };
        var support = Assert.Single(target["mercenaries"]!.AsArray())!;
        Assert.Empty(support["mercenary_info"]!["equipments"]!.AsArray());
        Assert.Empty(support["original_mercenary_info"]!["equipments"]!.AsArray());
        var raw = await directory.ReadProfilesAsync(new(actor.UserId, actor.AccessToken, actor.SessionId, actor.DeviceUuid),
            [2], CancellationToken.None);
        Assert.Equal(2, raw[2][0]!["mercenary_info"]!["equipments"]!.AsArray().Count);
        var guest = await directory.ListAsync(request with { Body = new JsonObject() }, CancellationToken.None);
        Assert.Equal(2, guest.Body["friend_datas"]![0]!["mercenaries"]![0]!["mercenary_info"]!["equipments"]!.AsArray().Count);
    }

    private static string ContentRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../src/LostFlag.Server"));

    private sealed class Services(MercenaryDirectoryFlowService directory) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(MercenaryDirectoryFlowService) ? directory : null;
    }

    private sealed class DirectoryStore(MercenaryDirectorySnapshot snapshot) : IMercenaryDirectoryStore
    {
        public Task<MercenaryDirectorySnapshot> ReadAsync(FriendSession session, CancellationToken token) => Task.FromResult(snapshot);
        public Task<MercenaryDirectorySnapshot> ReadOwnersAsync(FriendSession session, IReadOnlyList<long> owners, CancellationToken token) => Task.FromResult(snapshot);
    }

    private sealed class SocialStore(FriendPublicUser user) : IFriendSocialStore
    {
        public Task<FriendPublicUser?> ReadSelfAsync(FriendSession session, CancellationToken token) => Task.FromResult<FriendPublicUser?>(user);
        public Task<FriendListSnapshot?> ReadListAsync(FriendSession session, CancellationToken token) => Task.FromResult<FriendListSnapshot?>(new([user], [], [], []));
        public Task<FriendDirectoryResult> FindAsync(FriendSession session, string? code, CancellationToken token) => Task.FromResult(new FriendDirectoryResult(true, [user]));
        public Task<FriendSocialResult> MutateAsync(FriendMutationCommand command, Func<FriendListSnapshot, string> factory, CancellationToken token) => Task.FromResult(new FriendSocialResult(FriendSocialStatus.Completed, factory(new([user], [], [], []))));
        public Task<FriendSocialResult> ConfigureAsync(FriendSettingsCommand command, Func<FriendPublicUser, string> factory, CancellationToken token) => Task.FromResult(new FriendSocialResult(FriendSocialStatus.Completed, factory(user)));
        public Task<bool> CanReadProfileAsync(FriendSession session, long target, CancellationToken token) => Task.FromResult(true);
    }

    private static JsonObject Mirror(int slot, int id) => new()
    {
        ["slot"] = slot.ToString(), ["equipment_id"] = id.ToString(),
        ["level"] = id == 0 ? "0" : "20", ["extended_count"] = "0",
        ["additional_parameters"] = new JsonObject { ["max_hp"] = "0", ["attack"] = "0" },
        ["skills"] = new JsonArray()
    };
}
