using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedGameplayEntryProjectionTests
{
    [Fact]
    public void OrdinaryRootAndRelatedEventIdsSurviveSpecializedPublication()
    {
        using var factory = new LostFlagFactory();
        var group = factory.Services.GetRequiredService<RecoveredEventCatalog>().Groups.First();
        var expected = new[] { group.RootEvent.EventId }.Concat(group.RelatedEvents.Select(entry => entry.EventId))
            .Distinct().Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(expected, SpecializedGameplayEntryProjection.BuildOpenedEventIds(
            group, null, DateTimeOffset.UtcNow, null, null).Select(id => id!.GetValue<string>()));
    }

    [Fact]
    public void OpenedEventIdsSelectThePublishedNativeGroupsAndClearAtTheEndBoundary()
    {
        var start = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero);
        var publication = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = start, EndsAtUtc = start.AddMonths(1),
            EnableRaid = true, EnableTotalWar = true
        };
        Assert.Empty(SpecializedGameplayEntryProjection.BuildOpenedEventIds(
            null, publication, start.AddTicks(-1), 94, 82));
        Assert.Equal(new[] { "941", "821" }, SpecializedGameplayEntryProjection.BuildOpenedEventIds(
            null, publication, start, 94, 82).Select(id => id!.GetValue<string>()));
        Assert.Equal(new[] { "161", "701" }, SpecializedGameplayEntryProjection.BuildOpenedEventIds(
            null, publication, start, 16, 70).Select(id => id!.GetValue<string>()));
        publication.EnableRaid = false;
        Assert.Equal("821", Assert.Single(SpecializedGameplayEntryProjection.BuildOpenedEventIds(
            null, publication, start, 94, 82))!.GetValue<string>());
        Assert.Empty(SpecializedGameplayEntryProjection.BuildOpenedEventIds(
            null, publication, publication.EndsAtUtc, 94, 82));
    }

    [Fact]
    public void TotalWarPhasesOpenOnPublicationDaysOneEightAndFifteen()
    {
        var start = new DateTimeOffset(2026, 10, 6, 8, 0, 0, TimeSpan.Zero);
        var publication = new GameplayPublicationOptions { EnforceWindow = true, StartsAtUtc = start };
        Assert.Equal(1, publication.TotalWarPhase(start));
        Assert.Equal(1, publication.TotalWarPhase(start.AddDays(7).AddTicks(-1)));
        Assert.Equal(2, publication.TotalWarPhase(start.AddDays(7)));
        Assert.Equal(2, publication.TotalWarPhase(start.AddDays(14).AddTicks(-1)));
        Assert.Equal(3, publication.TotalWarPhase(start.AddDays(14)));
        Assert.Equal(start.AddDays(14), publication.TotalWarPhaseStartsAt(3));
        Assert.Equal(1, new GameplayPublicationOptions().TotalWarPhase(start));
    }

    [Theory]
    [InlineData(9401, GameplayMode.Raid, 94, 941, "Background/700000161/bg_700000161.png", "8001")]
    [InlineData(8201, GameplayMode.TotalWar, 82, 821, "Background/900000821/bg_900000821.png", "8010")]
    [InlineData(1601, GameplayMode.Raid, 16, 161, "Background/600000160/bg_600000160.png", "8001")]
    [InlineData(7001, GameplayMode.TotalWar, 70, 701, "Background/900000701/bg_900000701.png", "3030")]
    public void NativeEventTopIdsResolveRecoveredGroupsAndResources(
        int topId, GameplayMode mode, int groupId, int eventId, string background, string bgm)
    {
        var entry = Assert.IsType<SpecializedGameplayEventEntry>(
            SpecializedGameplayEntryProjection.FindByTopGroup(topId));
        Assert.Equal(mode, entry.Mode);
        Assert.Equal(groupId, entry.EventGroupId);
        Assert.Equal(eventId, entry.EventId);
        Assert.Equal(background, entry.BackgroundImagePath);
        Assert.Equal(bgm, entry.BgmPath);
        Assert.Null(SpecializedGameplayEntryProjection.FindByTopGroup(groupId));
    }

    [Fact]
    public void NativeEntryRequiresPublicationIncludingExclusiveEndBoundary()
    {
        var start = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero);
        var publication = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = start, EndsAtUtc = start.AddMonths(1), EnableRaid = true
        };
        SpecializedGameplayEntryProjection.RequirePublished(publication, GameplayMode.Raid, start);
        Assert.Throws<ProtocolException>(() => SpecializedGameplayEntryProjection.RequirePublished(
            publication, GameplayMode.Raid, start.AddMonths(1)));
        Assert.Throws<ProtocolException>(() => SpecializedGameplayEntryProjection.RequirePublished(
            publication, GameplayMode.TotalWar, start));
        Assert.Throws<ProtocolException>(() => SpecializedGameplayEntryProjection.RequirePublished(
            new GameplayPublicationOptions { EnableRaid = true }, GameplayMode.Raid, start));
    }

    [Fact]
    public void HomeUsesUserTotalWarInfoDtoAndPreservesStoredStageRows()
    {
        var top = JsonNode.Parse("""
            {"totalwar_info":{"event_phase":"2","ranking_info":{}},
             "user_totalwar_status":{"checked_event_phase":"1"},
             "user_totalwar_stages":[{"totalwar_id":"5","event_phase":"2","stage_id":"45","status":"1"}],
             "user_totalwar_stage_deck_infos":[{"totalwar_id":"5","stage_id":"45","deck_id":"1"}]}
            """)!.AsObject();
        var home = SpecializedGameplayEntryProjection.BuildHomeTotalWarInfo(5, top);
        Assert.Equal("1", home["is_event_phase_updated"]!.GetValue<string>());
        Assert.Equal("2", home["event_phases"]![0]!["event_phase"]!.GetValue<string>());
        Assert.Equal("5", home["event_phases"]![0]!["totalwar_id"]!.GetValue<string>());
        Assert.Null(home["ranking_info"]);
        Assert.Null(home["event_phase"]);
        Assert.True(JsonNode.DeepEquals(top["user_totalwar_stages"], home["user_totalwar_stages"]));
        Assert.True(JsonNode.DeepEquals(top["user_totalwar_stage_deck_infos"], home["user_totalwar_stage_deck_infos"]));
        top["user_totalwar_stages"]![0]!["status"] = "2";
        Assert.Equal("1", home["user_totalwar_stages"]![0]!["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(0, 1, null, "0")]
    [InlineData(0, 2, null, "1")]
    [InlineData(2, 2, null, "0")]
    [InlineData(3, 2, null, "0")]
    [InlineData(2, 2, "1", "1")]
    public void InitialOpeningIsNotAnAdvanceAndDeliveredNoticeSurvivesCursorAcknowledgement(
        int seen, int phase, string? delivered, string expected)
    {
        var top = new JsonObject
        {
            ["totalwar_info"] = new JsonObject { ["event_phase"] = phase.ToString() },
            ["user_totalwar_status"] = new JsonObject { ["checked_event_phase"] = seen.ToString() },
            ["user_totalwar_stages"] = new JsonArray(), ["user_totalwar_stage_deck_infos"] = new JsonArray()
        };
        if (delivered is not null) top["totalwar_info"]!["is_event_phase_updated"] = delivered;
        Assert.Equal(expected, SpecializedGameplayEntryProjection.BuildHomeTotalWarInfo(1, top)["is_event_phase_updated"]!.ToString());
    }
}
