using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed record SpecializedGameplayEventEntry(
    GameplayMode Mode, int EventGroupId, int EventTopGroupId, int EventId,
    int ChapterId, string BackgroundImagePath, string BgmPath);

internal static class SpecializedGameplayEntryProjection
{
    private static readonly SpecializedGameplayEventEntry[] Entries =
        CatalogInput.Read<SpecializedGameplayEventEntry[]>("event-entry-points");

    internal static SpecializedGameplayEventEntry? FindByTopGroup(int eventTopGroupId) =>
        Entries.SingleOrDefault(entry => entry.EventTopGroupId == eventTopGroupId);

    internal static JsonArray BuildOpenedEventIds(
        RecoveredEventGroup? ordinaryEvent, GameplayPublicationOptions? publication,
        DateTimeOffset nowUtc, int? raidGroupId, int? totalWarGroupId)
    {
        var ids = new List<int>();
        if (ordinaryEvent is not null)
        {
            ids.Add(ordinaryEvent.RootEvent.EventId);
            ids.AddRange(ordinaryEvent.RelatedEvents.Select(entry => entry.EventId));
        }
        if (publication is not null)
            foreach (var entry in Entries)
                if (publication.IsPublished(entry.Mode, nowUtc) && entry.EventGroupId ==
                    (entry.Mode == GameplayMode.Raid ? raidGroupId : totalWarGroupId))
                    ids.Add(entry.EventId);
        return new JsonArray(ids.Distinct().Select(id =>
            (JsonNode?)JsonValue.Create(id.ToString(CultureInfo.InvariantCulture))).ToArray());
    }

    internal static JsonObject BuildHomeTotalWarInfo(int totalWarId, JsonObject top) => new()
    {
        ["is_event_phase_updated"] = top["totalwar_info"]!["is_event_phase_updated"]?.DeepClone() ?? JsonValue.Create(int.Parse(
            top["user_totalwar_status"]!["checked_event_phase"]!.GetValue<string>(), CultureInfo.InvariantCulture) <
            int.Parse(top["totalwar_info"]!["event_phase"]!.GetValue<string>(), CultureInfo.InvariantCulture) &&
            int.Parse(top["totalwar_info"]!["event_phase"]!.GetValue<string>(), CultureInfo.InvariantCulture) > 1 ? "1" : "0"),
        ["user_totalwar_stages"] = top["user_totalwar_stages"]!.DeepClone(),
        ["user_totalwar_stage_deck_infos"] = top["user_totalwar_stage_deck_infos"]!.DeepClone(),
        ["unchecked_user_totalwar_jackpot_results"] = top["unchecked_user_totalwar_jackpot_results"]?.DeepClone() ?? new JsonArray(),
        ["event_phases"] = new JsonArray(new JsonObject
        {
            ["totalwar_id"] = totalWarId.ToString(CultureInfo.InvariantCulture),
            ["event_phase"] = top["totalwar_info"]!["event_phase"]!.DeepClone()
        })
    };

    internal static void ApplyCommonFields(JsonObject body, JsonObject? raid, JsonObject? totalWar)
    {
        if (raid is not null)
            foreach (var key in new[] { "user_raid_status", "user_raid_kaleidoscope", "user_raid_pieces", "achieved_max_level" })
                body[key] = raid[key]!.DeepClone();
        if (raid?["unchecked_user_raid_jackpot_results"] is { } raidJackpotResults)
            body["unchecked_user_raid_jackpot_results"] = raidJackpotResults.DeepClone();
        if (totalWar is not null)
            foreach (var key in new[] { "user_totalwar_status", "user_totalwar_kaleidoscope",
                "user_totalwar_pieces", "user_totalwar_stages", "user_totalwar_stage_deck_infos" })
                body[key] = totalWar[key]!.DeepClone();
    }

    internal static void RequirePublished(
        GameplayPublicationOptions publication, GameplayMode mode, DateTimeOffset nowUtc)
    {
        if (!publication.IsPublished(mode, nowUtc))
            throw new ProtocolException("gameplay_not_published", "This gameplay mode is not published.");
    }
}
