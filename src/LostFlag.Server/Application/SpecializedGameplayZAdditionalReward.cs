using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private void ApplyRaidSkillReward(int raidId, int level, JsonObject phase, JsonObject deck)
    {
        if (phase["skill_reward_applied"]?.GetValue<bool>() == true ||
            BattleMechanismSnapshot.Read(deck)?.AdditionalRewardSlot != true) return;
        var extra = raidCatalog.RollDrops(raidId, level, Number(phase, "phase_no"),
            RandomNumberGenerator.GetInt32, numberOfRolls: 1);
        var reward = new JsonObject
        {
            ["generators"] = new JsonArray(extra.PieceGeneratorIds.Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()),
            ["pieces"] = new JsonArray()
        };
        FreezeRaidPieces(reward);
        phase["skill_asset_start"] = phase["assets"]!.AsArray().Count;
        phase["skill_generator_start"] = phase["generators"]!.AsArray().Count;
        foreach (var asset in extra.Assets) phase["assets"]!.AsArray().Add(new JsonObject
            { ["type"] = asset.AssortmentType, ["id"] = asset.AssetId, ["num"] = asset.Delta });
        foreach (var key in new[] { "generators", "pieces" })
            foreach (var row in reward[key]!.AsArray()) phase[key]!.AsArray().Add(row!.DeepClone());
        phase["skill_reward_applied"] = true;
    }

}
