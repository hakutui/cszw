using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RaidGuestUseContractTests
{
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void NoSupportAcceptsAbsentOrExactNumericZeroWithoutChangingRequest(bool placeholder)
    {
        var body = new JsonObject();
        if (placeholder) body["mercenary_use_info"] = Use(0, 0, 0, 0);
        var before = body.ToJsonString();
        SpecializedGameplayFlowService.ValidateRaidGuestUse(body, Decks(), 1);
        Assert.Equal(before, body.ToJsonString());
    }

    [Theory]
    [InlineData("{}")] [InlineData("{\"user_id\":0}")]
    [InlineData("{\"user_id\":\"0\",\"mercenary_id\":0,\"auth_id\":0,\"pos\":0}")]
    [InlineData("{\"user_id\":0,\"mercenary_id\":0,\"auth_id\":0,\"pos\":1}")]
    [InlineData("{\"user_id\":-1,\"mercenary_id\":0,\"auth_id\":0,\"pos\":0}")]
    [InlineData("{\"user_id\":0,\"mercenary_id\":0,\"auth_id\":0,\"pos\":0,\"extra\":0}")]
    public void MalformedOrNonzeroIdentityCannotSelectMissingSupport(string json) =>
        Invalid(new() { ["mercenary_use_info"] = JsonNode.Parse(json) }, Decks(), 1);

    [Theory]
    [InlineData(1)] [InlineData(2)]
    public void NativeTopIdentityMayReferToSupportInAnotherIncludedDeck(int selected)
    {
        var decks = Decks(withGuest: true);
        SpecializedGameplayFlowService.ValidateRaidGuestUse(new() { ["mercenary_use_info"] = Use(12, 1, 44, 6) }, decks, selected);
    }

    [Fact]
    public void ZeroCannotEraseSelectedSupportAndNestedTamperingStillFails()
    {
        var decks = Decks(withGuest: true);
        Invalid(new() { ["mercenary_use_info"] = Use(0, 0, 0, 0) }, decks, 2);
        var incoming = decks.DeepClone().AsArray();
        incoming[1]!["positions"]![0]!["mercenary"]!["auth_id"] = 99;
        Invalid(new() { ["mercenary_use_info"] = Use(0, 0, 0, 0), ["decks"] = incoming }, decks, 1);
    }

    [Theory]
    [InlineData("user_id")] [InlineData("mercenary_id")] [InlineData("auth_id")] [InlineData("pos")]
    public void EverySelectedIdentityFieldMustMatchFrozenSupport(string key)
    {
        var use = Use(12, 1, 44, 6); use[key] = 999;
        Invalid(new() { ["mercenary_use_info"] = use }, Decks(withGuest: true), 1);
    }

    private static JsonObject Use(int owner, int slot, int auth, int pos) => new()
        { ["user_id"] = owner, ["mercenary_id"] = slot, ["auth_id"] = auth, ["pos"] = pos };
    private static JsonArray Decks(bool withGuest = false)
    {
        var decks = new JsonArray(new JsonObject { ["deck_id"] = 1, ["positions"] = new JsonArray() },
            new JsonObject { ["deck_id"] = 2, ["positions"] = new JsonArray() });
        if (withGuest)
        {
            var guest = Use(12, 1, 44, 6); guest["mercenary_info"] = new JsonObject { ["unit_id"] = 201 };
            decks[1]!["positions"]!.AsArray().Add(new JsonObject
                { ["pos"] = 6, ["unit_id"] = 0, ["equipments"] = new JsonArray(), ["mercenary"] = guest });
        }
        return decks;
    }
    private static void Invalid(JsonObject body, JsonArray decks, int selected) =>
        Assert.Equal("invalid_battle_start_mercenary", Assert.Throws<ProtocolException>(() =>
            SpecializedGameplayFlowService.ValidateRaidGuestUse(body, decks, selected)).Code);
}
