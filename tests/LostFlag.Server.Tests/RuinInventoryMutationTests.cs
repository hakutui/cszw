using System.Reflection;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// The parts of the seven inventory mutation routes that do not need a database: the request
/// whitelist, the arithmetic a synonym slot level up performs, the three <c>game_settings</c> keys
/// the synonym slot screens read, and the unit projection those routes answer with.
/// </summary>
public sealed class RuinInventoryMutationTests
{
    private static readonly FriendSession Session = new(4242, "access", "session", "device-uuid");

    // ------------------------------------------------------------------ routes

    [Fact]
    public void PublishesTheSevenRoutesTheClientCalls()
    {
        Assert.Equal(
            [
                "/artifact/module_activate",
                "/artifact/module_upgrade",
                "/treasure/open",
                "/unit/level_up_synonym_slot",
                "/unit/reroll_synonym_slot",
                "/unit/set_synonyms",
                "/unit/unlock_synonym_slot"
            ],
            PostgresRuinInventoryMutationStore.Routes.Keys.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// Five of these routes used to fail closed from the compatibility wall. Leaving them in both
    /// lists would map the same path twice, which ASP.NET Core reports as an ambiguous match at
    /// request time rather than at startup.
    /// </summary>
    [Fact]
    public void DoesNotOverlapTheCompatibilityBoundaryWall()
    {
        var boundaries = (Array)typeof(CompatibilityBoundaryEndpoints)
            .GetField("Boundaries", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        var walled = boundaries
            .Cast<object>()
            .Select(boundary => (string)boundary.GetType().GetProperty("Path")!.GetValue(boundary)!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Empty(walled.Intersect(PostgresRuinInventoryMutationStore.Routes.Keys));
        Assert.Contains("/warehouse/lock", walled);
    }

    // ------------------------------------------------------------- body validation

    [Fact]
    public void NativeArtifactLevelAndSynonymsMatchTheLegacyAliasesAndRejectConflicts()
    {
        var native = new JsonObject { ["artifact_module_id"] = "10101101", ["level"] = "2" };
        var legacy = new JsonObject { ["artifact_module_id"] = "10101101", ["after_level"] = "2" };
        Assert.True(JsonNode.DeepEquals(
            PostgresRuinInventoryMutationStore.ValidateBody(Session, "artifact_module_upgrade", native),
            PostgresRuinInventoryMutationStore.ValidateBody(Session, "artifact_module_upgrade", legacy)));
        native["after_level"] = 3;
        Assert.Equal("invalid_inventory_request", Assert.Throws<ProtocolException>(() =>
            PostgresRuinInventoryMutationStore.ValidateBody(Session, "artifact_module_upgrade", native)).Code);

        var slots = new JsonArray(new JsonObject { ["slot"] = 1, ["synonym_id"] = 41001 });
        native = new JsonObject { ["unit_id"] = 201, ["synonyms"] = slots.DeepClone() };
        legacy = new JsonObject { ["unit_id"] = 201, ["synonym_slots"] = slots.DeepClone() };
        Assert.True(JsonNode.DeepEquals(
            PostgresRuinInventoryMutationStore.ValidateBody(Session, "set_synonyms", native),
            PostgresRuinInventoryMutationStore.ValidateBody(Session, "set_synonyms", legacy)));
        native["synonym_slots"] = new JsonArray();
        Assert.Equal("invalid_inventory_request", Assert.Throws<ProtocolException>(() =>
            PostgresRuinInventoryMutationStore.ValidateBody(Session, "set_synonyms", native)).Code);
    }

    [Theory]
    [InlineData("treasure_open", "open_num", "open_treasure_id")]
    [InlineData("unlock_synonym_slot", "slot", "unit_id")]
    [InlineData("reroll_synonym_slot", "slot", "unit_id")]
    [InlineData("artifact_module_upgrade", "after_level", "artifact_module_id")]
    public void AcceptsExactlyTheRouteFieldsAndOrdersThemStably(string route, string first, string second)
    {
        var body = PostgresRuinInventoryMutationStore.ValidateBody(
            Session,
            route,
            new JsonObject
            {
                [second] = 7,
                [first] = 3,
                ["user_id"] = "4242",
                ["uuid"] = "device-uuid"
            });

        // user_id and uuid are authorisation echoes, not request fields, so they are dropped before
        // the idempotency fingerprint is taken — and the rest come back in a fixed order so two
        // clients sending the same operation twice fingerprint the same.
        Assert.Equal([first, second], body.Select(property => property.Key));
    }

    [Fact]
    public void RejectsAnUnknownFieldRatherThanIgnoringIt()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinInventoryMutationStore.ValidateBody(
                Session,
                "unlock_synonym_slot",
                new JsonObject { ["unit_id"] = 1, ["slot"] = 1, ["slot_number"] = 1 }));

        Assert.Equal("invalid_inventory_request", error.Code);
    }

    [Fact]
    public void RejectsAMissingField()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinInventoryMutationStore.ValidateBody(
                Session,
                "level_up_synonym_slot",
                new JsonObject { ["unit_id"] = 1, ["slot"] = 1 }));

        Assert.Equal("invalid_inventory_request", error.Code);
    }

    [Fact]
    public void RejectsAnUnknownRoute()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinInventoryMutationStore.ValidateBody(
                Session,
                "unlock_artifact_slot",
                new JsonObject()));

        Assert.Equal("invalid_inventory_route", error.Code);
    }

    [Fact]
    public void RejectsABodyAddressedToAnotherAccount()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinInventoryMutationStore.ValidateBody(
                Session,
                "treasure_open",
                new JsonObject
                {
                    ["open_treasure_id"] = 1,
                    ["open_num"] = 1,
                    ["user_id"] = "9999"
                }));

        Assert.Equal("unauthorized", error.Code);
    }

    [Fact]
    public void RejectsABodyAddressedToAnotherDevice()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            PostgresRuinInventoryMutationStore.ValidateBody(
                Session,
                "artifact_module_activate",
                new JsonObject { ["artifact_module_id"] = 5001, ["uuid"] = "someone-else" }));

        Assert.Equal("unauthorized", error.Code);
    }

    // --------------------------------------------------------- level up arithmetic

    /// <summary>
    /// A level up has to keep the split the player paid a reroll for, and the pair still has to
    /// total the new level's strength exactly.
    /// </summary>
    [Theory]
    [InlineData(24, 6, 60, 48, 12)]      // the 8000/2000 default split scales to the same split
    [InlineData(6, 24, 60, 12, 48)]      // an attack-heavy reroll stays attack-heavy
    [InlineData(30, 0, 90, 90, 0)]       // an all-max_hp roll stays all max_hp
    [InlineData(0, 30, 90, 0, 90)]
    public void ScalesSlotParametersOntoTheNewStrengthKeepingTheSplit(
        int maxHp,
        int attack,
        int strength,
        int expectedMaxHp,
        int expectedAttack)
    {
        var scaled = PostgresRuinInventoryMutationStore.ScaleParameters(
            new PlayerUnitSynonymSlot(Slot: 1, Level: 1, SynonymId: 0, maxHp, attack),
            strength);

        Assert.Equal(expectedMaxHp, scaled.MaxHp);
        Assert.Equal(expectedAttack, scaled.Attack);
    }

    /// <summary>
    /// The scaled pair must total the new strength at every level in the table, including the
    /// ratios that do not divide evenly — the rounding remainder has to land on one of the two
    /// numbers rather than vanish, because the client draws their sum as the slot's strength.
    /// </summary>
    [Fact]
    public void ConservesStrengthAcrossEveryLevelStep()
    {
        var catalog = new RecoveredSynonymCatalog(LoadSynonymRoot());
        for (var level = 1; level <= catalog.MaxSlotLevel; level++)
        {
            var strength = catalog.SlotLevel(level).Strength;
            var scaled = PostgresRuinInventoryMutationStore.ScaleParameters(
                new PlayerUnitSynonymSlot(Slot: 1, Level: 1, SynonymId: 0, MaxHp: 17, Attack: 13),
                strength);

            Assert.Equal(strength, scaled.MaxHp + scaled.Attack);
            Assert.True(scaled.MaxHp >= 0);
            Assert.True(scaled.Attack >= 0);
        }
    }

    /// <summary>
    /// A slot that was never rerolled carries the Master default split, so scaling it has to land
    /// exactly where <see cref="RecoveredSynonymCatalog.DefaultParameters"/> would. The two round
    /// in opposite directions — the default gives the remainder to max_hp, the scale gives it to
    /// attack — so this is the assertion that proves levelling a fresh slot cannot quietly move
    /// its numbers.
    /// </summary>
    [Fact]
    public void AgreesWithTheCatalogDefaultForANeverRerolledSlot()
    {
        var catalog = new RecoveredSynonymCatalog(LoadSynonymRoot());
        for (var slot = 1; slot <= catalog.SlotCount; slot++)
        {
            var unlocked = catalog.DefaultParameters(slot, level: 1);
            for (var level = 2; level <= catalog.MaxSlotLevel; level++)
            {
                var expected = catalog.DefaultParameters(slot, level);
                var scaled = PostgresRuinInventoryMutationStore.ScaleParameters(
                    new PlayerUnitSynonymSlot(slot, Level: 1, SynonymId: 0, unlocked.MaxHp, unlocked.Attack),
                    catalog.SlotLevel(level).Strength);

                Assert.Equal(expected.MaxHp, scaled.MaxHp);
                Assert.Equal(expected.Attack, scaled.Attack);
            }
        }
    }

    // ------------------------------------------------------------- game settings

    [Fact]
    public void PublishesAllThreeSynonymSlotItemKeys()
    {
        var settings = SynonymSlotGameSettingsProjectionPolicy.BuildGameSettings();

        Assert.Equal(3, settings.Count);
        var byKey = settings.ToDictionary(
            setting => setting!["key_category"]!.GetValue<string>(),
            setting => setting!["value"]!.GetValue<string>());

        // All three have to be published: the client resolves each item id separately and greys out
        // the button whose key is missing, even though the server would accept the request.
        Assert.Equal("21000001", byKey["synonym_slot_unlock_item_id"]);
        Assert.Equal("21000002", byKey["synonym_slot_level_up_item_id"]);
        Assert.Equal("21000002", byKey["synonym_slot_reroll_item_id"]);

        Assert.Equal(
            ["9701", "9702", "9703"],
            settings.Select(setting => setting!["id"]!.GetValue<string>()));
        Assert.All(settings, setting => Assert.Equal("0", setting!["key_id"]!.GetValue<string>()));
    }

    /// <summary>
    /// Every projection writes into the one shared <c>game_settings</c> array and the client keys
    /// that array by id, so two projections claiming the same id means one silently replaces the
    /// other on the device. This fixture first shipped on 9601-9603, which is the Koi-Koi block —
    /// the three minigame settings would have been overwritten.
    /// </summary>
    [Fact]
    public void ClaimsGameSettingsIdsNoOtherProjectionAlreadyUses()
    {
        var mine = SynonymSlotGameSettingsProjectionPolicy.BuildGameSettings()
            .Select(setting => setting!["id"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);

        var taken = typeof(SynonymSlotGameSettingsProjectionPolicy).Assembly
            .GetTypes()
            .Where(type => type != typeof(SynonymSlotGameSettingsProjectionPolicy))
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Static))
            .Where(method => method.Name == "BuildGameSettings"
                && method.ReturnType == typeof(JsonArray)
                && method.GetParameters().Length == 0)
            .SelectMany(method => ((JsonArray)method.Invoke(null, null)!)
                .Select(setting => setting!["id"]!.GetValue<string>()))
            .ToHashSet(StringComparer.Ordinal);

        Assert.NotEmpty(taken);
        Assert.Empty(mine.Intersect(taken));
    }

    // ----------------------------------------------------------- unit projection

    [Fact]
    public void ProjectsUnlockedSynonymSlotsOntoTheUnit()
    {
        var unit = Unit(
            new PlayerUnitSynonymSlot(Slot: 2, Level: 2, SynonymId: 11001, MaxHp: 48, Attack: 12),
            new PlayerUnitSynonymSlot(Slot: 1, Level: 1, SynonymId: 0, MaxHp: 24, Attack: 6));

        var synonyms = PlayerProtocolProjection.BuildUserUnit(unit)["synonyms"]!.AsArray();

        // Slot order is the client's list order, so the projection sorts rather than trusting the
        // order the rows came back in.
        Assert.Equal(["1", "2"], synonyms.Select(row => row!["slot"]!.GetValue<string>()));
        Assert.Equal(["1", "2"], synonyms.Select(row => row!["level"]!.GetValue<string>()));
        Assert.Equal(["0", "11001"], synonyms.Select(row => row!["synonym_id"]!.GetValue<string>()));
        Assert.Equal(["24", "48"], synonyms.Select(row => row!["max_hp"]!.GetValue<string>()));
        Assert.Equal(["6", "12"], synonyms.Select(row => row!["attack"]!.GetValue<string>()));

        // UserUnitSynonymResponseData declares all five fields as string, so a number here would
        // deserialise as null on the device.
        foreach (var field in synonyms.SelectMany(row => row!.AsObject()))
        {
            Assert.True(
                field.Value is JsonValue value && value.TryGetValue<string>(out _),
                $"{field.Key} was not published as a string");
        }
    }

    /// <summary>
    /// An empty slot still publishes <c>synonym_id</c> 0 rather than being omitted: the client
    /// draws one row per unlocked slot and reads the id to decide whether to show a synonym on it.
    /// </summary>
    [Fact]
    public void PublishesAnUnlockedButEmptySlot()
    {
        var unit = Unit(new PlayerUnitSynonymSlot(Slot: 3, Level: 5, SynonymId: 0, MaxHp: 120, Attack: 30));

        var only = Assert.Single(PlayerProtocolProjection.BuildUserUnit(unit)["synonyms"]!.AsArray());

        Assert.Equal("3", only!["slot"]!.GetValue<string>());
        Assert.Equal("0", only["synonym_id"]!.GetValue<string>());
    }

    /// <summary>
    /// A unit with no unlocked slot keeps receiving an empty array rather than no key at all —
    /// that is what the client's list binding was given before this field carried any data.
    /// </summary>
    [Fact]
    public void EmitsAnEmptySynonymArrayForAUnitWithNoSlots()
    {
        var projected = PlayerProtocolProjection.BuildUserUnit(
            new PlayerUnitRecord(101, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 0, false, 0, 0));

        Assert.True(projected.ContainsKey("synonyms"));
        Assert.Empty(projected["synonyms"]!.AsArray());
    }

    // ------------------------------------------------------------------ helpers

    private static PlayerUnitRecord Unit(params PlayerUnitSynonymSlot[] slots) =>
        new(
            UnitId: 101,
            GotAt: DateTimeOffset.UnixEpoch,
            Level: 1,
            Exp: 0,
            PromotionLevel: 0,
            UnitRank: 1,
            SkillMaxStep: 0,
            IsViewPromotion: false,
            SynonymMaxHp: slots.Sum(slot => slot.MaxHp),
            SynonymAttack: slots.Sum(slot => slot.Attack),
            SynonymSlots: slots);

    private static JsonObject LoadSynonymRoot() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(
            FindProjectRoot(),
            "src",
            "LostFlag.Server",
            "Content",
            RecoveredSynonymCatalog.FileName)))!.AsObject();

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }
}
