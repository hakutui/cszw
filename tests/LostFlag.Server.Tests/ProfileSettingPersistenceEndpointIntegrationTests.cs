using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProfileSettingPersistenceEndpointIntegrationTests(
    ProfileSettingPersistenceFactory factory) :
    IClassFixture<ProfileSettingPersistenceFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresVersion203TenLayersSurviveRebuildAndProtectOldEdits(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests
            .PostgresNormalShopEndpointScope.CreateAsync();
        Session session;
        JsonNode expected;
        using (var app = CreateUnlockedProfileApp(scope))
        using (var client = app.CreateClient())
        {
            client.DefaultRequestHeaders.Add("X-LostFlag-Version-Code", "203");
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var request = NativeBody(session);
            var template = Character(request).DeepClone().AsObject();
            request["character_info"] = new JsonArray(Enumerable.Range(0, 10).Reverse().Select(index =>
            {
                var layer = template.DeepClone().AsObject();
                layer["layer_type"] = index;
                layer["unit_id"] = 301;
                layer["display_type"] = 1;
                layer["face_id"] = -1;
                return (JsonNode)layer;
            }).ToArray());
            var save = await PostAsync(protocol, prefix, session, request);
            Assert.True(save.StatusCode == HttpStatusCode.OK, save.Envelope.ToJsonString());
            expected = protocol.DecryptResponseBody(save, session.CryptoKey)["profile"]!.DeepClone();
            Assert.Equal(10, expected["character_info"]!.AsArray().Count);
            AssertUnitIsNotOwned(await ReadPreloadAsync(protocol, prefix, session), 301);
        }
        using var rebuilt = CreateUnlockedProfileApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        rebuiltClient.DefaultRequestHeaders.Add("X-LostFlag-Version-Code", "203");
        var replay = new ProtocolTestClient(rebuiltClient);
        var resumed = await LoginAsync(replay, prefix, session);
        Assert.True(JsonNode.DeepEquals(expected, (await ReadProfileAsync(replay, prefix, resumed))["profile"]));
        foreach (var version in new[] { "202", "201", "0" })
        {
            rebuiltClient.DefaultRequestHeaders.Remove("X-LostFlag-Version-Code");
            rebuiltClient.DefaultRequestHeaders.Add("X-LostFlag-Version-Code", version);
            Assert.Equal(3, (await ReadProfileAsync(replay, prefix, resumed))["profile"]!["character_info"]!.AsArray().Count);
            AssertError(await PostAsync(replay, prefix, resumed, NativeBody(resumed)), "profile_update_requires_new_client");
        }
        rebuiltClient.DefaultRequestHeaders.Remove("X-LostFlag-Version-Code");
        rebuiltClient.DefaultRequestHeaders.Add("X-LostFlag-Version-Code", "203");
        Assert.True(JsonNode.DeepEquals(expected, (await ReadProfileAsync(replay, prefix, resumed))["profile"]));
        AssertUnitIsNotOwned(await ReadPreloadAsync(replay, prefix, resumed), 301);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task Version203SavesTenNonownedLayersWhileOldClientsCannotTruncateThem(string prefix)
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-LostFlag-Version-Code", "203");
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>();
        var nonowned = catalog.Units.First(unit => unit.SourceIsNotPlayable == 0 &&
            unit.ResourceClosure.CharacterTexturePresent &&
            !CompatibilityPlayerDefaults.StarterUnitIds.Contains(unit.UnitId));
        var request = NativeBody(session);
        var layers = new JsonArray();
        foreach (var index in Enumerable.Range(0, 10).Reverse())
        {
            var layer = Character(request).DeepClone().AsObject();
            layer["layer_type"] = index;
            layer["unit_id"] = nonowned.UnitId;
            layer["display_type"] = 1;
            layer["face_id"] = -1;
            layers.Add(layer);
        }
        request["character_info"] = layers;
        var saved = await PostAsync(protocol, prefix, session, request);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var profile = protocol.DecryptResponseBody(saved, session.CryptoKey)["profile"]!;
        Assert.Equal(Enumerable.Range(0, 10).Select(i => i.ToString(CultureInfo.InvariantCulture)),
            profile["character_info"]!.AsArray().Select(layer => layer!["layer_type"]!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(profile, (await ReadProfileAsync(protocol, prefix, session))["profile"]));
        var preload = await ReadPreloadAsync(protocol, prefix, session);
        Assert.True(JsonNode.DeepEquals(profile, preload["profile"]));
        AssertUnitIsNotOwned(preload, nonowned.UnitId);

        var eleven = Mutate(request, body => body["character_info"]!.AsArray().Add(
            body["character_info"]![0]!.DeepClone()));
        var invalid = new (JsonObject Body, string Code)[]
        {
            (eleven, "invalid_profile_characters"),
            (Mutate(request, body => Character(body)["layer_type"] = 10), "invalid_profile_layers"),
            (Mutate(request, body => Character(body)["layer_type"] = 8), "invalid_profile_layers"),
            (Mutate(request, body => Character(body)["unit_id"] = 999999), "profile_unit_not_owned"),
            (Mutate(request, body => Character(body)["unit_id"] = 6503), "profile_unit_not_owned"),
            (Mutate(request, body => body["background_id"] = 123), "profile_media_not_entitled"),
            (Mutate(request, body => body["bgm_id"] = 456), "profile_media_not_entitled")
        };
        foreach (var (body, code) in invalid)
            AssertError(await PostAsync(protocol, prefix, session, body), code);

        foreach (var version in new[] { "202", "201", "0" })
        {
            client.DefaultRequestHeaders.Remove("X-LostFlag-Version-Code");
            client.DefaultRequestHeaders.Add("X-LostFlag-Version-Code", version);
            foreach (var oldProfile in new[]
                     { (await ReadProfileAsync(protocol, prefix, session))["profile"]!,
                       (await ReadPreloadAsync(protocol, prefix, session))["profile"]! })
                Assert.Equal(new[] { "0", "1", "2" }, oldProfile["character_info"]!
                    .AsArray().Select(layer => layer!["layer_type"]!.GetValue<string>()));
            AssertError(await PostAsync(protocol, prefix, session, NativeBody(session)),
                "profile_update_requires_new_client");
        }
        client.DefaultRequestHeaders.Remove("X-LostFlag-Version-Code");
        client.DefaultRequestHeaders.Add("X-LostFlag-Version-Code", "203");
        session = await LoginAsync(protocol, prefix, session);
        Assert.True(JsonNode.DeepEquals(profile, (await ReadProfileAsync(protocol, prefix, session))["profile"]));
        var resumed = await ReadPreloadAsync(protocol, prefix, session);
        Assert.True(JsonNode.DeepEquals(profile, resumed["profile"]));
        AssertUnitIsNotOwned(resumed, nonowned.UnitId);
    }

    private static JsonObject NativeLogoBody(Session session, int itemId = 20095104)
    {
        var body = NativeBody(session);
        var character = Character(body);
        character["unit_id"] = 0;
        character["item_id"] = itemId;
        character["character_variation_id"] = itemId - 20000000;
        character["face_id"] = -1;
        character["display_type"] = 0;
        character["fan_type"] = 1;
        return body;
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedSaveUsesNativeProjectionAndSurvivesRelogin(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var request = NativeBody(session);

        var save = await PostAsync(protocol, prefix, session, request);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saveBody = protocol.DecryptResponseBody(save, session.CryptoKey);
        Assert.Equal(["profile", "opened_event_ids"], saveBody.Select(property => property.Key));
        var savedProfile = Assert.IsType<JsonObject>(saveBody["profile"]);
        AssertCanonicalProjection(savedProfile);

        var repeated = await PostAsync(protocol, prefix, session, request);
        Assert.Equal(HttpStatusCode.OK, repeated.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            saveBody,
            protocol.DecryptResponseBody(repeated, session.CryptoKey)));

        var profile = await ReadProfileAsync(protocol, prefix, session);
        var preload = await ReadPreloadAsync(protocol, prefix, session);
        Assert.True(JsonNode.DeepEquals(savedProfile, profile["profile"]));
        Assert.True(JsonNode.DeepEquals(savedProfile, preload["profile"]));
        AssertGameSettings(preload["game_settings"]!.AsArray());

        var relogin = await LoginAsync(protocol, prefix, session);
        Assert.True(JsonNode.DeepEquals(
            savedProfile,
            (await ReadProfileAsync(protocol, prefix, relogin))["profile"]));
        Assert.True(JsonNode.DeepEquals(
            savedProfile,
            (await ReadPreloadAsync(protocol, prefix, relogin))["profile"]));
    }

    [Theory]
    [InlineData("/api", "", "comment")]
    [InlineData("/api0000", "", "comment")]
    [InlineData("/api", "speaker", "")]
    [InlineData("/api0000", "speaker", "")]
    [InlineData("/api", "", "")]
    [InlineData("/api0000", "", "")]
    public async Task EmptyProfileTextSurvivesSaveReadAndRelogin(
        string prefix, string speaker, string comment)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var request = NativeBody(session);
        request["word_speaker"] = speaker;
        request["word_comment"] = comment;
        var save = await PostAsync(protocol, prefix, session, request);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saved = protocol.DecryptResponseBody(save, session.CryptoKey)["profile"]!.AsObject();
        Assert.Equal(speaker, RequiredString(saved, "word_speaker"));
        Assert.Equal(comment, RequiredString(saved, "word_comment"));
        Assert.True(JsonNode.DeepEquals(saved, (await ReadProfileAsync(protocol, prefix, session))["profile"]));
        var resumed = await LoginAsync(protocol, prefix, session);
        Assert.True(JsonNode.DeepEquals(saved, (await ReadProfileAsync(protocol, prefix, resumed))["profile"]));
        Assert.True(JsonNode.DeepEquals(saved, (await ReadPreloadAsync(protocol, prefix, resumed))["profile"]));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresEmptyProfileTextSurvivesApplicationRebuild(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests
            .PostgresNormalShopEndpointScope.CreateAsync();
        Session session;
        JsonObject saved;
        using (var app = CreateUnlockedProfileApp(scope))
        using (var client = app.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var request = NativeBody(session);
            request["word_speaker"] = "";
            request["word_comment"] = "";
            var save = await PostAsync(protocol, prefix, session, request);
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            saved = protocol.DecryptResponseBody(save, session.CryptoKey)["profile"]!.AsObject();
            Assert.Equal("", RequiredString(saved, "word_speaker"));
            Assert.Equal("", RequiredString(saved, "word_comment"));
        }
        using var rebuilt = CreateUnlockedProfileApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = new ProtocolTestClient(rebuiltClient);
        var resumed = await LoginAsync(replay, prefix, session);
        Assert.True(JsonNode.DeepEquals(saved, (await ReadProfileAsync(replay, prefix, resumed))["profile"]));
        Assert.True(JsonNode.DeepEquals(saved, (await ReadPreloadAsync(replay, prefix, resumed))["profile"]));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresNativeFacelessIllustrationsSurviveSaveReadAndApplicationRebuild(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests
            .PostgresNormalShopEndpointScope.CreateAsync();
        Session session;
        JsonObject saved;
        using (var app = CreateUnlockedProfileApp(scope))
        using (var client = app.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var request = NativeBody(session);
            var originalUnits = (await ReadPreloadAsync(protocol, prefix, session))["user_units"]!.DeepClone();
            var layers = request["character_info"]!.AsArray();
            var template = Character(request).DeepClone().AsObject();
            layers.Clear();
            for (var display = 0; display <= 2; display++)
            {
                var layer = template.DeepClone().AsObject();
                layer["layer_type"] = display;
                layer["display_type"] = display;
                layer["unit_id"] = display == 2 ? 8901 : 201;
                layer["fan_type"] = display == 0 ? 2 : 1;
                layer["face_id"] = -1;
                layers.Add(layer);
            }
            var save = await PostAsync(protocol, prefix, session, request);
            Assert.True(save.StatusCode == HttpStatusCode.OK, save.Envelope.ToJsonString());
            saved = protocol.DecryptResponseBody(save, session.CryptoKey)["profile"]!.AsObject();
            Assert.Equal(3, saved["character_info"]!.AsArray().Count);
            Assert.All(saved["character_info"]!.AsArray(), layer => Assert.Equal("-1", layer!["face_id"]!.GetValue<string>()));
            Assert.True(JsonNode.DeepEquals(saved, (await ReadProfileAsync(protocol, prefix, session))["profile"]));
            Assert.True(JsonNode.DeepEquals(originalUnits, (await ReadPreloadAsync(protocol, prefix, session))["user_units"]));

            foreach (var (field, value) in new[] { ("face_id", -2), ("character_variation_id", -1) })
            {
                var invalid = Mutate(request, body => Character(body)[field] = value);
                AssertError(await PostAsync(protocol, prefix, session, invalid), "invalid_profile_characters");
                Assert.True(JsonNode.DeepEquals(saved, (await ReadProfileAsync(protocol, prefix, session))["profile"]));
            }
        }
        using var rebuilt = CreateUnlockedProfileApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = new ProtocolTestClient(rebuiltClient);
        var resumed = await LoginAsync(replay, prefix, session);
        Assert.True(JsonNode.DeepEquals(saved, (await ReadProfileAsync(replay, prefix, resumed))["profile"]));
        Assert.True(JsonNode.DeepEquals(saved, (await ReadPreloadAsync(replay, prefix, resumed))["profile"]));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EveryPublicProfileUnitPersistsWithoutChangingCombatOwnership(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>();
        Assert.Equal(AlphaPlayableUnitCatalog.ExpectedPlayableUnitCount, catalog.Units.Count);

        var initialPreload = await ReadPreloadAsync(protocol, prefix, session);
        var initialUnits = initialPreload["user_units"]!.DeepClone();
        AssertUnitIsNotOwned(initialPreload, 301);

        foreach (var unit in catalog.Units)
        {
            var request = NativeBody(session);
            Character(request)["unit_id"] = unit.UnitId;
            var save = await PostAsync(protocol, prefix, session, request);
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            AssertProfileUnit(
                protocol.DecryptResponseBody(save, session.CryptoKey)["profile"]!.AsObject(),
                unit.UnitId);
        }

        var expectedUnitId = catalog.Units[^1].UnitId;
        var profile = await ReadProfileAsync(protocol, prefix, session);
        var preload = await ReadPreloadAsync(protocol, prefix, session);
        AssertProfileUnit(profile["profile"]!.AsObject(), expectedUnitId);
        AssertProfileUnit(preload["profile"]!.AsObject(), expectedUnitId);
        Assert.True(JsonNode.DeepEquals(initialUnits, preload["user_units"]));
        AssertUnitIsNotOwned(preload, 301);

        var relogin = await LoginAsync(protocol, prefix, session);
        var reloadedProfile = await ReadProfileAsync(protocol, prefix, relogin);
        var reloadedPreload = await ReadPreloadAsync(protocol, prefix, relogin);
        AssertProfileUnit(reloadedProfile["profile"]!.AsObject(), expectedUnitId);
        AssertProfileUnit(reloadedPreload["profile"]!.AsObject(), expectedUnitId);
        Assert.True(JsonNode.DeepEquals(initialUnits, reloadedPreload["user_units"]));
        AssertUnitIsNotOwned(reloadedPreload, 301);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PromotionDisplayRequiresAnOwnedUnitWithPromotionEnabled(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var request = NativeBody(session);
        Character(request)["display_type"] = 2;

        AssertError(
            await PostAsync(protocol, prefix, session, request),
            "unsupported_profile_display_type");

        var updated = await factory.Services.GetRequiredService<IPlayerStore>()
            .SetUnitViewPromotionAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                session.AccessToken,
                session.SessionId,
                201,
                true,
                CancellationToken.None);
        Assert.True(updated!.Units.Single(unit => unit.UnitId == 201).IsViewPromotion);

        var save = await PostAsync(protocol, prefix, session, request);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var character = Assert.Single(
            protocol.DecryptResponseBody(save, session.CryptoKey)["profile"]!.AsObject()
                ["character_info"]!.AsArray())!.AsObject();
        Assert.Equal("2", RequiredString(character, "display_type"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresPublicBetaPromotedAvatarPersistsAcrossRebuildWithoutUnitOwnership(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests
            .PostgresNormalShopEndpointScope.CreateAsync();
        Session session;
        string savedProfile;
        string ownedUnits;
        using (var app = CreateUnlockedProfileApp(scope))
        using (var client = app.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var before = await ReadPreloadAsync(protocol, prefix, session);
            AssertUnitIsNotOwned(before, 301);
            ownedUnits = before["user_units"]!.ToJsonString();

            var request = NativeBody(session);
            Character(request)["unit_id"] = 301;
            Character(request)["display_type"] = 2;
            var result = await PostAsync(protocol, prefix, session, request);
            Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
            var profile = protocol.DecryptResponseBody(result, session.CryptoKey)["profile"]!.AsObject();
            AssertProfileUnit(profile, 301);
            Assert.Equal("2", RequiredString(profile["character_info"]![0]!.AsObject(), "display_type"));
            savedProfile = profile.ToJsonString();
            Assert.Equal(ownedUnits, (await ReadPreloadAsync(protocol, prefix, session))["user_units"]!.ToJsonString());
        }

        using var rebuilt = CreateUnlockedProfileApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = new ProtocolTestClient(rebuiltClient);
        var resumed = await LoginAsync(replay, prefix, session);
        var persisted = await ReadPreloadAsync(replay, prefix, resumed);
        Assert.Equal(savedProfile, persisted["profile"]!.ToJsonString());
        Assert.Equal(savedProfile, (await ReadProfileAsync(replay, prefix, resumed))["profile"]!.ToJsonString());
        AssertUnitIsNotOwned(persisted, 301);
        Assert.Equal(ownedUnits, persisted["user_units"]!.ToJsonString());
    }

    private static WebApplicationFactory<Program> CreateUnlockedProfileApp(
        PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope scope) =>
        scope.CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("LaunchCandidate");
            builder.UseSetting("Runtime:Tier", "PublicBeta");
            builder.UseSetting("PublicBeta:Enabled", "true");
            builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "false");
            builder.UseSetting("PublicBeta:RequireResourceSnapshot", "false");
            builder.UseSetting("Localization:Enabled", "false");
            builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
            builder.UseSetting("Resources:OverrideContentRoot", string.Empty);
            builder.UseSetting("Resources:OverrideSnapshotPath", string.Empty);
            builder.UseSetting("Events:EnablePublishedEvents", "false");
            builder.UseSetting("Events:EnableReadOnlyEventTop", "false");
            builder.UseSetting("Events:EnableEventStageBattles", "false");
            // Profile settings are inherited from the actual PublicBeta defaults.
        });

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SaveRequiresEncryptionAndCurrentLoginSession(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var request = NativeBody(session);

        using var plaintext = await client.PostAsJsonAsync(
            $"{prefix}/user/profile_setting",
            PlaintextEnvelope(session, request));
        Assert.Equal(HttpStatusCode.BadRequest, plaintext.StatusCode);
        Assert.Equal(
            "profile_setting_requires_encryption",
            ErrorCode(JsonNode.Parse(await plaintext.Content.ReadAsStringAsync())!.AsObject()));

        foreach (var sessionId in new[] { string.Empty, $"{session.SessionId}-forged" })
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/user/profile_setting",
                session.CryptoKey,
                request,
                session.UserId,
                session.AccessToken,
                sessionId);
            AssertError(response, "unauthorized");
        }

        await LoginAsync(protocol, prefix, session);
        var stale = await PostAsync(protocol, prefix, session, request);
        AssertError(stale, "unauthorized");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SaveEnforcesTheRecoveredBodyIdentityCatalogEnumsAndTextBounds(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var native = NativeBody(session);
        var atBoundary = Clone(native);
        atBoundary["word_speaker"] = new string('S', 27);
        atBoundary["word_comment"] = string.Join(
            "\n",
            new string('A', 27),
            new string('B', 27),
            new string('C', 27));
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostAsync(protocol, prefix, session, atBoundary)).StatusCode);

        var duplicateLayer = Clone(native);
        duplicateLayer["character_info"]!.AsArray().Add(
            duplicateLayer["character_info"]!.AsArray()[0]!.DeepClone());
        var cases = new (JsonObject Body, string Code)[]
        {
            (new JsonObject(), "invalid_profile_setting_body"),
            (Mutate(native, body => body["unexpected"] = "value"), "invalid_profile_setting_body"),
            (Mutate(native, body => body["user_id"] = session.UserId), "invalid_profile_setting_body"),
            (Mutate(native, body => body["uuid"] = "forged-uuid"), "profile_identity_mismatch"),
            (Mutate(native, body => Character(body)["unit_id"] = 999999), "profile_unit_not_owned"),
            (duplicateLayer, "invalid_profile_layers"),
            (Mutate(native, body => Character(body)["layer_type"] = 3), "invalid_profile_layers"),
            (Mutate(native, body => body["balloon_type"] = "4"), "invalid_profile_balloon"),
            (Mutate(native, body => body["background_id"] = 123), "profile_media_not_entitled"),
            (Mutate(native, body => body["bgm_id"] = 456), "profile_media_not_entitled"),
            (Mutate(native, body => body["bgm_id"] = -1), "profile_media_not_entitled"),
            (Mutate(native, body => Character(body)["item_id"] = 1), "unsupported_profile_character_item"),
            (Mutate(native, body =>
            {
                Character(body)["unit_id"] = 301;
                Character(body)["display_type"] = 2;
            }), "unsupported_profile_display_type"),
            (Mutate(native, body => Character(body)["display_type"] = 3), "unsupported_profile_display_type"),
            (Mutate(native, body => body["word_speaker"] = new string('S', 28)), "invalid_profile_speaker"),
            (Mutate(native, body => body["word_comment"] = "one\ntwo\nthree\nfour"), "invalid_profile_comment")
        };

        foreach (var (body, code) in cases)
        {
            AssertError(await PostAsync(protocol, prefix, session, body), code);
        }
    }

    private static void AssertCanonicalProjection(JsonObject profile)
    {
        Assert.Equal(
            ["word_speaker", "word_comment", "balloon_type", "background_id", "bgm_id", "character_info"],
            profile.Select(property => property.Key));
        Assert.Equal(
            ["P5B Speaker", "P5B profile comment", "2", "16000001", "17000003"],
            new[]
            {
                RequiredString(profile, "word_speaker"), RequiredString(profile, "word_comment"),
                RequiredString(profile, "balloon_type"), RequiredString(profile, "background_id"),
                RequiredString(profile, "bgm_id")
            });

        var character = Assert.Single(profile["character_info"]!.AsArray())!.AsObject();
        Assert.Equal(
            ["layer_type", "character_variation_id", "unit_id", "item_id", "face_id", "display_type", "display_type_pattern", "is_darken", "fan_type", "scale_percent", "position_x", "position_y", "angle"],
            character.Select(property => property.Key));
        Assert.Equal(
            ["0", "3", "201", "0", "4", "1", "0", "0", "2", "100", "12", "-34", "15"],
            new[]
            {
                RequiredString(character, "layer_type"), RequiredString(character, "character_variation_id"),
                RequiredString(character, "unit_id"), RequiredString(character, "item_id"),
                RequiredString(character, "face_id"), RequiredString(character, "display_type"),
                RequiredString(character, "display_type_pattern"), RequiredString(character, "is_darken"),
                RequiredString(character, "fan_type"), RequiredString(character, "scale_percent"),
                RequiredString(character, "position_x"), RequiredString(character, "position_y"),
                RequiredString(character, "angle")
            });
    }

    private static void AssertGameSettings(JsonArray settings)
    {
        Assert.Equal(
            [
                "1001", "max_count_profile_speaker", "0", "27",
                "1002", "max_count_profile_comment", "0", "81"
            ],
            settings.Where(setting => RequiredString(setting!.AsObject(), "key_category") is
                "max_count_profile_speaker" or "max_count_profile_comment").SelectMany(setting =>
            {
                var value = setting!.AsObject();
                return new[]
                {
                    RequiredString(value, "id"), RequiredString(value, "key_category"),
                    RequiredString(value, "key_id"), RequiredString(value, "value")
                };
            }));
    }

    private static void AssertProfileUnit(JsonObject profile, int unitId)
    {
        var character = Assert.Single(profile["character_info"]!.AsArray())!.AsObject();
        Assert.Equal(
            unitId.ToString(CultureInfo.InvariantCulture),
            RequiredString(character, "unit_id"));
    }

    private static void AssertUnitIsNotOwned(JsonObject preload, int unitId) =>
        Assert.DoesNotContain(
            preload["user_units"]!.AsArray(),
            unit => RequiredString(unit!.AsObject(), "unit_id") ==
                    unitId.ToString(CultureInfo.InvariantCulture));

    private static void AssertError(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, ErrorCode(response.Envelope));
    }

    private static string ErrorCode(JsonObject envelope) =>
        RequiredString(envelope["error"]!.AsObject(), "code");

    private static JsonObject Character(JsonObject body) =>
        body["character_info"]!.AsArray()[0]!.AsObject();

    private static JsonObject Clone(JsonObject source) => source.DeepClone().AsObject();

    private static JsonObject Mutate(JsonObject source, Action<JsonObject> edit)
    {
        var copy = Clone(source);
        edit(copy);
        return copy;
    }

    private static async Task<Session> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"profile-setting-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var session = new Session(
            RequiredString(authBody, "user_id"),
            RequiredString(authBody, "crypto_key"),
            RequiredString(auth.Envelope["header"]!.AsObject(), "access_token"),
            string.Empty,
            uuid);
        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        return await LoginAsync(protocol, prefix, session);
    }

    private static async Task<Session> LoginAsync(
        ProtocolTestClient protocol,
        string prefix,
        Session session)
    {
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = protocol.DecryptResponseBody(login, session.CryptoKey);
        return session with
        {
            AccessToken = RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            SessionId = RequiredString(body["user_login"]!.AsObject(), "session_id")
        };
    }

    private static JsonObject NativeBody(Session session) => new()
    {
        ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
        ["uuid"] = session.DeviceUuid,
        ["word_speaker"] = "P5B Speaker",
        ["word_comment"] = "P5B profile comment",
        ["balloon_type"] = "2",
        ["background_id"] = 16000001,
        ["bgm_id"] = 17000003,
        ["character_info"] = new JsonArray
        {
            new JsonObject
            {
                ["layer_type"] = 1, ["unit_id"] = 201, ["item_id"] = 0,
                ["character_variation_id"] = 3, ["face_id"] = 4, ["display_type"] = 1,
                ["is_darken"] = 0, ["fan_type"] = 2, ["scale_percent"] = 100,
                ["position_x"] = 12, ["position_y"] = -34, ["angle"] = 15
            }
        }
    };

    private static JsonObject PlaintextEnvelope(Session session, JsonObject body) => new()
    {
        ["header"] = new JsonObject
        {
            ["app_version"] = "7.4.0",
            ["res_version"] = "7.4.0-local",
            ["user_id"] = session.UserId,
            ["access_token"] = session.AccessToken,
            ["device_type"] = "1",
            ["session_id"] = session.SessionId,
            ["crypto_key"] = session.CryptoKey
        },
        ["body"] = body
    };

    private static Task<ProtocolHttpResponse> PostAsync(
        ProtocolTestClient protocol,
        string prefix,
        Session session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/user/profile_setting", session.CryptoKey, body,
            session.UserId, session.AccessToken, session.SessionId);

    private static async Task<JsonObject> ReadProfileAsync(
        ProtocolTestClient protocol,
        string prefix,
        Session session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/profile",
            session.CryptoKey,
            new JsonObject { ["request_user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<JsonObject> ReadPreloadAsync(
        ProtocolTestClient protocol,
        string prefix,
        Session session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload", session.CryptoKey, new JsonObject(),
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static string RequiredString(JsonObject value, string name) =>
        value[name]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{name}' to be a string.");

    private sealed record Session(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}

public sealed class ProfileSettingPersistenceFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseEnvironment("Development");
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.UseSetting("LostFlag:AllowPlaintext", "true");
        builder.UseSetting("LostFlag:RequireSessionId", "true");

        builder.UseSetting("Profile:EnableProfileSettingPersistence", "true");
        builder.UseSetting("Profile:MaxProfileSpeakerTextElements", "27");
        builder.UseSetting("Profile:MaxProfileCommentTextElements", "81");
    }
}
