using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProfileTenLayerTests
{
    [Fact]
    public void ProjectionSortsForemostLayersAndPreservesTenLayerState()
    {
        var profile = CreateProfile() with
        {
            Characters = new[] { 9, 7, 4, 1 }.Select(layer => Character(layer)).ToArray()
        };
        var player = Player(profile);
        Assert.Equal(new[] { "1", "4", "7", "9" },
            Layers(ProfileSettingProtocolProjection.Build(player, 203)!));
        foreach (var version in new[] { 0, 201, 202 })
        {
            var old = ProfileSettingProtocolProjection.Build(player, version)!;
            Assert.Equal(new[] { "0", "1", "2" }, Layers(old));
            Assert.Equal(new[] { "1", "4", "7" }, old["character_info"]!.AsArray()
                .Select(character => character!["position_x"]!.GetValue<string>()));
        }
        Assert.Equal(new[] { 9, 7, 4, 1 }, player.ProfileSetting!.Characters.Select(x => x.LayerType));
    }

    [Fact]
    public async Task InMemorySaveProtectsExtendedStateAndRechecksAllBounds()
    {
        var store = new InMemoryPlayerStore();
        var pending = await store.GetOrCreatePendingAsync($"ten-layers-{Guid.NewGuid():N}", CancellationToken.None);
        var session = await store.LoginAsync(pending.UserId, CancellationToken.None);
        var originalUnits = session.Units.ToArray();
        var profile = CreateProfile();
        Assert.Null(await Save(profile, 202));
        var saved = await Save(profile, 203);
        Assert.NotNull(saved);
        Assert.Equal(10, saved!.ProfileSetting!.Characters.Count);
        Assert.Equal(originalUnits, saved.Units);
        foreach (var invalid in new[]
                 {
                     profile with { Characters = profile.Characters.Append(Character(10)).ToArray() },
                     profile with { Characters = [Character(0), Character(0)] },
                     profile with { Characters = [Character(10)] },
                     profile with { Characters = [Character(-1)] },
                     profile with { Characters = [Character(0) with { UnitId = 999999 }] },
                     profile with { Characters = [Character(0) with { UnitId = 6503 }] },
                     profile with { BackgroundId = 123 },
                     profile with { BgmId = 456 }
                 })
            Assert.Null(await Save(invalid, 203));
        var small = profile with { Characters = [Character(0)] };
        foreach (var version in new[] { 0, 201, 202 })
            Assert.Null(await Save(small, version));
        var reloaded = await store.GetByUserIdAsync(session.UserId, CancellationToken.None);
        Assert.Equal(profile.Characters, reloaded!.ProfileSetting!.Characters);
        Assert.NotNull(await Save(small, 203));

        Task<PlayerRecord?> Save(PlayerProfileSettingRecord value, int version) =>
            store.SetProfileSettingAsync(session.UserId, session.AccessToken, session.SessionId,
                value, CancellationToken.None, version);
    }

    [Fact]
    public void ProfileArtEligibilityRequiresPlayableFlagAndBaseArt()
    {
        var catalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(AppContext.BaseDirectory);
        Assert.Equal(245, catalog.Units.Count(ProfileLayerPolicy.IsPlayableArt));
        foreach (var unit in catalog.Units)
        {
            Assert.True(ProfileLayerPolicy.IsPlayableArt(unit.UnitId));
            Assert.False(ProfileLayerPolicy.IsPlayableArt(unit with { SourceIsNotPlayable = 1 }));
            Assert.False(ProfileLayerPolicy.IsPlayableArt(unit with { CharacterTextureId = 0 }));
            Assert.False(ProfileLayerPolicy.IsPlayableArt(unit with
            {
                ResourcePaths = unit.ResourcePaths with { CharacterTexture = "" }
            }));
            Assert.False(ProfileLayerPolicy.IsPlayableArt(unit with
            {
                ResourceClosure = unit.ResourceClosure with { CharacterTexturePresent = false }
            }));
        }
        Assert.False(ProfileLayerPolicy.IsPlayableArt(0));
        Assert.False(ProfileLayerPolicy.IsPlayableArt(999999));
        Assert.False(ProfileLayerPolicy.IsPlayableArt(6503));
    }

    internal static PlayerProfileSettingRecord CreateProfile() => new(
        "speaker", "comment", 1,
        HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
        HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
        Enumerable.Range(0, 10).Reverse().Select(layer => Character(layer)).ToArray());

    private static PlayerProfileCharacterRecord Character(int layer) =>
        new(layer, 201, 0, 0, 0, 0, 0, 0, 100, layer, 0, 0);

    private static PlayerRecord Player(PlayerProfileSettingRecord profile) =>
        new(1, "device", "L1", "player", "crypto", "access", "session", true, 1, null, 0, false, [])
        {
            ProfileSetting = profile,
            HomeBackgroundEntitlementItemIds = [profile.BackgroundId],
            HomeBgmEntitlementItemIds = [profile.BgmId]
        };

    private static IEnumerable<string> Layers(JsonNode profile) => profile["character_info"]!
        .AsArray().Select(character => character!["layer_type"]!.GetValue<string>());
}
