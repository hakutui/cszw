using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MercenaryBattleSelectionParserTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ParsesNativeZeroSentinelWithoutTreatingUploadedStatsAsOwnedState(bool originalEnabled)
    {
        var body = NativeEntry(originalEnabled);
        // Parse wire JSON, not just an in-process JsonValue<int> fixture.
        var wire = JsonNode.Parse(body.ToJsonString())!.AsObject();
        var before = wire.ToJsonString();
        var selection = MercenaryBattleSelectionParser.Parse(wire, 100_000_001);

        Assert.Equal(new MercenaryBattleSelection(6, 101, 100_000_002, 1, 123), selection);
        Assert.Equal(before, wire.ToJsonString());
        Assert.Equal(0, wire["unit_id"]!.GetValue<int>());
        Assert.Empty(wire["equipments"]!.AsArray());
        Assert.Equal(0, wire["mercenary"]!["mercenary_info"]!["total_power"]!.GetValue<int>());
    }

    [Fact]
    public void UploadedCurrentAndOriginalGrowthCannotChangeTheSelectedIdentity()
    {
        var body = NativeEntry(originalEnabled: true);
        var expected = MercenaryBattleSelectionParser.Parse(body, 100_000_001);
        body["mercenary"]!["mercenary_info"]!["level"] = int.MaxValue;
        body["mercenary"]!["mercenary_info"]!["total_power"] = int.MaxValue;
        body["mercenary"]!["mercenary_info"]!["equipments"] = new JsonArray(new JsonObject
        {
            ["equipment_id"] = 999999, ["level"] = 999999
        });
        body["mercenary"]!["original_mercenary_info"]!["level"] = 1;
        Assert.Equal(expected, MercenaryBattleSelectionParser.Parse(body, 100_000_001));
    }

    [Theory]
    [InlineData("outer_unit")]
    [InlineData("outer_equipment")]
    [InlineData("position_zero")]
    [InlineData("position_large")]
    [InlineData("null_guest")]
    [InlineData("self")]
    [InlineData("owner_string")]
    [InlineData("owner_overflow")]
    [InlineData("slot_zero")]
    [InlineData("slot_large")]
    [InlineData("auth_zero")]
    [InlineData("null_info")]
    [InlineData("unit_zero")]
    [InlineData("null_original")]
    [InlineData("different_original_unit")]
    [InlineData("unknown_guest_field")]
    [InlineData("unknown_outer_field")]
    [InlineData("missing_auth")]
    public void RejectsInvalidSelectionWithChineseBusinessError(string fault)
    {
        var body = NativeEntry(originalEnabled: false);
        var guest = body["mercenary"]!.AsObject();
        switch (fault)
        {
            case "outer_unit": body["unit_id"] = 101; break;
            case "outer_equipment": body["equipments"] = new JsonArray(new JsonObject { ["auth_id"] = 88 }); break;
            case "position_zero": body["pos"] = 0; break;
            case "position_large": body["pos"] = 10; break;
            case "null_guest": body["mercenary"] = null; break;
            case "self": guest["user_id"] = 100_000_001; break;
            case "owner_string": guest["user_id"] = "100000002"; break;
            case "owner_overflow": guest["user_id"] = 2147483648L; break;
            case "slot_zero": guest["mercenary_id"] = 0; break;
            case "slot_large": guest["mercenary_id"] = 4; break;
            case "auth_zero": guest["auth_id"] = 0; break;
            case "null_info": guest["mercenary_info"] = null; break;
            case "unit_zero": guest["mercenary_info"]!["unit_id"] = 0; break;
            case "null_original": guest["original_mercenary_info"] = null; break;
            case "different_original_unit": guest["original_mercenary_info"] = new JsonObject { ["unit_id"] = 201 }; break;
            case "unknown_guest_field": guest["reward"] = 999; break;
            case "unknown_outer_field": body["reward"] = 999; break;
            case "missing_auth": guest.Remove("auth_id"); break;
        }
        var error = Assert.Throws<ProtocolException>(() => MercenaryBattleSelectionParser.Parse(body, 100_000_001));
        Assert.Equal("invalid_battle_start_mercenary", error.Code);
        Assert.Contains("重新选择支援", error.Message);
        Assert.Equal(fault switch
        {
            "position_zero" or "position_large" => "guest_position",
            "self" or "owner_string" or "owner_overflow" => "guest_owner",
            "slot_zero" or "slot_large" => "guest_slot",
            "auth_zero" => "guest_auth",
            "null_info" or "unit_zero" => "guest_unit",
            "null_original" or "different_original_unit" => "guest_original",
            _ => "guest_native_shape"
        }, error.DiagnosticRule);
    }

    [Fact]
    public void InvalidBorrowerHasStaticDiagnosticRule() =>
        Assert.Equal("guest_borrower", Assert.Throws<ProtocolException>(() =>
            MercenaryBattleSelectionParser.Parse(NativeEntry(false), 0)).DiagnosticRule);

    private static JsonObject NativeEntry(bool originalEnabled)
    {
        var info = new JsonObject
        {
            ["total_power"] = 0, ["unit_id"] = 101, ["level"] = 50, ["unit_rank"] = 4,
            ["promotion_level"] = 2, ["is_view_promotion"] = 0, ["skill_level_sum"] = 16,
            ["skill_max_step"] = 3, ["synonym_max_hp"] = 0, ["synonym_attack"] = 0,
            ["skills"] = new JsonArray(new JsonObject { ["slot"] = 1, ["skill_id"] = 400010101, ["skill_level"] = 5 }),
            ["equipments"] = new JsonArray(new JsonObject
            {
                ["slot"] = 1, ["equipment_id"] = 11001, ["level"] = 1, ["extended_count"] = 0,
                ["additional_parameters"] = new JsonObject { ["max_hp"] = 0, ["attack"] = 0 },
                ["skills"] = new JsonArray()
            }),
            ["synonyms"] = new JsonArray()
        };
        var guest = new JsonObject
        {
            ["user_id"] = 100_000_002, ["mercenary_id"] = 1, ["auth_id"] = 123, ["mercenary_info"] = info
        };
        if (originalEnabled) guest["original_mercenary_info"] = info.DeepClone();
        return new JsonObject
        {
            ["pos"] = 6, ["unit_id"] = 0, ["equipments"] = new JsonArray(), ["mercenary"] = guest
        };
    }
}
