using System.Reflection;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GameplayMercenaryDiagnosticTests
{
    [Theory]
    [InlineData("shape", "raid_guest_use_shape")]
    [InlineData("count", "raid_guest_use_count")]
    [InlineData("missing", "raid_guest_use_missing_guest")]
    [InlineData("identity", "raid_guest_use_identity")]
    [InlineData("position", "raid_guest_use_position")]
    public void RaidUseRejectionHasStaticRuleAndPreservesBusinessError(string fault, string rule)
    {
        var decks = Decks();
        var use = new JsonObject { ["user_id"] = 2, ["mercenary_id"] = 1, ["auth_id"] = 123, ["pos"] = 6 };
        var body = new JsonObject { ["mercenary_use_info"] = use };
        switch (fault)
        {
            case "shape": body["mercenary_use_info"] = new JsonArray(); break;
            case "count": use.Remove("auth_id"); break;
            case "missing": decks[0]!["positions"] = new JsonArray(); break;
            case "identity": use["auth_id"] = 124; break;
            case "position": use["pos"] = 5; break;
        }
        AssertRule(rule, () => Invoke("ValidateRaidGuestUse", body, decks, 1));
    }

    [Theory]
    [InlineData("snapshot", "raid_guest_nested_snapshot")]
    [InlineData("position", "raid_guest_nested_position")]
    [InlineData("identity", "raid_guest_nested_identity")]
    [InlineData("unit", "raid_guest_nested_unit")]
    public void RaidNestedRejectionIdentifiesSnapshotPositionAndIdentity(string fault, string rule)
    {
        var frozen = Decks();
        var incoming = Decks();
        var position = incoming[0]!["positions"]![0]!;
        switch (fault)
        {
            case "snapshot": incoming[0]!["deck_id"] = 2; break;
            case "position": position["pos"] = 5; break;
            case "identity": position["mercenary"]!["auth_id"] = 124; break;
            case "unit": position["mercenary"]!["mercenary_info"]!["unit_id"] = 102; break;
        }
        AssertRule(rule, () => Invoke("ValidateRaidGuestUse", new JsonObject { ["decks"] = incoming }, frozen, 1));
    }

    [Fact]
    public void MatchingRaidUseAndNestedSnapshotAreAcceptedWithoutMutation()
    {
        var decks = Decks();
        var body = new JsonObject
        {
            ["decks"] = decks.DeepClone(),
            ["mercenary_use_info"] = new JsonObject
            {
                ["user_id"] = "2", ["mercenary_id"] = "1", ["auth_id"] = "123", ["pos"] = "6"
            }
        };
        var before = body.ToJsonString();
        var frozenBefore = decks.ToJsonString();
        Invoke("ValidateRaidGuestUse", body, decks, 1);
        Assert.Equal(before, body.ToJsonString());
        Assert.Equal(frozenBefore, decks.ToJsonString());
    }

    [Fact]
    public void MultipleRequestedGuestsAreStillRejected()
    {
        var decks = Decks(frozen: false);
        var second = Decks(frozen: false)[0]!.DeepClone();
        second["deck_id"] = 2;
        decks.Add(second);
        AssertRule("guest_request_count", () => Invoke("RequestMercenaries",
            "raid_battle_start", new JsonObject { ["decks"] = decks }, 1L));
    }

    [Fact]
    public void SplitShapeAndConflictingIdentityRetainRejectionRules()
    {
        AssertRule("guest_split_shape", () => GameplayMercenarySelection.Split(
            new JsonObject { ["mercenary_use_info"] = new JsonObject() }, 1));
        var body = new JsonObject
        {
            ["mercenary_use_info"] = new JsonObject
            {
                ["user_id"] = 2, ["mercenary_id"] = 1, ["auth_id"] = 124, ["pos"] = 6
            },
            ["mercenary_info"] = new JsonObject { ["unit_id"] = 101 }
        };
        AssertRule("guest_split_identity", () => GameplayMercenarySelection.Reconcile(
            body, Decks(frozen: false)[0]!["positions"]!.AsArray(), 1));
    }

    [Theory]
    [InlineData("owned_unit", "guest_owned_unit", false)]
    [InlineData("owned_count", "guest_owned_count", false)]
    [InlineData("position", "guest_position_duplicate", false)]
    [InlineData("owned_count", "guest_owned_count", true)]
    public async Task NormalizationRejectsTheSameInvalidGuestPartyBeforeDatabaseAccess(string fault, string rule,
        bool allowRaidRuinExplorationEquipment)
    {
        var decks = Decks(frozen: false);
        var positions = decks[0]!["positions"]!.AsArray();
        if (fault == "owned_count")
            foreach (var pos in new[] { 1, 2, 3, 4, 5, 7 }) positions.Add(Owned(pos, 200 + pos));
        else positions.Add(Owned(fault == "position" ? 6 : 1, fault == "owned_unit" ? 101 : 201));
        using var services = new ServiceCollection().BuildServiceProvider();
        var flow = new SpecializedGameplayFlowService(new ConfigurationBuilder().Build(), null!, null!, services);
        var method = typeof(SpecializedGameplayFlowService).GetMethod("NormalizeBattleDecksAsync",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        var error = await Assert.ThrowsAsync<ProtocolException>(() => (Task<JsonArray>)method.Invoke(flow,
            [null, null, 1L, decks, DateTimeOffset.UnixEpoch, CancellationToken.None, false,
                allowRaidRuinExplorationEquipment])!);
        Assert.Equal("invalid_battle_start_mercenary", error.Code);
        Assert.Equal("支援角色选择已失效，请重新选择支援。", error.Message);
        Assert.Equal(rule, error.DiagnosticRule);
    }

    private static JsonObject Owned(int position, int unit) => new()
    {
        ["pos"] = position, ["unit_id"] = unit, ["equipments"] = new JsonArray()
    };

    private static JsonArray Decks(bool frozen = true)
    {
        var decks = new JsonArray(new JsonObject
        {
            ["deck_id"] = 1,
            ["positions"] = new JsonArray(new JsonObject
            {
                ["pos"] = 6, ["unit_id"] = 0, ["equipments"] = new JsonArray(),
                ["mercenary"] = new JsonObject
                {
                    ["user_id"] = 2, ["mercenary_id"] = 1, ["auth_id"] = 123, ["pos"] = 6,
                    ["mercenary_info"] = new JsonObject { ["unit_id"] = 101 }
                }
            })
        });
        if (!frozen) decks[0]!["positions"]![0]!["mercenary"]!.AsObject().Remove("pos");
        return decks;
    }

    private static void Invoke(string method, params object[] arguments) =>
        typeof(SpecializedGameplayFlowService).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, arguments);

    private static void AssertRule(string rule, Action action)
    {
        ProtocolException error;
        try { action(); throw new Xunit.Sdk.XunitException("Expected support rejection."); }
        catch (TargetInvocationException wrapped) { error = Assert.IsType<ProtocolException>(wrapped.InnerException); }
        catch (ProtocolException direct) { error = direct; }
        Assert.Equal("invalid_battle_start_mercenary", error.Code);
        Assert.Equal("支援角色选择已失效，请重新选择支援。", error.Message);
        Assert.Equal(rule, error.DiagnosticRule);
    }
}
