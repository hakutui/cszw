using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FeatureStartDateGameSettingsProjectionTests
{
    // Every game_settings id published by the other server projections; the feature-gate block must not collide with any of them.
    private static readonly HashSet<int> ExistingServerIds = new(new[] { 1, 2, 1001, 1002, 3001, 3100, 3101, 3102, 5001, 5002, 7001, 7002, 7003, 7004, 7005, 9001, 9002, 9003, 9004, 9005, 9431, 9432, 9441 }
        .Concat(Enumerable.Range(4001, 99)).Concat(Enumerable.Range(9101, 4)).Concat(Enumerable.Range(9201, 6))
        .Concat(Enumerable.Range(9301, 12)).Concat(Enumerable.Range(9401, 17)).Concat(Enumerable.Range(9421, 4))
        .Concat(Enumerable.Range(9501, 11)).Concat(Enumerable.Range(9601, 11)).Concat(Enumerable.Range(9701, 3)));

    [Fact]
    public void PublishesDustCharacterVoiceAndExpeditionLetterGates()
    {
        var settings = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings();
        Assert.Equal(3, settings.Count);
        var row = settings[0]!;
        Assert.Equal("9801", row!["id"]!.GetValue<string>());
        Assert.Equal("dust_start_date", row["key_category"]!.GetValue<string>());
        Assert.Equal("0", row["key_id"]!.GetValue<string>());
        Assert.Equal("1", row["value"]!.GetValue<string>());
        var voice = settings[1]!;
        Assert.Equal("9808", voice["id"]!.GetValue<string>());
        Assert.Equal("voice_player_start_date", voice["key_category"]!.GetValue<string>());
        Assert.Equal("0", voice["key_id"]!.GetValue<string>());
        Assert.Equal("1", voice["value"]!.GetValue<string>());
        var letter = settings[2]!;
        Assert.Equal("9809", letter["id"]!.GetValue<string>());
        Assert.Equal("reijou_start_date", letter["key_category"]!.GetValue<string>());
        Assert.Equal("0", letter["key_id"]!.GetValue<string>());
        Assert.Equal("1", letter["value"]!.GetValue<string>());
    }

    [Fact]
    public void GateValueIsNonZeroBecauseZeroReadsBackAsUnpublished()
    {
        // TimeConversionHelper.IsBegan short-circuits to false on GameSettings.Get() == 0, which is
        // also what an absent key returns. A gate published as "0" is therefore indistinguishable
        // from one that was never published, and would leave the sell window crashing.
        Assert.NotEqual(0, FeatureStartDateGameSettingsProjectionPolicy.AlwaysOpenUnixSeconds);
        Assert.InRange(FeatureStartDateGameSettingsProjectionPolicy.AlwaysOpenUnixSeconds, 1, int.MaxValue);
        foreach (var setting in FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings())
        {
            var value = int.Parse(setting!["value"]!.GetValue<string>(), NumberStyles.None, CultureInfo.InvariantCulture);
            Assert.True(value > 0, "a *_start_date gate published as 0 is read back as closed");
        }
    }

    [Fact]
    public void GateOpensAheadOfEveryEraTheCompatibilityClockCanReach()
    {
        // The client compares FromUnixTimeSeconds(value).AddHours(9) against the server's Japan
        // time. The compatibility clock tracks the midpoint of the active event window and moves as
        // events rotate, so the gate has to sit below the earliest era it can land on rather than
        // being pinned to any particular one.
        var opensAt = DateTimeOffset.FromUnixTimeSeconds(
            FeatureStartDateGameSettingsProjectionPolicy.AlwaysOpenUnixSeconds).UtcDateTime.AddHours(9);
        Assert.True(opensAt < new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void RowsAreWellFormedStringsAndClaimAFreeIdBlock()
    {
        var settings = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings();
        foreach (var setting in settings)
        {
            foreach (var field in new[] { "id", "key_category", "key_id", "value" })
                Assert.True(setting![field] is JsonValue node && node.TryGetValue<string>(out _));
            var id = int.Parse(setting!["id"]!.GetValue<string>(), CultureInfo.InvariantCulture);
            Assert.InRange(id, 9801, 9899);
            Assert.DoesNotContain(id, ExistingServerIds);
            Assert.EndsWith("_start_date", setting["key_category"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        var ids = settings.Select(x => x!["id"]!.GetValue<string>()).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.Equal(settings.Count, settings.Select(x => x!["key_category"]!.GetValue<string>()).Distinct().Count());
    }

    [Fact]
    public void UnconfiguredGatesStayUnpublishedSoTheirEntryPointsStayHidden()
    {
        // Ruin and rescue have server flows, but their home buttons remain hidden until
        // the explicit publication window is configured. The other gates are separate.
        var published = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings()
            .Select(x => x!["key_category"]!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        foreach (var backlogGate in new[]
                 {
                     "ruin_start_date", "treasure_start_date", "rescue_start_date",
                     "rescue_category_start_date", "new_year_event_start_date",
                     "coin_notification_start_date", "gacha_reduction_point_start_date", "home_episodes_start_date",
                     "raid_four_digit_start_date", "synonym_start_date", "synonym_slot_reroll_start_date"
                 })
        {
            Assert.DoesNotContain(backlogGate, published);
        }
    }

    [Fact]
    public void PublishesOnlyEnabledHomeButtonsDuringTheRealOneMonthWindow()
    {
        var start = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero);
        var options = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = start, EndsAtUtc = start.AddMonths(1),
            EnableRuin = true, EnableRescue = true
        };
        Assert.True(options.HasOneMonthWindow());

        var before = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, start.AddSeconds(-1), true);
        var active = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, start, true);
        var after = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, start.AddMonths(1), true);
        Assert.Equal(3, before.Count);
        Assert.Equal(3, after.Count);
        Assert.All(new[] { before, after }, settings => Assert.Contains(settings,
            row => row!["key_category"]!.GetValue<string>() == "voice_player_start_date"));
        Assert.All(new[] { before, after }, settings => Assert.Contains(settings,
            row => row!["key_category"]!.GetValue<string>() == "reijou_start_date"));
        Assert.Equal(new[] { "dust_start_date", "voice_player_start_date", "reijou_start_date", "ruin_start_date", "treasure_start_date", "synonym_start_date",
            "synonym_slot_reroll_start_date", "rescue_start_date", "rescue_category_start_date" },
            active.Select(row => row!["key_category"]!.GetValue<string>()));
        Assert.All(active, row => Assert.NotEqual("0", row!["value"]!.GetValue<string>()));
        Assert.DoesNotContain(FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, start, false),
            row => row!["key_category"]!.GetValue<string>() is "ruin_start_date" or "treasure_start_date" or
                "synonym_start_date" or "synonym_slot_reroll_start_date");
        Assert.False(options.AllowsRequest(GameplayMode.Raid, start));
        Assert.False(options.AllowsRequest(GameplayMode.Ruin, start.AddMonths(1)));
        Assert.True(options.AllowsRequest(GameplayMode.Ruin, start));
    }

    [Fact]
    public void PublicationRejectsAnUnboundedOrLongerThanOneMonthWindow()
    {
        var start = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero);
        var options = new GameplayPublicationOptions { EnforceWindow = true, StartsAtUtc = start };
        Assert.False(options.HasOneMonthWindow());
        options.EndsAtUtc = start.AddMonths(1).AddSeconds(1);
        Assert.False(options.HasOneMonthWindow());
        options.EndsAtUtc = start.AddMonths(1);
        Assert.True(options.HasOneMonthWindow());
    }

    [Fact]
    public void PermanentRuinKeepsOwnedInventoryGatesAfterTimedWindowExpires()
    {
        var start = new DateTimeOffset(2026, 10, 5, 16, 0, 0, TimeSpan.Zero);
        var options = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = start, EndsAtUtc = start.AddMonths(1),
            EnableRuin = true, EnablePermanentRuin = true, EnableRescue = true
        };
        foreach (var now in new[] { start.AddMonths(1), start.AddMonths(2), start.AddYears(10) })
        {
            Assert.True(options.IsPublished(GameplayMode.Ruin, now));
            Assert.True(options.AllowsRequest(GameplayMode.Ruin, now));
            Assert.False(options.IsPublished(GameplayMode.Rescue, now));
            var settings = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, now, true);
            foreach (var gate in new[] { "ruin_start_date", "treasure_start_date",
                         "synonym_start_date", "synonym_slot_reroll_start_date" })
                Assert.Contains(settings, row => row!["key_category"]!.GetValue<string>() == gate);
            Assert.DoesNotContain(FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, now, false),
                row => row!["key_category"]!.GetValue<string>() == "ruin_start_date");
        }
        options.EnableRuin = false;
        Assert.False(options.IsPublished(GameplayMode.Ruin, start.AddYears(10)));
        options.EnableRuin = true;
        options.EnablePermanentRuin = false;
        Assert.False(options.IsPublished(GameplayMode.Ruin, start.AddMonths(1)));
    }
}

public sealed class FeatureStartDateGameSettingsIntegrationTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PreloadPublishesDustVoiceAndLetterGatesWithoutDisturbingTheOtherProjections(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var preload = await protocol.PostEncryptedAsync(prefix + "/user/preload", session.CryptoKey, new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray().Select(x => x!.AsObject()).ToArray();

        var gate = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "dust_start_date");
        Assert.Equal("9801", gate["id"]!.GetValue<string>());
        Assert.Equal("0", gate["key_id"]!.GetValue<string>());
        Assert.NotEqual("0", gate["value"]!.GetValue<string>());
        var voice = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "voice_player_start_date");
        Assert.Equal("9808", voice["id"]!.GetValue<string>());
        Assert.Equal("0", voice["key_id"]!.GetValue<string>());
        var opensAt = DateTimeOffset.FromUnixTimeSeconds(int.Parse(voice["value"]!.GetValue<string>(), CultureInfo.InvariantCulture))
            .UtcDateTime.AddHours(9);
        var serverTime = DateTime.ParseExact(preload.Envelope["header"]!["server_time"]!.GetValue<string>(),
            ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
        Assert.True(opensAt <= serverTime, "The native voice entry gate must open under the compatibility clock.");
        var letter = Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "reijou_start_date");
        Assert.Equal("9809", letter["id"]!.GetValue<string>());
        Assert.Equal("0", letter["key_id"]!.GetValue<string>());
        var letterOpensAt = DateTimeOffset.FromUnixTimeSeconds(int.Parse(letter["value"]!.GetValue<string>(), CultureInfo.InvariantCulture))
            .UtcDateTime.AddHours(9);
        Assert.True(letterOpensAt <= serverTime, "The native expedition letter balance and price icons must be visible under the compatibility clock.");
        Assert.NotEqual("0", letter["value"]!.GetValue<string>());

        var voiceResponse = await protocol.PostEncryptedAsync(prefix + "/unit/voice_list", session.CryptoKey,
            new JsonObject { ["character_id"] = 101 }, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, voiceResponse.StatusCode);
        Assert.Equal(new[] { "101001", "101002", "101003" },
            protocol.DecryptResponseBody(voiceResponse, session.CryptoKey)["unlocked_unit_message_ids"]!.AsArray()
                .Select(value => value!.GetValue<string>()));

        // The array is keyed by id on the device, so a duplicate id silently drops a setting.
        var ids = settings.Select(x => x["id"]!.GetValue<string>()).ToArray();
        Assert.Equal(ids.Length, ids.Distinct().Count());

        // Neighbouring projections must still be intact.
        Assert.Single(settings, x => x["id"]!.GetValue<string>() == "9001");
        Assert.Single(settings, x => x["id"]!.GetValue<string>() == "9101");
        Assert.Single(settings, x => x["key_category"]!.GetValue<string>() == "max_num_dust");
        Assert.DoesNotContain(settings, x => x["key_category"]!.GetValue<string>() == "ruin_start_date");
    }

    [Fact]
    public async Task PreloadIsTheOnlyCarrierOfTheGate()
    {
        // login does not carry game_settings — preload is the sole carrier, so the client's
        // GameSettings table stays empty and every *_start_date gate reads back as closed if
        // preload fails. Worth pinning: a future change that moved the gate onto login alone would
        // leave the sell window crashing again with the server looking correct.
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var uuid = $"feature-gate-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync("/api0000/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();
        await protocol.PostEncryptedAsync("/api0000/user/create", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        var login = await protocol.PostEncryptedAsync("/api0000/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        Assert.Null(loginBody["game_settings"]);

        var sessionId = loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>();
        var preload = await protocol.PostEncryptedAsync("/api0000/user/preload", cryptoKey, new JsonObject(), userId, login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(), sessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var gate = Assert.Single(
            protocol.DecryptResponseBody(preload, cryptoKey)["game_settings"]!.AsArray().Select(x => x!.AsObject()),
            x => x["key_category"]!.GetValue<string>() == "dust_start_date");
        Assert.Equal("1", gate["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task PublishedRescueGateReachesPreloadAndNewActionsCloseAfterTheWindow()
    {
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:EnableRescue", "true");
        });
        using var client = configured.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var preload = await protocol.PostEncryptedAsync("/api0000/user/preload", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!.AsArray();
        Assert.Single(settings, row => row!["key_category"]!.GetValue<string>() == "rescue_start_date");
        Assert.Single(settings, row => row!["key_category"]!.GetValue<string>() == "rescue_category_start_date");
        Assert.DoesNotContain(settings, row => row!["key_category"]!.GetValue<string>() == "ruin_start_date");

        using var unpublished = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:EnableRescue", "false");
        });
        using var closedClient = unpublished.CreateClient();
        var closedProtocol = new ProtocolTestClient(closedClient);
        var closedSession = await EstablishSessionAsync(closedProtocol, "/api0000");
        var post = await closedProtocol.PostEncryptedAsync("/api0000/rescue/post_request", closedSession.CryptoKey,
            new JsonObject(), closedSession.UserId, closedSession.AccessToken, closedSession.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, post.StatusCode);
        Assert.Equal("gameplay_not_published", post.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PublishedRuinScreensKeepCurrentJapanTimeForTheNativeMasterPeriodFilter(string prefix)
    {
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        using var configured = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:EnableRuin", "true");
            builder.UseSetting("Ruin:EnableExploration", "true");
        });
        using var client = configured.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        foreach (var route in new[] { "/ruin/top", "/artifact/module_list", "/artifact/module_activate", "/artifact/module_upgrade", "/treasure/open" })
        {
            var response = await protocol.PostEncryptedAsync(prefix + route, session.CryptoKey,
                new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
            // Invalid mutation bodies must also keep the screen clock: native errors
            // update SystemData before showing the dialog, then leave the player here.
            Assert.Equal(route is "/ruin/top" or "/artifact/module_list"
                ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
            var japanNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9));
            var headerTime = DateTime.ParseExact(response.Envelope["header"]!["server_time"]!.GetValue<string>(),
                ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
            Assert.InRange(Math.Abs((headerTime - japanNow.DateTime).TotalSeconds), 0, 60);
        }
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(ProtocolTestClient protocol, string prefix)
    {
        var uuid = $"feature-gate-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync($"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();
        var create = await protocol.PostEncryptedAsync($"{prefix}/user/create", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var login = await protocol.PostEncryptedAsync($"{prefix}/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(userId, cryptoKey, login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(), loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(), uuid);
    }

    private sealed record SessionCredentials(string UserId, string CryptoKey, string AccessToken, string SessionId, string DeviceUuid);
}
