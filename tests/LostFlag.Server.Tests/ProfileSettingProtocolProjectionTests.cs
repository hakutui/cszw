using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProfileSettingProtocolProjectionTests
{
    [Theory]
    [MemberData(nameof(InvalidProfiles))]
    public void InvalidPersistedProfileIsProjectedAsNoProfile(
        PlayerProfileSettingRecord profile)
    {
        Assert.False(profile.HasValidShape);
        Assert.Null(ProfileSettingProtocolProjection.Build(CreatePlayer(profile)));
    }

    [Fact]
    public void StaleMediaIdsFallBackToGrantedDefaultsWithoutOverwritingPersistedChoices()
    {
        var profile = new PlayerProfileSettingRecord(
            "speaker",
            "comment",
            2,
            0,
            0,
            [ValidCharacter()]);
        var player = CreatePlayer(profile) with
        {
            HomeBackgroundId = HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeBgmId = HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
            HomeBackgroundEntitlementItemIds =
                [HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId],
            HomeBgmEntitlementItemIds =
                [HomeCustomizationOptions.VerifiedCompatibilityBgmItemId]
        };

        var projected = Assert.IsType<System.Text.Json.Nodes.JsonObject>(
            ProfileSettingProtocolProjection.Build(player));

        Assert.Equal("speaker", projected["word_speaker"]!.GetValue<string>());
        Assert.Equal("comment", projected["word_comment"]!.GetValue<string>());
        Assert.Equal("16000001", projected["background_id"]!.GetValue<string>());
        Assert.Equal("17000003", projected["bgm_id"]!.GetValue<string>());
        Assert.Single(projected["character_info"]!.AsArray());
        Assert.Equal(0, player.ProfileSetting!.BackgroundId);
        Assert.Equal(0, player.ProfileSetting.BgmId);
        Assert.Equal("16000001", player.HomeBackgroundId.ToString());
        Assert.Equal("17000003", player.HomeBgmId.ToString());
    }

    [Fact]
    public void ProfileIsNotProjectedWhenThePlayerHasNoResolvableMediaGrants()
    {
        var profile = new PlayerProfileSettingRecord(
            "speaker",
            "comment",
            2,
            HomeCustomizationOptions.VerifiedCompatibilityBackgroundItemId,
            HomeCustomizationOptions.VerifiedCompatibilityBgmItemId,
            [ValidCharacter()]);

        Assert.Null(ProfileSettingProtocolProjection.Build(CreatePlayer(profile)));
    }

    [Fact]
    public void ProfileProjectionKeepsAnEntitledPublicAlphaAppearanceChoice()
    {
        var profile = new PlayerProfileSettingRecord(
            "speaker",
            "comment",
            2,
            16000117,
            17000120,
            [ValidCharacter()]);
        var player = CreatePlayer(profile) with
        {
            HomeBackgroundEntitlementItemIds =
                HomeCustomizationOptions.PublicAlphaBackgroundItemIds,
            HomeBgmEntitlementItemIds = HomeCustomizationOptions.PublicAlphaBgmItemIds
        };

        var projected = Assert.IsType<System.Text.Json.Nodes.JsonObject>(
            ProfileSettingProtocolProjection.Build(player));

        Assert.Equal("16000117", projected["background_id"]!.GetValue<string>());
        Assert.Equal("17000120", projected["bgm_id"]!.GetValue<string>());
    }

    public static IEnumerable<object[]> InvalidProfiles() =>
        [
            [new PlayerProfileSettingRecord(
                "speaker",
                "comment",
                0,
                0,
                0,
                [ValidCharacter()])],
            [new PlayerProfileSettingRecord(
                "speaker",
                "comment",
                2,
                0,
                0,
                [])],
            [new PlayerProfileSettingRecord(
                "speaker",
                "comment",
                2,
                0,
                0,
                [ValidCharacter() with { UnitId = 0 }])],
            [new PlayerProfileSettingRecord(
                "speaker",
                "comment",
                2,
                0,
                0,
                [ValidCharacter(), ValidCharacter() with { LayerType = 0, UnitId = 202 }])],
            [new PlayerProfileSettingRecord(
                null!,
                "comment",
                2,
                0,
                0,
                [ValidCharacter()])],
            [new PlayerProfileSettingRecord("speaker", "comment", 2, 0, 0,
                [ValidCharacter() with { FaceId = -2 }])],
            [new PlayerProfileSettingRecord("speaker", "comment", 2, 0, 0,
                [ValidCharacter() with { CharacterVariationId = -1 }])]
        ];

    private static PlayerProfileCharacterRecord ValidCharacter() =>
        new(
            LayerType: 0,
            UnitId: 201,
            ItemId: 0,
            CharacterVariationId: 0,
            FaceId: 0,
            DisplayType: 0,
            IsDarken: 0,
            FanType: 0,
            ScalePercent: 100,
            PositionX: 0,
            PositionY: 0,
            Angle: 0);

    private static PlayerRecord CreatePlayer(PlayerProfileSettingRecord? profile) =>
        new(
            UserId: 1,
            DeviceUuid: "device",
            AliasId: "L1",
            UserName: "player",
            CryptoKey: "crypto",
            AccessToken: "access",
            SessionId: "session",
            IsCreated: true,
            TotalLoginCount: 1,
            LastLoginAt: null,
            IntroductionCheckpoint: 0,
            TutorialGachaPlayed: false,
            CheckedFunctionIds: [])
        {
            ProfileSetting = profile
        };
}
