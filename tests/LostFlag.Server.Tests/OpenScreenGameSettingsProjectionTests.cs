using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class OpenScreenGameSettingsProjectionTests
{
    // Every game_settings id published by the other server projections, including the 9801
    // feature-gate block; the open-screen block must not collide with any of them.
    private static readonly HashSet<int> ExistingServerIds = new(new[] { 1, 2, 1001, 1002, 3001, 3100, 3101, 3102, 5001, 5002, 7001, 7002, 7003, 7004, 9001, 9002, 9003, 9004, 9005, 9431, 9432, 9441, 9801 }
        .Concat(Enumerable.Range(4001, 99)).Concat(Enumerable.Range(9101, 4)).Concat(Enumerable.Range(9201, 6))
        .Concat(Enumerable.Range(9301, 12)).Concat(Enumerable.Range(9401, 17)).Concat(Enumerable.Range(9421, 4))
        .Concat(Enumerable.Range(9501, 11)).Concat(Enumerable.Range(9601, 21)).Concat(Enumerable.Range(9701, 3)));

    [Fact]
    public void PublishesExactlyTheKeysWhoseAbsenceBreaksAnOpenScreen()
    {
        var settings = OpenScreenGameSettingsProjectionPolicy.BuildGameSettings();
        Assert.Equal(
            OpenScreenGameSettingsProjectionPolicy.PublishedKeyCategories,
            settings.Select(x => x!["key_category"]!.GetValue<string>()).ToArray());
        Assert.Equal(3, settings.Count);
    }

    [Fact]
    public void RowsAreWellFormedStringsAndClaimAFreeIdBlock()
    {
        var settings = OpenScreenGameSettingsProjectionPolicy.BuildGameSettings();
        foreach (var setting in settings)
        {
            foreach (var field in new[] { "id", "key_category", "key_id", "value" })
                Assert.True(setting![field] is JsonValue node && node.TryGetValue<string>(out _));
            var id = int.Parse(setting!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture);
            Assert.InRange(id, 9901, 9999);
            Assert.DoesNotContain(id, ExistingServerIds);
            Assert.Equal("0", setting["key_id"]!.GetValue<string>());
        }
        var ids = settings.Select(x => x!["id"]!.GetValue<string>()).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(settings.Count, settings.Select(x => x!["key_category"]!.GetValue<string>()).Distinct().Count());
    }

    [Fact]
    public void AttributeAdditionIsNeutralRatherThanZero()
    {
        // DeckData.AddAttributePower multiplies an advantaged character's power by
        // value / RATE_MAX_VALUE, so 0 collapses their contribution to nothing. Publishing the
        // denominator itself is the neutral 1.00x reading.
        Assert.Equal(
            OpenScreenGameSettingsProjectionPolicy.AttributeAdditionRateDenominator,
            OpenScreenGameSettingsProjectionPolicy.AttributeAdditionValue);
        var rate = (double)OpenScreenGameSettingsProjectionPolicy.AttributeAdditionValue
                   / OpenScreenGameSettingsProjectionPolicy.AttributeAdditionRateDenominator;
        Assert.Equal(1.0d, rate);
        // RATE_MAX_VALUE is 10000 in the shipped binary; a different denominator would silently
        // rescale every advantaged character's displayed power.
        Assert.Equal(10_000, OpenScreenGameSettingsProjectionPolicy.AttributeAdditionRateDenominator);
    }

    [Fact]
    public void NicknameBoundsAcceptANonEmptyNameAndOrderCorrectly()
    {
        var min = OpenScreenGameSettingsProjectionPolicy.MinUserNameTextElements;
        var max = OpenScreenGameSettingsProjectionPolicy.MaxUserNameTextElements;
        // StringLengthCheckInTextElements(text, min, max) accepts only the empty string when both
        // bounds read back as 0, which is what an absent key gives the account-creation screen.
        Assert.True(min >= 1, "a 0 minimum accepts an empty nickname");
        Assert.True(max > min);
        // CheckNewUser.Start sets InputField.characterLimit = max * 2 + 2; a 0 maximum caps the
        // field at 2 characters.
        Assert.Equal(26, max * 2 + 2);
    }

    [Fact]
    public void BacklogKeysStayUnpublishedSoTheirScreensStayAsDesigned()
    {
        // These are the other keys the client reads through GameSettings.Get and the server does
        // not publish. They belong to features that are not implemented, or their value has no
        // first-party backing, so publishing one here would be a regression.
        var published = OpenScreenGameSettingsProjectionPolicy.BuildGameSettings()
            .Select(x => x!["key_category"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        foreach (var backlogKey in new[]
                 {
                     "raid_battle_possible_level", "raid_kaleidoscope_max_cost", "raid_piece_rarity_scale",
                     "limit_skip_num_raid", "ruin_battle_possible_level", "ruins_cardkey_max_use_num",
                     "limit_open_treasure_num", "treasure_check_day", "rescue_request_list_refresh_interval",
                     "limit_skip_num_totalwar", "max_num_totalwar_used_skill_gage",
                     "friends_recommended_update_interval", "stack_time",
                     "max_count_comment", "min_count_comment", "daily_shop_restock_cost",
                     "monthly_billing_cap", "target_age_monthly_billing_cap", "get_skill_rank_level"
                 })
        {
            Assert.DoesNotContain(backlogKey, published);
        }
    }
}

public sealed class OpenScreenGameSettingsIntegrationTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Fact]
    public async Task PreloadPublishesTheOpenScreenKeysWithoutDisturbingTheOtherProjections()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var preload = await protocol.PostEncryptedAsync("/api0000/user/preload", session.CryptoKey, new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray().Select(x => x!.AsObject()).ToArray();

        var power = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "attribute_addition_value");
        Assert.Equal("9901", power["id"]!.GetValue<string>());
        Assert.Equal("10000", power["value"]!.GetValue<string>());
        var min = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "min_count_user_name");
        var max = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_count_user_name");
        Assert.NotEqual("0", min["value"]!.GetValue<string>());
        Assert.NotEqual("0", max["value"]!.GetValue<string>());

        // The array is keyed by id on the device, so a duplicate id silently drops a setting.
        var ids = settings.Select(x => x["id"]!.GetValue<string>()).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        // GameSettings.Get takes (key_category, key_id), so the lookup key is the pair, not the
        // category alone -- lose_use_stamina legitimately ships one row per quest type. A repeated
        // pair means two projections are fighting over the same client setting, so name the
        // offenders rather than compare counts.
        var duplicateKeys = settings
            .Select(x => $"{x["key_category"]!.GetValue<string>()}/{x["key_id"]!.GetValue<string>()}")
            .GroupBy(x => x, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToArray();
        Assert.Equal(Array.Empty<string>(), duplicateKeys);

        // Neighbouring projections must still be intact.
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "dust_start_date");
        Assert.Single(settings, x => x["id"]!.GetValue<string>() == "9001");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_num_dust");
    }

    [Fact]
    public async Task AuthAndPreloadAgreeOnTheNicknameBounds()
    {
        // The bounds ship on two carriers: the user/auth response body, which the client does not
        // consult for them, and game_settings, which it does. They were already correct on auth
        // and absent from game_settings, so pin that they now travel together and match.
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var preload = await protocol.PostEncryptedAsync("/api0000/user/preload", session.CryptoKey, new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray().Select(x => x!.AsObject()).ToArray();

        var uuid = $"open-screen-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync("/api0000/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);

        Assert.Equal(
            authBody["max_count_user_name"]!.GetValue<string>(),
            Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_count_user_name")["value"]!.GetValue<string>());
        Assert.Equal(
            authBody["min_count_user_name"]!.GetValue<string>(),
            Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "min_count_user_name")["value"]!.GetValue<string>());
    }

    private static async Task<(string UserId, string AccessToken, string SessionId, string CryptoKey)> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"open-screen-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync($"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();
        var create = await protocol.PostEncryptedAsync($"{prefix}/user/create", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var login = await protocol.PostEncryptedAsync($"{prefix}/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return (
            userId,
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            cryptoKey);
    }
}
