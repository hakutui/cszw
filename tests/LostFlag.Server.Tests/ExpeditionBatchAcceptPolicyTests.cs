using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionBatchAcceptPolicyTests
{
    [Fact]
    public void NativeAutomaticDeckIdsRemainDistinctFromEditableSlots()
    {
        var body = Body(new JsonObject { ["auth_id"] = 3, ["deck_id"] = 13 },
            new JsonObject { ["auth_id"] = 1, ["deck_id"] = 11 });
        body["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(13, 201),
            ExpeditionDeckPolicyTests.Deck(11, 101));
        var before = body.DeepClone();
        var parsed = ExpeditionBatchAcceptPolicy.Parse(body);
        Assert.Equal(new[] { 11, 13 }, parsed.Selections.Select(s => s.DeckId));
        Assert.Equal(new[] { 11, 13 }, parsed.DeckUpdates.Select(d => d.DeckId));
        Assert.True(JsonNode.DeepEquals(before, body));
    }

    [Fact]
    public void AutomaticDecksSkipActiveAndExplicitlySelectedSlots()
    {
        var body = Body(new JsonObject { ["auth_id"] = 3, ["deck_id"] = 17 },
            new JsonObject { ["auth_id"] = 1, ["deck_id"] = 11 },
            new JsonObject { ["auth_id"] = 2, ["deck_id"] = 2 });
        body["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(17, 301),
            ExpeditionDeckPolicyTests.Deck(11, 101), ExpeditionDeckPolicyTests.Deck(5, 201));
        var parsed = ExpeditionBatchAcceptPolicy.Parse(body);
        var states = new[] { State(1, ExpeditionLifecycleStatus.Running),
            State(3, ExpeditionLifecycleStatus.Claimable), State(4, ExpeditionLifecycleStatus.Claimed) };
        var assigned = ExpeditionBatchAcceptPolicy.AssignAutomaticDecks(parsed, states);
        Assert.Equal(new[] { 4, 2, 6 }, assigned.Selections.Select(s => s.DeckId));
        Assert.Equal(new[] { 5, 4, 6 }, assigned.DeckUpdates.Select(d => d.DeckId));
        Assert.Equal(new[] { 11, 2, 17 }, parsed.Selections.Select(s => s.DeckId));
    }

    [Fact]
    public void AutomaticDecksRequireEnoughAvailableSlots()
    {
        var body = Body(new JsonObject { ["auth_id"] = 1, ["deck_id"] = 11 },
            new JsonObject { ["auth_id"] = 2, ["deck_id"] = 12 });
        body["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(11, 101),
            ExpeditionDeckPolicyTests.Deck(12, 201));
        Assert.Equal("expedition_deck_active", Assert.Throws<ProtocolException>(() =>
            ExpeditionBatchAcceptPolicy.AssignAutomaticDecks(ExpeditionBatchAcceptPolicy.Parse(body),
                Enumerable.Range(1, 6).Select(id => State(id, ExpeditionLifecycleStatus.Running)).ToArray())).Code);
    }

    [Theory]
    [InlineData(10, 10)] [InlineData(18, 18)] [InlineData(11, 12)] [InlineData(11, 0)]
    public void AutomaticDeckMustBeWithinNativeRangeAndHaveItsOwnDirtyDeck(int selected, int dirty)
    {
        var body = Body(new JsonObject { ["auth_id"] = 1, ["deck_id"] = selected });
        if (dirty != 0) body["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(dirty, 101));
        Assert.Throws<ProtocolException>(() => ExpeditionBatchAcceptPolicy.Parse(body));
    }

    [Fact]
    public void OrdinaryDeckSaveStillRejectsAutomaticDeckIds() =>
        Assert.Throws<ProtocolException>(() => ExpeditionDeckPolicy.Parse(
            new JsonArray(ExpeditionDeckPolicyTests.Deck(11, 101))));

    [Fact]
    public void NativeRequestMapsAuthIdsToDedicatedDecksAndPreservesDirtyPatch()
    {
        var body = Body(new JsonObject { ["auth_id"] = 12, ["deck_id"] = 7,
            ["mercenary_info"] = null, ["original_mercenary_info"] = new JsonObject(), ["mercenary_use_info"] = null },
            new JsonObject { ["auth_id"] = 4, ["deck_id"] = 1 });
        body["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(7, 201));
        var parsed = ExpeditionBatchAcceptPolicy.Parse(body);
        Assert.Equal(new[] { new ExpeditionBatchAcceptSelection(4, 1), new(12, 7) }, parsed.Selections);
        Assert.Equal(7, Assert.Single(parsed.DeckUpdates).DeckId);
    }

    [Theory]
    [InlineData("{}")] [InlineData("{\"accept_info\":[],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":1,\"deck_id\":1}]}")]
    [InlineData("{\"acceept_info\":[{\"auth_id\":1,\"deck_id\":1}],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":\"1\",\"deck_id\":1}],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":2147483648,\"deck_id\":1}],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":-1,\"deck_id\":1}],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":1,\"deck_id\":8}],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":1,\"deck_id\":1},{\"auth_id\":1,\"deck_id\":2}],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":1,\"deck_id\":1},{\"auth_id\":2,\"deck_id\":1}],\"decks\":[]}")]
    [InlineData("{\"accept_info\":[{\"auth_id\":1,\"deck_id\":1,\"duration\":0}],\"decks\":[]}")]
    public void InvalidNativeInputsNeverReachStorage(string json) =>
        Assert.Throws<ProtocolException>(() => ExpeditionBatchAcceptPolicy.Parse(JsonNode.Parse(json)!.AsObject()));

    [Theory]
    [InlineData("mercenary_info")] [InlineData("original_mercenary_info")] [InlineData("mercenary_use_info")]
    public void IncompleteBorrowingIsNotSilentlyDiscarded(string field)
    {
        var body = Body(new JsonObject { ["auth_id"] = 1, ["deck_id"] = 1,
            [field] = new JsonObject { ["user_id"] = 12 } });
        Assert.Equal("invalid_expedition_mercenary", Assert.Throws<ProtocolException>(() =>
            ExpeditionBatchAcceptPolicy.Parse(body)).Code);
    }

    private static JsonObject Body(params JsonObject[] rows) => new()
        { ["accept_info"] = new JsonArray(rows), ["decks"] = new JsonArray() };

    private static ExpeditionRequestState State(int deckId, ExpeditionLifecycleStatus status) =>
        new(1, deckId, Guid.NewGuid(), "test", null, status, deckId, 0, 1, deckId, 0,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 0, 0, false,
            "[]", null, null, null);
}
