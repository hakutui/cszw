using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

/// <summary>
/// Evidence-gated boundary for native profile editing requests. Capture and
/// persistence are mutually exclusive runtime modes.
/// </summary>
public sealed class ProfileCaptureFlowService(
    IPlayerStore playerStore,
    ProfileCaptureArtifactWriter artifactWriter,
    AlphaPlayableUnitCatalog playableUnitCatalog,
    IOptions<ProfileOptions> options,
    IHttpContextAccessor? httpContextAccessor = null)
{
    private static readonly IReadOnlySet<string> ProfileSettingKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "user_id",
            "uuid",
            "word_speaker",
            "word_comment",
            "balloon_type",
            "background_id",
            "bgm_id",
            "character_info"
        };

    private static readonly IReadOnlySet<string> ProfileCharacterKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "layer_type",
            "unit_id",
            "item_id",
            "character_variation_id",
            "face_id",
            "display_type",
            "is_darken",
            "fan_type",
            "scale_percent",
            "position_x",
            "position_y",
            "angle"
        };

    public Task<FlowResponse> CaptureCommentAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken) =>
        options.Value.EnableCommentPersistence
            ? PersistCommentAsync(request, cancellationToken)
            : CaptureAsync("comment", request, cancellationToken);

    public Task<FlowResponse> CaptureProfileSettingAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken) =>
        options.Value.EnableProfileSettingPersistence
            ? PersistProfileSettingAsync(request, cancellationToken)
            : CaptureAsync("profile_setting", request, cancellationToken);

    private async Task<FlowResponse> PersistProfileSettingAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var authorizedPlayer = await ReauthorizeAsync(request, cancellationToken);
        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "profile_setting_requires_encryption",
                "Profile-setting persistence requires an encrypted request body.");
        }

        var clientVersion = ProfileLayerPolicy.ReadViewerVersion(httpContextAccessor);
        if (clientVersion < ProfileLayerPolicy.TenLayerClientVersion &&
            authorizedPlayer.ProfileSetting?.Characters.Count > 3)
        {
            throw new ProtocolException("profile_update_requires_new_client",
                "Update the client before editing a profile with more than three layers.");
        }
        var profile = ValidateProfileSettingBody(request.Body, authorizedPlayer, clientVersion);
        var updated = await playerStore.SetProfileSettingAsync(
            authorizedPlayer.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            profile,
            cancellationToken,
            clientVersion);
        if (updated is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The account session is not valid.");
        }

        return new FlowResponse(
            new JsonObject
            {
                ["profile"] = ProfileSettingProtocolProjection.Build(updated, clientVersion)
            },
            updated);
    }

    private async Task<FlowResponse> PersistCommentAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var authorizedPlayer = await ReauthorizeAsync(request, cancellationToken);
        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "comment_requires_encryption",
                "Comment persistence requires an encrypted request body.");
        }

        var comment = ValidateCommentBody(request.Body);
        var updated = await playerStore.SetUserCommentAsync(
            authorizedPlayer.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            comment,
            cancellationToken);
        if (updated is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The account session is not valid.");
        }

        return new FlowResponse(
            new JsonObject { ["update_comment"] = updated.UserComment },
            updated);
    }

    private async Task<PlayerRecord> ReauthorizeAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required for profile editing.");
        }

        return await playerStore.GetAuthorizedAsync(
                   request.Player.UserId,
                   request.Header.AccessToken,
                   request.Header.SessionId,
                   requireSessionId: true,
                   cancellationToken)
               ?? throw new ProtocolException(
                   "unauthorized",
                   "The profile request session is not valid.");
    }

    private string ValidateCommentBody(JsonObject body)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 1 ||
            body["update_comment"] is not JsonValue value ||
            !value.TryGetValue<string>(out var comment) ||
            comment is null)
        {
            throw new ProtocolException(
                "invalid_comment_body",
                "The comment request must contain only string 'update_comment'.");
        }

        if (comment.Any(char.IsControl))
        {
            throw new ProtocolException(
                "invalid_comment",
                "The comment must not contain control characters.");
        }

        var textElementCount = StringInfo.ParseCombiningCharacters(comment).Length;
        if (textElementCount > options.Value.MaxCommentTextElements)
        {
            throw new ProtocolException(
                "invalid_comment",
                "The comment exceeds the configured native text-element limit.");
        }

        return comment;
    }

    private PlayerProfileSettingRecord ValidateProfileSettingBody(
        JsonObject body,
        PlayerRecord player,
        int clientVersion)
    {
        RequireExactKeys(body, ProfileSettingKeys, "invalid_profile_setting_body");

        var bodyUserId = RequireInt64(body, "user_id", "invalid_profile_setting_body");
        var bodyUuid = RequireString(body, "uuid", "invalid_profile_setting_body");
        if (bodyUserId != player.UserId ||
            !string.Equals(bodyUuid, player.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "profile_identity_mismatch",
                "The profile-setting body identity does not match the current player.");
        }

        var speaker = RequireString(
            body,
            "word_speaker",
            "invalid_profile_setting_body");
        ValidateSingleLineText(
            speaker,
            options.Value.MaxProfileSpeakerTextElements,
            "profile_speaker");

        var comment = RequireString(
            body,
            "word_comment",
            "invalid_profile_setting_body");
        ValidateProfileComment(comment);

        var balloonText = RequireString(
            body,
            "balloon_type",
            "invalid_profile_setting_body");
        if (!int.TryParse(
                balloonText,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var balloonType) ||
            balloonType is < 1 or > 3)
        {
            throw new ProtocolException(
                "invalid_profile_balloon",
                "The profile balloon type is outside the recovered client enum.");
        }

        var backgroundId = RequireInt32(
            body,
            "background_id",
            "invalid_profile_setting_body");
        var bgmId = RequireInt32(body, "bgm_id", "invalid_profile_setting_body");
        if (clientVersion < MusicPackCatalog.MinimumClientVersion &&
            (MusicPackCatalog.Contains(bgmId) || MusicPackCatalog.Contains(player.ProfileSetting?.BgmId ?? 0)))
            throw new ProtocolException("profile_update_requires_new_client", "请更新客户端后编辑此资料。");
        if (!HomeCustomizationOptions.HasEntitledMediaSelections(
                backgroundId,
                bgmId,
                player.HomeBackgroundEntitlementItemIds,
                player.HomeBgmEntitlementItemIds))
        {
            throw new ProtocolException(
                "profile_media_not_entitled",
                "Profile background and BGM identifiers must be entitled media selections.");
        }

        var layerLimit = ProfileLayerPolicy.LayerLimit(clientVersion);
        if (body["character_info"] is not JsonArray characterArray ||
            characterArray.Count < 1 || characterArray.Count > layerLimit)
        {
            throw new ProtocolException(
                "invalid_profile_characters",
                $"The profile must contain between one and {layerLimit} character layers.");
        }

        var layers = new HashSet<int>();
        var characters = new List<PlayerProfileCharacterRecord>(characterArray.Count);
        foreach (var node in characterArray)
        {
            if (node is not JsonObject character)
            {
                throw new ProtocolException(
                    "invalid_profile_characters",
                    "Each profile character must be an object.");
            }

            RequireExactKeys(
                character,
                ProfileCharacterKeys,
                "invalid_profile_characters");
            var layerType = RequireInt32(
                character,
                "layer_type",
                "invalid_profile_characters");
            if (layerType < 0 || layerType >= layerLimit || !layers.Add(layerType))
            {
                throw new ProtocolException(
                    "invalid_profile_layers",
                    "Profile character layers must be unique values supported by this client.");
            }

            var unitId = RequireInt32(
                character,
                "unit_id",
                "invalid_profile_characters");
            var ownedUnit = player.Units.FirstOrDefault(unit => unit.UnitId == unitId);
            var itemId = RequireInt32(
                character,
                "item_id",
                "invalid_profile_characters");
            if (itemId == 0 && (!playableUnitCatalog.TryGetUnit(unitId, out var playableUnit) ||
                playableUnit is null || !ProfileLayerPolicy.IsPlayableArt(playableUnit)))
            {
                throw new ProtocolException(
                    "profile_unit_not_owned",
                    "The selected profile unit is not in the public playable catalog.");
            }

            if (itemId != 0 && !ProfileCharacterItemCatalog.TryGetCharacterVariationId(itemId, out _))
            {
                throw new ProtocolException(
                    "unsupported_profile_character_item",
                    "The profile character item is outside the recovered category-180 slice.");
            }

            if (itemId != 0 && !player.ProfileCharacterItemEntitlementItemIds.Contains(itemId))
            {
                throw new ProtocolException(
                    "profile_character_item_not_owned",
                    "The selected profile character item must be owned in the item inventory.");
            }

            var variationId = RequireNonNegativeInt32(
                character,
                "character_variation_id",
                "invalid_profile_characters");
            var faceId = RequireInt32(
                character,
                "face_id",
                "invalid_profile_characters");
            // The native appearance selector uses -1 when no separate face
            // overlay is selected (including contract/promotion illustrations).
            if (faceId < -1)
                throw new ProtocolException("invalid_profile_characters", "'face_id' must be -1 or non-negative.");
            var displayType = RequireInt32(
                character,
                "display_type",
                "invalid_profile_characters");
            if (displayType is < 0 or > 2 ||
                displayType == 2 && !options.Value.EnableAllProfileAvatarViewing &&
                ownedUnit?.IsViewPromotion != true)
            {
                throw new ProtocolException(
                    "unsupported_profile_display_type",
                    "The selected profile display type is not available for this unit.");
            }

            var isDarken = RequireInt32(
                character,
                "is_darken",
                "invalid_profile_characters");
            var fanType = RequireInt32(
                character,
                "fan_type",
                "invalid_profile_characters");
            if (isDarken is < 0 or > 1 || fanType is < 0 or > 2)
            {
                throw new ProtocolException(
                    "invalid_profile_character_mode",
                    "The profile character mode is outside the recovered client enums.");
            }

            var scalePercent = RequireInt32(
                character,
                "scale_percent",
                "invalid_profile_characters");
            if (scalePercent <= 0)
            {
                throw new ProtocolException(
                    "invalid_profile_scale",
                    "Profile character scale must be positive.");
            }

            var selection = new PlayerProfileCharacterRecord(
                    layerType,
                    unitId,
                    itemId,
                    variationId,
                    faceId,
                    displayType,
                    isDarken,
                    fanType,
                    scalePercent,
                    RequireInt32(
                        character,
                        "position_x",
                        "invalid_profile_characters"),
                    RequireInt32(
                        character,
                        "position_y",
                        "invalid_profile_characters"),
                    RequireInt32(
                        character,
                        "angle",
                        "invalid_profile_characters"));
            // Native saved unit layers use -1 for no separate face overlay in all
            // three display modes. Preserve the deployed save/read contract.
            if (itemId != 0 && !ProfileCharacterItemCatalog.IsSupportedCharacter(selection))
            {
                throw new ProtocolException(
                    "invalid_profile_character_item",
                    "The character layer does not match its recovered unit or item display contract.");
            }

            characters.Add(selection);
        }

        return new PlayerProfileSettingRecord(
            speaker,
            comment,
            balloonType,
            backgroundId,
            bgmId,
            characters.AsReadOnly());
    }

    private void ValidateProfileComment(string comment)
    {
        if (comment.Any(character => char.IsControl(character) && character != '\n'))
        {
            throw new ProtocolException(
                "invalid_profile_comment",
                "The profile comment contains unsupported control characters.");
        }

        var lines = comment.Split('\n');
        if (lines.Length > 3 ||
            StringInfo.ParseCombiningCharacters(comment.Replace("\n", string.Empty)).Length >
            options.Value.MaxProfileCommentTextElements ||
            lines.Any(
                line => StringInfo.ParseCombiningCharacters(line).Length >
                        options.Value.MaxProfileSpeakerTextElements))
        {
            throw new ProtocolException(
                "invalid_profile_comment",
                "The profile comment exceeds the configured three-line compatibility limit.");
        }
    }

    private static void ValidateSingleLineText(string text, int maxElements, string field)
    {
        if (text.Any(char.IsControl) ||
            StringInfo.ParseCombiningCharacters(text).Length > maxElements)
        {
            throw new ProtocolException(
                $"invalid_{field}",
                $"The {field} exceeds its configured single-line compatibility limit.");
        }
    }

    private static void RequireExactKeys(
        JsonObject body,
        IReadOnlySet<string> expected,
        string errorCode)
    {
        if (body.Count != expected.Count ||
            body.Any(property => !expected.Contains(property.Key)))
        {
            throw new ProtocolException(
                errorCode,
                "The request body does not match the recovered client shape.");
        }
    }

    private static string RequireString(
        JsonObject body,
        string propertyName,
        string errorCode)
    {
        if (body[propertyName] is not JsonValue value ||
            !value.TryGetValue<string>(out var result) ||
            result is null)
        {
            throw new ProtocolException(
                errorCode,
                $"'{propertyName}' must be a string.");
        }

        return result;
    }

    private static long RequireInt64(
        JsonObject body,
        string propertyName,
        string errorCode)
    {
        if (body[propertyName] is JsonValue value &&
            value.TryGetValue<long>(out var result))
        {
            return result;
        }

        throw new ProtocolException(errorCode, $"'{propertyName}' must be an integer.");
    }

    private static int RequireInt32(
        JsonObject body,
        string propertyName,
        string errorCode)
    {
        if (body[propertyName] is JsonValue value &&
            value.TryGetValue<int>(out var result))
        {
            return result;
        }

        throw new ProtocolException(errorCode, $"'{propertyName}' must be an integer.");
    }

    private static int RequireNonNegativeInt32(
        JsonObject body,
        string propertyName,
        string errorCode)
    {
        var value = RequireInt32(body, propertyName, errorCode);
        if (value < 0)
        {
            throw new ProtocolException(
                errorCode,
                $"'{propertyName}' must be non-negative.");
        }

        return value;
    }

    private async Task<FlowResponse> CaptureAsync(
        string operation,
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // ProtocolCodec can be relaxed for diagnostics. Profile editing is a
        // login-after boundary, so re-check the exact current token and
        // session before accepting any diagnostic evidence.
        var authorizedPlayer = await ReauthorizeAsync(request, cancellationToken);

        if (!options.Value.EnableDecryptedRequestCapture)
        {
            throw new ProtocolException(
                "profile_capture_disabled",
                "Profile request capture is disabled for this runtime.");
        }

        if (!request.IsEncrypted)
        {
            throw new ProtocolException(
                "profile_capture_requires_encryption",
                "Profile request capture requires an encrypted request body.");
        }

        await artifactWriter.WriteAsync(
            operation,
            request.RequestPath,
            request.Body,
            authorizedPlayer.UserId,
            cancellationToken);

        if (operation == "profile_setting" &&
            options.Value.ContinueAfterProfileSettingCapture)
        {
            // This is deliberately an empty success body. The isolated run is
            // only advancing the native client to the next real request; it
            // does not claim to have recovered ProfileSettingResponseData and
            // it never mutates profile-setting state.
            return new FlowResponse(new JsonObject(), authorizedPlayer);
        }

        throw new ProtocolException(
            "profile_capture_pending",
            "The local service captured this profile request, but profile editing is not enabled yet.");
    }
}
