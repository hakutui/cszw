using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionMercenaryPolicyTests
{
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void NativeTopLevelNumericSelectionNeverTrustsUploadedStats(bool original)
    {
        var body = Body();
        body["mercenary_info"]!["level"] = 99999;
        if (original) body["original_mercenary_info"] = new JsonObject { ["unit_id"] = 201, ["level"] = -10 };
        Assert.Equal(new(12, 1, 4, 201, 3), ExpeditionMercenaryPolicy.Parse(body));
        var batch = new JsonObject { ["decks"] = new JsonArray(), ["accept_info"] = new JsonArray(body) };
        body["auth_id"] = 1; body["deck_id"] = 2;
        Assert.Equal(new(12, 1, 4, 201, 3), Assert.Single(ExpeditionBatchAcceptPolicy.Parse(batch).Selections).Mercenary);
    }

    [Theory]
    [InlineData("{\"mercenary_info\":{\"unit_id\":201}}")]
    [InlineData("{\"mercenary_use_info\":{\"user_id\":12}}")]
    [InlineData("{\"original_mercenary_info\":{\"unit_id\":201}}")]
    [InlineData("{\"mercenaryData\":{\"unit_id\":201}}")]
    public void PartialAndLegacyInputsFail(string json) =>
        Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.Parse(JsonNode.Parse(json)!.AsObject()));

    [Theory]
    [InlineData("user_id", "12")] [InlineData("user_id", "-1")]
    [InlineData("auth_id", "0")] [InlineData("mercenary_id", "4")]
    [InlineData("pos", "0")] [InlineData("pos", "10")]
    public void BadIdentityNeverReachesOwnerLoader(string field, string value)
    {
        var body = Body();
        body["mercenary_use_info"]![field] = field == "user_id" && value == "12" ? JsonValue.Create(value) : JsonNode.Parse(value);
        Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.Parse(body));
    }

    [Fact]
    public void OriginalMismatchSelfBorrowDuplicateUnitAndPositionAreRejected()
    {
        var body = Body(); body["original_mercenary_info"] = new JsonObject { ["unit_id"] = 101 };
        Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.Parse(body));
        var guest = ExpeditionMercenaryPolicy.Parse(Body())!;
        Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.Validate(guest, 12));
        Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.ValidateParty(new(1, [new(1, 201)]), guest));
        Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.ValidateParty(new(1, [new(3, 101)]), guest));
        ExpeditionMercenaryPolicy.ValidateParty(new(1, []), guest);
    }

    [Fact]
    public void FiveOwnedUnitsAllowOneSeparateSupportButSixOwnedUnitsRemainInvalid()
    {
        var guest = ExpeditionMercenaryPolicy.Parse(Body())! with { Position = 6 };
        var five = new PlayerDeckRecord(1, Enumerable.Range(1, 5)
            .Select(i => new PlayerDeckPositionRecord(i, 100 + i)).ToArray());
        ExpeditionMercenaryPolicy.ValidateParty(five, null);
        ExpeditionMercenaryPolicy.ValidateParty(five, guest);
        var six = five with { Positions = five.Positions.Append(new(6, 106)).ToArray() };
        foreach (var support in new ExpeditionMercenarySelection?[] { null, guest with { Position = 9 } })
            Assert.Equal("expedition_deck.participant_limit",
                Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.ValidateParty(six, support)).DiagnosticRule);
        Assert.Equal("expedition_deck.participant_limit",
            Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.ValidateParty(new(1, []), null)).DiagnosticRule);
        Assert.Equal("expedition_deck.support_position",
            Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.ValidateParty(five, guest with { Position = 1 })).DiagnosticRule);
        Assert.Equal("expedition_deck.support_unit",
            Assert.Throws<ProtocolException>(() => ExpeditionMercenaryPolicy.ValidateParty(five, guest with { UnitId = 101 })).DiagnosticRule);
    }

    [Fact]
    public void EmptyNativeFieldsKeepOldBatchReplaySerialization()
    {
        Assert.Null(ExpeditionMercenaryPolicy.Parse(new JsonObject()));
        Assert.Null(ExpeditionMercenaryPolicy.Parse(new() { ["mercenary_info"] = new JsonArray(), ["original_mercenary_info"] = null }));
        Assert.Equal("{\"AuthId\":1,\"DeckId\":2}", JsonSerializer.Serialize(new ExpeditionBatchAcceptSelection(1, 2)));
    }

    internal static JsonObject Body(int owner = 12, int auth = 4, int unit = 201) => new()
    {
        ["mercenary_info"] = new JsonObject { ["unit_id"] = unit, ["total_power"] = 0 },
        ["original_mercenary_info"] = null,
        ["mercenary_use_info"] = new JsonObject { ["user_id"] = owner, ["mercenary_id"] = 1, ["auth_id"] = auth, ["pos"] = 3 }
    };
}
