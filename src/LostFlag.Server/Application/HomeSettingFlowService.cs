using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Recovered server-side commit path for Home background/BGM selections.
/// The compatibility slice accepts only verified items explicitly entitled to
/// the player and keeps background and BGM persistence separate.
/// </summary>
public sealed class HomeSettingFlowService(
    IPlayerStore playerStore,
    ILogger<HomeSettingFlowService> logger)
{
    private static readonly IReadOnlySet<string> RequiredTopLevelKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "user_id",
            "uuid",
            "item_ids"
        };

    public async Task<FlowResponse> SaveAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var current = await RequireStrictSessionPlayerAsync(request, cancellationToken);
        var itemId = ValidateNativeRequestBody(request.Body, current);
        PlayerRecord? player;
        string settingType;
        if (HomeCustomizationOptions.TryClassifyVerifiedItemId(
                itemId,
                out var itemType) &&
            itemType == HomeCustomizationItemType.Background &&
            HomeCustomizationOptions.FilterVerifiedBackgroundItemIds(
                current.HomeBackgroundEntitlementItemIds).Contains(itemId))
        {
            settingType = "background";
            player = await playerStore.SetHomeBackgroundAsync(
                current.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                itemId,
                cancellationToken);
        }
        else if (HomeCustomizationOptions.TryClassifyVerifiedItemId(
                     itemId,
                     out itemType) &&
                 itemType == HomeCustomizationItemType.Bgm &&
                 HomeCustomizationOptions.HasBgmSelection(itemId, current.HomeBgmEntitlementItemIds) &&
                 (!MusicPackCatalog.Contains(itemId) || request.ClientVersion >= MusicPackCatalog.MinimumClientVersion))
        {
            settingType = "bgm";
            player = await playerStore.SetHomeBgmAsync(
                current.UserId,
                request.Header.AccessToken,
                request.Header.SessionId,
                itemId,
                cancellationToken);
        }
        else
        {
            throw new ProtocolException(
                "home_setting_item_not_entitled",
                $"Home setting item {itemId} is not entitled to this player.");
        }

        player = player ?? throw new ProtocolException(
            "unauthorized",
            "A valid login session is required.");

        logger.LogInformation(
            "Saved home setting user={UserId} type={SettingType} item={ItemId}",
            player.UserId,
            settingType,
            itemId);

        return new FlowResponse(
            new JsonObject
            {
                ["user_home_setting"] = PlayerProtocolProjection.BuildUserHomeSetting(player)
            },
            player);
    }

    private async Task<PlayerRecord> RequireStrictSessionPlayerAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException("unauthorized", "A valid login session is required.");
        }

        return await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken)
            ?? throw new ProtocolException("unauthorized", "A valid login session is required.");
    }

    private static int ValidateNativeRequestBody(
        JsonObject body,
        PlayerRecord authorizedPlayer)
    {
        RequireExactKeys(body, RequiredTopLevelKeys, "invalid_home_setting_body");

        var bodyUserId = RequireLong(body, "user_id", "invalid_home_setting_body");
        var bodyUuid = RequireString(body, "uuid", "invalid_home_setting_body");
        if (bodyUserId != authorizedPlayer.UserId ||
            !string.Equals(bodyUuid, authorizedPlayer.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "invalid_home_setting_identity",
                "Home setting body identity must match the authorized player.");
        }

        return RequireSingleItemId(body);
    }

    private static int RequireSingleItemId(JsonObject body)
    {
        if (body["item_ids"] is not JsonArray itemIds || itemIds.Count != 1)
        {
            throw InvalidItemIds();
        }

        if (itemIds[0] is not JsonValue itemValue ||
            !itemValue.TryGetValue<int>(out var itemId) ||
            itemId <= 0)
        {
            throw InvalidItemIds();
        }

        return itemId;
    }

    private static void RequireExactKeys(
        JsonObject body,
        IReadOnlySet<string> requiredKeys,
        string code)
    {
        if (body.Count != requiredKeys.Count ||
            body.Any(property => !requiredKeys.Contains(property.Key)))
        {
            throw new ProtocolException(
                code,
                "The home setting request has an unsupported shape.");
        }
    }

    private static long RequireLong(JsonObject body, string propertyName, string code)
    {
        if (body[propertyName] is JsonValue scalar &&
            scalar.TryGetValue<long>(out var integer))
        {
            return integer;
        }

        throw new ProtocolException(
            code,
            $"The home setting request requires integer '{propertyName}'.");
    }

    private static string RequireString(JsonObject body, string propertyName, string code)
    {
        if (body[propertyName] is JsonValue scalar &&
            scalar.TryGetValue<string>(out var text) &&
            !string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        throw new ProtocolException(
            code,
            $"The home setting request requires string '{propertyName}'.");
    }

    private static ProtocolException InvalidItemIds() =>
        new(
            "invalid_home_setting_item_ids",
            "The request body must contain exactly one positive integer in 'item_ids'.");
}
