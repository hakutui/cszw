using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class ProfileSettingProtocolProjection
{
    public static JsonNode? Build(PlayerRecord? player, int viewerVersion = 0)
    {
        if (player is null ||
            player.ProfileSetting is not { HasValidShape: true } profile ||
            !ProfileCharacterItemCatalog.HasEntitledSelections(
                profile, player.ProfileCharacterItemEntitlementItemIds))
        {
            return null;
        }

        // Persisted pre-repair records may contain stale IDs. The native
        // profile scene must receive only a resource-closed item the player
        // currently owns, never merely an ID known by the global catalog.
        var backgroundId = HomeCustomizationOptions.ResolveClientBackgroundSelectionItemId(
            profile.BackgroundId,
            player.HomeBackgroundEntitlementItemIds);
        var bgmId = HomeCustomizationOptions.ResolveClientBgmSelectionItemId(
            profile.BgmId,
            player.HomeBgmEntitlementItemIds);
        if (backgroundId <= 0 || bgmId <= 0)
        {
            return null;
        }

        var safeProfile = profile with
        {
            BackgroundId = backgroundId,
            BgmId = bgmId
        };

        var characters = new JsonArray();
        // Layer zero stays foremost. Older viewers receive only the foremost
        // three characters, with their limited native enum remapped to 0..2.
        var visible = safeProfile.Characters.OrderBy(character => character.LayerType)
            .Take(ProfileLayerPolicy.LayerLimit(viewerVersion)).ToArray();
        for (var index = 0; index < visible.Length; index++)
        {
            var character = visible[index];
            characters.Add(
                new JsonObject
                {
                    ["layer_type"] = Format(viewerVersion >= ProfileLayerPolicy.TenLayerClientVersion
                        ? character.LayerType : index),
                    ["character_variation_id"] = Format(character.CharacterVariationId),
                    ["unit_id"] = Format(character.UnitId),
                    ["item_id"] = Format(character.ItemId),
                    ["face_id"] = Format(character.FaceId),
                    ["display_type"] = Format(character.DisplayType),
                    // The request has no response-only display pattern. The
                    // base unit slice uses the native default pattern.
                    ["display_type_pattern"] = "0",
                    ["is_darken"] = Format(character.IsDarken),
                    ["fan_type"] = Format(character.FanType),
                    ["scale_percent"] = Format(character.ScalePercent),
                    ["position_x"] = Format(character.PositionX),
                    ["position_y"] = Format(character.PositionY),
                    ["angle"] = Format(character.Angle)
                });
        }

        return new JsonObject
        {
            ["word_speaker"] = safeProfile.WordSpeaker,
            ["word_comment"] = safeProfile.WordComment,
            ["balloon_type"] = Format(safeProfile.BalloonType),
            ["background_id"] = Format(safeProfile.BackgroundId),
            ["bgm_id"] = Format(safeProfile.BgmId),
            ["character_info"] = characters
        };
    }

    public static JsonArray BuildGameSettings(int speakerLimit, int commentLimit) =>
        new(
            BuildSetting(1001, "max_count_profile_speaker", speakerLimit),
            BuildSetting(1002, "max_count_profile_comment", commentLimit));

    private static JsonObject BuildSetting(int id, string category, int value) =>
        new()
        {
            ["id"] = Format(id),
            ["key_category"] = category,
            ["key_id"] = "0",
            ["value"] = Format(value)
        };

    private static string Format(int value) =>
        value.ToString(CultureInfo.InvariantCulture);
}
