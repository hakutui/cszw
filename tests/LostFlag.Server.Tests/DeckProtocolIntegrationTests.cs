using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Wire-level coverage for the first normal-deck slice.  The client sends the
/// same encrypted request to both API prefixes, so these tests deliberately
/// exercise both routes instead of testing the flow service in isolation.
/// </summary>
public sealed class DeckProtocolIntegrationTests(LostFlagFactory baseFactory) :
    IClassFixture<LostFlagFactory>, IDisposable
{
    // Registration gifts are outside this fixture; use the same identity isolation
    // as the shop/presentbox tests to avoid the diagnostic constructor cycle.
    private readonly WebApplicationFactory<Program> factory = baseFactory.WithWebHostBuilder(
        builder => builder.ConfigureServices(services =>
        {

        }));

    public void Dispose() => factory.Dispose();

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NewSessionProjectsTheLocalCompatibilityDeck(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var preload = await PostForBodyAsync(
            protocol,
            $"{prefix}/user/preload",
            session,
            new JsonObject());
        Assert.False(preload.ContainsKey("user_decks"));

        var home = await PostForBodyAsync(
            protocol,
            $"{prefix}/user/home",
            session,
            new JsonObject());

        var decks = home["user_decks"]!.AsArray();
        var deck = Assert.IsType<JsonObject>(Assert.Single(decks));
        Assert.Equal("1", RequiredString(deck, "deck_id"));
        Assert.True(deck.ContainsKey("auto_settings"));
        Assert.Null(deck["auto_settings"]);

        var positions = deck["positions"]!.AsArray()
            .Select(value => value!.AsObject())
            .ToArray();
        Assert.Equal(2, positions.Length);
        Assert.Equal(
            new[] { (Pos: "1", UnitId: "101"), (Pos: "2", UnitId: "201") },
            positions.Select(position =>
                (RequiredString(position, "pos"), RequiredString(position, "unit_id"))));
        Assert.All(positions, position =>
        {
            AssertNativeEquipmentPlaceholders(position);
            Assert.Null(position["mercenary"]);
        });
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SaveDecksUsesTheSessionKeyAndPersistsAcrossRelogin(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var save = await protocol.PostEncryptedAsync(
            $"{prefix}/deck/save_decks",
            session.CryptoKey,
            BuildSaveBody(
                new JsonObject
                {
                    ["deck_id"] = 1,
                    ["positions"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["pos"] = 2,
                            ["unit_id"] = 101,
                            ["equipments"] = new JsonArray
                            {
                                new JsonObject { ["slot"] = 1, ["auth_id"] = 0 },
                                new JsonObject { ["slot"] = 2, ["auth_id"] = 0 },
                                new JsonObject { ["slot"] = 3, ["auth_id"] = 0 },
                                new JsonObject { ["slot"] = 4, ["auth_id"] = 0 }
                            }
                        },
                        new JsonObject
                        {
                            ["pos"] = 1,
                            ["unit_id"] = 201,
                            ["equipments"] = new JsonArray()
                        }
                    },
                    ["auto_settings"] = EmptyAutoSettingsRequest(),
                    ["ruin_id"] = 0
                }),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saved = protocol.DecryptResponseBody(save, session.CryptoKey);
        AssertDeckPositions(saved["user_decks"]!.AsArray(), ("1", "201"), ("2", "101"));

        var reauth = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        var home = await PostForBodyAsync(
            protocol,
            $"{prefix}/user/home",
            reauth,
            new JsonObject());
        AssertDeckPositions(home["user_decks"]!.AsArray(), ("1", "201"), ("2", "101"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SaveDecksAcceptsTheClientRequestDataWrapper(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var directBody = BuildSaveBody(
            new JsonObject
            {
                ["deck_id"] = 1,
                ["positions"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["pos"] = 1,
                        ["unit_id"] = 201,
                        ["equipments"] = new JsonArray()
                    }
                },
                ["auto_settings"] = EmptyAutoSettingsRequest(),
                ["ruin_id"] = 0
            });

        var save = await protocol.PostEncryptedAsync(
            $"{prefix}/deck/save_decks",
            session.CryptoKey,
            new JsonObject { ["requestData"] = directBody },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saved = protocol.DecryptResponseBody(save, session.CryptoKey);
        AssertDeckPositions(saved["user_decks"]!.AsArray(), ("1", "201"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SaveDecksAcceptsTheNativeClientEnvelopeAndPersistsAcrossRelogin(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var directBody = BuildSaveBody(
            new JsonObject
            {
                ["deck_id"] = 1,
                ["positions"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["pos"] = 1,
                        ["unit_id"] = 101,
                        ["equipments"] = new JsonArray()
                    },
                    new JsonObject
                    {
                        ["pos"] = 3,
                        ["unit_id"] = 201,
                        ["equipments"] = new JsonArray()
                    }
                },
                ["auto_settings"] = NativeDefaultAutoSettingsRequest(),
                ["ruin_id"] = 0
            });

        var save = await protocol.PostEncryptedAsync(
            $"{prefix}/deck/save_decks",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["decks"] = directBody["user_decks"]!.DeepClone()
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saved = protocol.DecryptResponseBody(save, session.CryptoKey);
        var expectedAutoSettings = NativeDefaultAutoSettingsRequest();
        AssertAutoSettings(
            AssertDeckPositionsOnly(
                saved["user_decks"]!.AsArray(),
                ("1", "101"),
                ("3", "201")),
            expectedAutoSettings);

        var reauth = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        var home = await PostForBodyAsync(
            protocol,
            $"{prefix}/user/home",
            reauth,
            new JsonObject());
        AssertAutoSettings(
            AssertDeckPositionsOnly(
                home["user_decks"]!.AsArray(),
                ("1", "101"),
                ("3", "201")),
            expectedAutoSettings);
    }

    [Theory]
    [InlineData("/api", 3)]
    [InlineData("/api0000", 7)]
    public async Task IncrementalNativeDeckSavesPreserveOmittedDecksAndOnlyClearTheTarget(
        string prefix,
        int finalDeckId)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var deckOneAutoSettings = ModifiedNativeAutoSettingsRequest();

        var first = await SaveNativeDecksAsync(
            protocol,
            prefix,
            session,
            SingleUnitDeckRequest(1, 1, 101, deckOneAutoSettings));
        AssertDeckIds(first["user_decks"]!.AsArray(), 1);
        AssertAutoSettings(
            AssertDeckById(first["user_decks"]!.AsArray(), 1, ("1", "101")),
            deckOneAutoSettings);

        var second = await SaveNativeDecksAsync(
            protocol,
            prefix,
            session,
            SingleUnitDeckRequest(2, 2, 201));
        AssertDeckIds(second["user_decks"]!.AsArray(), 1, 2);
        AssertAutoSettings(
            AssertDeckById(second["user_decks"]!.AsArray(), 1, ("1", "101")),
            deckOneAutoSettings);
        AssertDeckById(second["user_decks"]!.AsArray(), 2, ("2", "201"));

        var final = await SaveNativeDecksAsync(
            protocol,
            prefix,
            session,
            SingleUnitDeckRequest(finalDeckId, 3, 201));
        AssertDeckIds(final["user_decks"]!.AsArray(), 1, 2, finalDeckId);
        AssertDeckById(final["user_decks"]!.AsArray(), finalDeckId, ("3", "201"));

        var noOp = await SaveNativeDecksAsync(protocol, prefix, session);
        AssertDeckIds(noOp["user_decks"]!.AsArray(), 1, 2, finalDeckId);
        AssertDeckById(noOp["user_decks"]!.AsArray(), 2, ("2", "201"));
        AssertAutoSettings(
            AssertDeckById(noOp["user_decks"]!.AsArray(), 1, ("1", "101")),
            deckOneAutoSettings);

        var cleared = await SaveNativeDecksAsync(
            protocol,
            prefix,
            session,
            EmptyDeckRequest(2));
        AssertDeckIds(cleared["user_decks"]!.AsArray(), 1, 2, finalDeckId);
        AssertDeckById(cleared["user_decks"]!.AsArray(), 2);
        AssertDeckById(cleared["user_decks"]!.AsArray(), finalDeckId, ("3", "201"));
        AssertAutoSettings(
            AssertDeckById(cleared["user_decks"]!.AsArray(), 1, ("1", "101")),
            deckOneAutoSettings);

        var home = await PostForBodyAsync(
            protocol,
            $"{prefix}/user/home",
            session,
            new JsonObject());
        AssertDeckIds(home["user_decks"]!.AsArray(), 1, 2, finalDeckId);
        AssertDeckById(home["user_decks"]!.AsArray(), 2);
        AssertAutoSettings(
            AssertDeckById(home["user_decks"]!.AsArray(), 1, ("1", "101")),
            deckOneAutoSettings);

        var reauthenticated = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        var reloadedHome = await PostForBodyAsync(
            protocol,
            $"{prefix}/user/home",
            reauthenticated,
            new JsonObject());
        AssertDeckIds(reloadedHome["user_decks"]!.AsArray(), 1, 2, finalDeckId);
        AssertDeckById(reloadedHome["user_decks"]!.AsArray(), 2);
        AssertDeckById(
            reloadedHome["user_decks"]!.AsArray(),
            finalDeckId,
            ("3", "201"));
        AssertAutoSettings(
            AssertDeckById(reloadedHome["user_decks"]!.AsArray(), 1, ("1", "101")),
            deckOneAutoSettings);
    }

    /// <summary>
    /// The native client saves whichever automatic battle setting the player
    /// picked per row. Rejecting anything but the factory default bounced the
    /// player out of the deck editor with unsupported_deck_auto_settings.
    /// </summary>
    [Fact]
    public async Task SaveDecksPersistsPlayerEditedAutoSettings()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var edited = ModifiedNativeAutoSettingsRequest();

        var save = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            BuildSaveBody(
                new JsonObject
                {
                    ["deck_id"] = 1,
                    ["positions"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["pos"] = 1,
                            ["unit_id"] = 101,
                            ["equipments"] = new JsonArray()
                        }
                    },
                    ["auto_settings"] = edited.DeepClone(),
                    ["ruin_id"] = 0
                }),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var saved = protocol.DecryptResponseBody(save, session.CryptoKey);
        AssertAutoSettings(
            AssertDeckPositionsOnly(saved["user_decks"]!.AsArray(), ("1", "101")),
            edited);

        var reauth = await ReauthenticateAsync(protocol, "/api", session.DeviceUuid);
        var home = await PostForBodyAsync(
            protocol,
            "/api/user/home",
            reauth,
            new JsonObject());
        AssertAutoSettings(
            AssertDeckPositionsOnly(home["user_decks"]!.AsArray(), ("1", "101")),
            edited);
    }

    [Fact]
    public async Task ExplicitlyClearingDeckOneIsNotRegenerated()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var save = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            BuildSaveBody(
                new JsonObject
                {
                    ["deck_id"] = 1,
                    ["positions"] = new JsonArray(),
                    ["auto_settings"] = EmptyAutoSettingsRequest(),
                    ["ruin_id"] = 0
                }),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        var body = protocol.DecryptResponseBody(save, session.CryptoKey);
        var deck = Assert.IsType<JsonObject>(Assert.Single(body["user_decks"]!.AsArray()));
        Assert.Equal("1", RequiredString(deck, "deck_id"));
        Assert.Empty(deck["positions"]!.AsArray());

        var home = await PostForBodyAsync(
            protocol,
            "/api/user/home",
            session,
            new JsonObject());
        deck = Assert.IsType<JsonObject>(Assert.Single(home["user_decks"]!.AsArray()));
        Assert.Empty(deck["positions"]!.AsArray());
    }

    [Theory]
    [InlineData("invalid_deck_position", new[] { 1, 1 }, new[] { 101, 201 })]
    [InlineData("duplicate_deck_unit", new[] { 1, 2 }, new[] { 101, 101 })]
    [InlineData("invalid_deck_position", new[] { 0 }, new[] { 101 })]
    [InlineData("invalid_deck_position", new[] { 10 }, new[] { 101 })]
    [InlineData("deck_unit_not_owned", new[] { 1 }, new[] { 999999 })]
    public async Task SaveDecksRejectsInvalidPositionsAndUnits(
        string expectedCode,
        int[] positions,
        int[] unitIds)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var positionNodes = new JsonArray();
        for (var index = 0; index < positions.Length; index++)
        {
            positionNodes.Add(
                new JsonObject
                {
                    ["pos"] = positions[index],
                    ["unit_id"] = unitIds[index],
                    ["equipments"] = new JsonArray()
                });
        }

        var response = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            BuildSaveBody(
                new JsonObject
                {
                    ["deck_id"] = 1,
                    ["positions"] = positionNodes,
                    ["auto_settings"] = EmptyAutoSettingsRequest(),
                    ["ruin_id"] = 0
                }),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            expectedCode,
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task SaveDecksRequiresCurrentSessionCredentials()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var body = BuildSaveBody(
            new JsonObject
            {
                ["deck_id"] = 1,
                ["positions"] = new JsonArray(),
                ["auto_settings"] = EmptyAutoSettingsRequest(),
                ["ruin_id"] = 0
            });

        var withoutSession = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, withoutSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(withoutSession.Envelope["error"]!.AsObject(), "code"));

        var fixedKey = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            ProtocolCrypto.FixedKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, fixedKey.StatusCode);
        Assert.Equal(
            "invalid_crypto_key",
            RequiredString(fixedKey.Envelope["error"]!.AsObject(), "code"));

        await ReauthenticateAsync(protocol, "/api", session.DeviceUuid);
        var rotated = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, rotated.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(rotated.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task SaveDecksRejectsUnsupportedDeckState()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var invalidBodies = new (string Code, JsonObject Body)[]
        {
            (
                "invalid_deck_id",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 0,
                        ["positions"] = new JsonArray(),
                        ["auto_settings"] = EmptyAutoSettingsRequest(),
                        ["ruin_id"] = 0
                    })),
            (
                "invalid_deck_id",
                new JsonObject
                {
                    ["user_decks"] = new JsonArray
                    {
                        EmptyDeckRequest(1),
                        EmptyDeckRequest(1)
                    }
                }),
            (
                "deck_equipment_not_owned",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["pos"] = 1,
                                ["unit_id"] = 101,
                                ["equipments"] = new JsonArray
                                {
                                    new JsonObject { ["slot"] = 1, ["auth_id"] = 99 }
                                }
                            }
                        },
                        ["auto_settings"] = EmptyAutoSettingsRequest(),
                        ["ruin_id"] = 0
                    })),
            (
                "unsupported_deck_auto_settings",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = new JsonArray(),
                        ["auto_settings"] = new JsonObject
                        {
                            ["auto_timeline"] = new JsonArray
                            {
                                new JsonObject { ["id"] = 1, ["pos"] = 1, ["auto_setting"] = 1 }
                            }
                        },
                        ["ruin_id"] = 0
                    })),
            (
                "unsupported_deck_auto_settings",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = new JsonArray(),
                        // auto_setting 15 is one past the native maximum.
                        ["auto_settings"] = AutoSettingsWithTimelineOverride(
                            0,
                            "auto_setting",
                            15),
                        ["ruin_id"] = 0
                    })),
            (
                "unsupported_deck_auto_settings",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = new JsonArray(),
                        // pos 10 is one past the nine deck slots.
                        ["auto_settings"] = AutoSettingsWithTimelineOverride(0, "pos", 10),
                        ["ruin_id"] = 0
                    })),
            (
                "unsupported_deck_auto_settings",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = new JsonArray(),
                        // Duplicated timeline id.
                        ["auto_settings"] = AutoSettingsWithTimelineOverride(1, "id", 1),
                        ["ruin_id"] = 0
                    })),
            (
                "unsupported_deck_auto_settings",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = new JsonArray(),
                        // Loop end before loop start.
                        ["auto_settings"] = AutoSettingsWithOverride("auto_loop_end", 0),
                        ["ruin_id"] = 0
                    })),
            (
                "unsupported_deck_ruin",
                BuildSaveBody(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = new JsonArray(),
                        ["auto_settings"] = EmptyAutoSettingsRequest(),
                        ["ruin_id"] = 1
                    })),
            ("invalid_decks", new JsonObject())
        };

        foreach (var (expectedCode, body) in invalidBodies)
        {
            var response = await protocol.PostEncryptedAsync(
                "/api/deck/save_decks",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                expectedCode,
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    private static JsonObject BuildSaveBody(JsonObject deck)
    {
        return new JsonObject { ["user_decks"] = new JsonArray(deck) };
    }

    private static JsonObject SingleUnitDeckRequest(
        int deckId,
        int pos,
        int unitId,
        JsonObject? autoSettings = null) =>
        new()
        {
            ["deck_id"] = deckId,
            ["positions"] = new JsonArray
            {
                new JsonObject
                {
                    ["pos"] = pos,
                    ["unit_id"] = unitId,
                    ["equipments"] = new JsonArray()
                }
            },
            ["auto_settings"] = (autoSettings ?? EmptyAutoSettingsRequest()).DeepClone(),
            ["ruin_id"] = 0
        };

    private static JsonObject EmptyDeckRequest(int deckId) =>
        new()
        {
            ["deck_id"] = deckId,
            ["positions"] = new JsonArray(),
            ["auto_settings"] = EmptyAutoSettingsRequest(),
            ["ruin_id"] = 0
        };

    private static JsonObject EmptyAutoSettingsRequest() =>
        new()
        {
            ["auto_timeline"] = new JsonArray(),
            ["auto_loop_start"] = 0,
            ["auto_loop_end"] = 0,
            ["auto_timeline_skip_setting"] = 0
        };

    private static JsonObject NativeDefaultAutoSettingsRequest()
    {
        var timeline = new JsonArray();
        for (var timelineId = 1; timelineId <= 24; timelineId++)
        {
            timeline.Add(
                new JsonObject
                {
                    ["id"] = timelineId,
                    ["pos"] = timelineId <= 6 ? timelineId : 0,
                    ["auto_setting"] = timelineId <= 6 ? 14 : 10
                });
        }

        return new JsonObject
        {
            ["auto_timeline"] = timeline,
            ["auto_loop_start"] = 1,
            ["auto_loop_end"] = 6,
            ["auto_timeline_skip_setting"] = 0
        };
    }

    private static JsonObject ModifiedNativeAutoSettingsRequest()
    {
        // Mirrors the payload the native client sent when the player changed
        // rows three through five, which is what the old strict validator
        // rejected.
        var settings = NativeDefaultAutoSettingsRequest();
        var timeline = settings["auto_timeline"]!.AsArray();
        timeline[0]!.AsObject()["auto_setting"] = 13;
        timeline[2]!.AsObject()["auto_setting"] = 12;
        timeline[3]!.AsObject()["auto_setting"] = 12;
        timeline[4]!.AsObject()["auto_setting"] = 12;
        return settings;
    }

    private static JsonObject AutoSettingsWithOverride(string key, int value)
    {
        var settings = NativeDefaultAutoSettingsRequest();
        settings[key] = value;
        return settings;
    }

    private static JsonObject AutoSettingsWithTimelineOverride(
        int index,
        string key,
        int value)
    {
        var settings = NativeDefaultAutoSettingsRequest();
        settings["auto_timeline"]!.AsArray()[index]!.AsObject()[key] = value;
        return settings;
    }

    private static async Task<JsonObject> PostForBodyAsync(
        ProtocolTestClient protocol,
        string path,
        Session session,
        JsonObject body)
    {
        var response = await protocol.PostEncryptedAsync(
            path,
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<JsonObject> SaveNativeDecksAsync(
        ProtocolTestClient protocol,
        string prefix,
        Session session,
        params JsonObject[] decks)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/deck/save_decks",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["decks"] = new JsonArray(decks.Select(deck => (JsonNode)deck).ToArray())
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static void AssertDeckIds(JsonArray decks, params int[] expectedDeckIds) =>
        Assert.Equal(
            expectedDeckIds.Order(),
            decks.Select(deck => int.Parse(
                RequiredString(deck!.AsObject(), "deck_id"),
                CultureInfo.InvariantCulture)));

    private static JsonObject AssertDeckById(
        JsonArray decks,
        int deckId,
        params (string Pos, string UnitId)[] expected)
    {
        var deck = Assert.Single(
            decks.Select(value => value!.AsObject()),
            value => RequiredString(value, "deck_id") ==
                     deckId.ToString(CultureInfo.InvariantCulture));
        var positions = deck["positions"]!.AsArray()
            .Select(value => value!.AsObject())
            .ToArray();
        Assert.Equal(
            expected,
            positions.Select(position =>
                (RequiredString(position, "pos"), RequiredString(position, "unit_id"))));
        Assert.All(positions, position =>
        {
            AssertNativeEquipmentPlaceholders(position);
            Assert.Null(position["mercenary"]);
        });
        return deck;
    }

    private static void AssertDeckPositions(
        JsonArray decks,
        params (string Pos, string UnitId)[] expected)
    {
        var deck = AssertDeckPositionsOnly(decks, expected);
        Assert.Null(deck["auto_settings"]);
    }

    private static JsonObject AssertDeckPositionsOnly(
        JsonArray decks,
        params (string Pos, string UnitId)[] expected)
    {
        var deck = Assert.IsType<JsonObject>(Assert.Single(decks));
        Assert.Equal("1", RequiredString(deck, "deck_id"));
        Assert.True(deck.ContainsKey("auto_settings"));
        var positions = deck["positions"]!.AsArray()
            .Select(value => value!.AsObject())
            .Select(position =>
                (RequiredString(position, "pos"), RequiredString(position, "unit_id")))
            .ToArray();
        Assert.Equal(expected, positions);
        Assert.All(
            deck["positions"]!.AsArray(),
            value =>
            {
                var position = value!.AsObject();
                AssertNativeEquipmentPlaceholders(position);
                Assert.Null(position["mercenary"]);
            });
        return deck;
    }

    /// <summary>
    /// The deck projection must replay all four native equipment slots even when
    /// the player owns no gear. Battle start rejects a deck that is missing one,
    /// so a short array here means the player is locked out of combat as soon as
    /// the client refreshes its decks from the server.
    /// </summary>
    private static void AssertNativeEquipmentPlaceholders(JsonObject position)
    {
        var equipments = position["equipments"]!.AsArray();
        Assert.Equal(
            new[] { ("1", "0"), ("2", "0"), ("3", "0"), ("4", "0") },
            equipments.Select(value =>
            {
                var equipment = value!.AsObject();
                return (
                    RequiredString(equipment, "slot"),
                    RequiredString(equipment, "auth_id"));
            }));
    }

    /// <summary>
    /// Asserts that the saved automatic battle settings round-trip verbatim.
    /// Normal decks used to drop them, so the deck editor lost every change the
    /// player made.
    /// </summary>
    private static void AssertAutoSettings(JsonObject deck, JsonObject expected)
    {
        var actual = Assert.IsType<JsonObject>(deck["auto_settings"]);
        Assert.Equal("1", RequiredString(actual, "deck_id"));
        Assert.Equal(
            expected["auto_loop_start"]!.ToString(),
            RequiredString(actual, "auto_loop_start"));
        Assert.Equal(
            expected["auto_loop_end"]!.ToString(),
            RequiredString(actual, "auto_loop_end"));
        Assert.Equal(
            expected["auto_timeline_skip_setting"]!.ToString(),
            RequiredString(actual, "auto_timeline_skip_setting"));

        var expectedTimeline = expected["auto_timeline"]!.AsArray()
            .Select(value => value!.AsObject())
            .Select(entry => (
                entry["id"]!.ToString(),
                entry["pos"]!.ToString(),
                entry["auto_setting"]!.ToString()))
            .ToArray();
        var actualTimeline = actual["auto_timeline"]!.AsArray()
            .Select(value => value!.AsObject())
            .Select(entry => (
                RequiredString(entry, "id"),
                RequiredString(entry, "pos"),
                RequiredString(entry, "auto_setting")))
            .ToArray();
        Assert.Equal(expectedTimeline, actualTimeline);
    }

    private static async Task<Session> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"deck-protocol-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new Session(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static async Task<Session> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string prefix,
        string uuid)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new Session(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static string RequiredString(JsonObject body, string name) =>
        body[name]?.GetValue<string>()
        ?? throw new Xunit.Sdk.XunitException($"Missing required string '{name}'.");

    private sealed record Session(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
