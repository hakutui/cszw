using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventAndMercenaryOptionsTests
{
    [Fact]
    public void EventScheduleKeepsOnlyOneActiveAndOrdersFutureDefinitions()
    {
        var now = new DateTimeOffset(2026, 4, 23, 13, 59, 59, TimeSpan.FromHours(9));
        var options = new EventOptions
        {
            EnablePublishedEvents = true,
            Definitions =
            [
                Definition(3, "third", now.AddDays(10), now.AddDays(20)),
                Definition(1, "active", now.AddDays(-10), now.AddDays(1)),
                Definition(2, "second", now.AddDays(2), now.AddDays(9))
            ]
        };

        Assert.True(options.HasValidDefinitions());
        Assert.True(options.HasUniqueDefinitionIds());
        Assert.True(options.HasUniqueTopGroupIds());
        Assert.True(options.HasNonOverlappingEnabledWindows());
        Assert.Equal(1, options.GetActiveEvent(now)!.EventGroupId);
        Assert.Equal(
            [2, 3],
            options.GetUpcomingEvents(now).Select(definition => definition.EventGroupId));
    }

    [Fact]
    public void EventScheduleRejectsOverlappingEnabledWindows()
    {
        var start = new DateTimeOffset(2026, 4, 23, 0, 0, 0, TimeSpan.Zero);
        var options = new EventOptions
        {
            EnablePublishedEvents = true,
            Definitions =
            [
                Definition(1, "first", start, start.AddDays(3)),
                Definition(2, "overlap", start.AddDays(2), start.AddDays(4))
            ]
        };

        Assert.False(options.HasNonOverlappingEnabledWindows());
    }

    [Fact]
    public void EventScheduleTreatsEndAsExclusiveAndAllowsDisabledOverlap()
    {
        var start = new DateTimeOffset(2026, 4, 23, 0, 0, 0, TimeSpan.Zero);
        var options = new EventOptions
        {
            EnablePublishedEvents = true,
            Definitions =
            [
                Definition(1, "first", start, start.AddDays(3)),
                Definition(2, "second", start.AddDays(3), start.AddDays(6)),
                new EventDefinition
                {
                    EventTopGroupId = 3,
                    EventGroupId = 3,
                    Key = "disabled-overlap",
                    Template = "StoryPoint",
                    StartsAt = start.AddDays(1),
                    EndsAt = start.AddDays(4),
                    Enabled = false
                }
            ]
        };

        Assert.True(options.HasNonOverlappingEnabledWindows());
        Assert.Equal(1, options.GetActiveEvent(start.AddDays(2))!.EventGroupId);
        Assert.Equal(2, options.GetActiveEvent(start.AddDays(3))!.EventGroupId);
        Assert.True(options.HasUniqueTopGroupIds());
    }

    [Fact]
    public void EventDefinitionsRejectNonpositiveOrDuplicatePublishedEpisodeIds()
    {
        var start = new DateTimeOffset(2026, 4, 23, 0, 0, 0, TimeSpan.Zero);
        var options = new EventOptions
        {
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = 1,
                    EventGroupId = 1,
                    Key = "invalid",
                    Template = "StoryPoint",
                    StartsAt = start,
                    EndsAt = start.AddDays(1),
                    PublishedEpisodeIds = [30010001, 30010001, 0]
                }
            ]
        };

        Assert.False(options.HasValidDefinitions());
    }

    [Fact]
    public void ExhibitionStagePublicationUsesAnIndependentAllowList()
    {
        var start = new DateTimeOffset(2026, 4, 23, 0, 0, 0, TimeSpan.Zero);
        var options = new EventOptions
        {
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = 101,
                    EventGroupId = 1,
                    Key = "story-event",
                    Template = "StoryEvent",
                    StartsAt = start,
                    EndsAt = start.AddDays(1),
                    PublishedStageIds = [5001101],
                    PublishedExhibitionStageIds = [300001],
                    PublishedEpisodeIds = [30010001, 30010002]
                }
            ]
        };

        Assert.True(options.HasValidDefinitions());
        Assert.Equal([5001101], options.Definitions[0].PublishedStageIds);
        Assert.Equal([300001], options.Definitions[0].PublishedExhibitionStageIds);
    }

    [Fact]
    public void EventDefinitionsRejectNonpositiveOrDuplicatePublishedExhibitionStageIds()
    {
        var start = new DateTimeOffset(2026, 4, 23, 0, 0, 0, TimeSpan.Zero);
        var options = new EventOptions
        {
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = 1,
                    EventGroupId = 1,
                    Key = "invalid-exhibition",
                    Template = "StoryEvent",
                    StartsAt = start,
                    EndsAt = start.AddDays(1),
                    PublishedExhibitionStageIds = [300001, 300001, 0]
                }
            ]
        };

        Assert.False(options.HasValidDefinitions());
    }

    [Fact]
    public void DisabledDefinitionsDoNotPublishStoryEpisodes()
    {
        var options = new EventOptions
        {
            EnablePublishedEvents = true,
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = 101,
                    EventGroupId = 1,
                    Key = "disabled",
                    Template = "StoryEvent",
                    StartsAt = DateTimeOffset.UtcNow.AddDays(-1),
                    EndsAt = DateTimeOffset.UtcNow.AddDays(1),
                    Enabled = false,
                    PublishedEpisodeIds = [30010001]
                }
            ]
        };

        Assert.Empty(options.GetPublishedEpisodeIds());
    }

    [Fact]
    public void FourthRedWhiteEventCanBecomeActive()
    {
        var now = DateTimeOffset.UtcNow;
        var options = new EventOptions
        {
            EnablePublishedEvents = true,
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = 401,
                    EventGroupId = 4,
                    Key = "archived-duplicate",
                    Template = "StageAndConquest",
                    StartsAt = now.AddDays(-1),
                    EndsAt = now.AddDays(1),
                    Enabled = true,
                    PublishedEpisodeIds = []
                }
            ]
        };

        Assert.True(options.HasValidDefinitions());
        Assert.Equal(4, options.GetActiveEvent(now)!.EventGroupId);
        Assert.Empty(options.GetPublishedEpisodeIds());
    }

    [Fact]
    public void FixedNpcResponseUsesNativeMercenaryFields()
    {
        var options = new MercenaryOptions { EnableFixedNpc = true };
        var response = options.BuildResponse();

        Assert.True(options.HasValidFixedNpc());
        Assert.Equal("900000001", response["user_id"]!.GetValue<string>());
        Assert.Equal("900000001", response["mercenary_id"]!.GetValue<string>());
        Assert.Equal("101", response["unit_id"]!.GetValue<string>());
        Assert.Equal("0", response["equipment_auth_id_4"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, true)]
    public void FixedNpcActivityGateAllowsOnlyPublishableEventGroups(
        int eventGroupId,
        bool expected)
    {
        var options = new MercenaryOptions
        {
            EnableFixedNpc = true,
            RequireActivePublishedEvent = true
        };

        Assert.Equal(
            expected,
            options.IsFixedNpcAvailableFor(new EventDefinition
            {
                EventGroupId = eventGroupId
            }));
    }

    private static EventDefinition Definition(
        int eventGroupId,
        string key,
        DateTimeOffset startsAt,
        DateTimeOffset endsAt) =>
        new()
        {
            EventTopGroupId = eventGroupId,
            EventGroupId = eventGroupId,
            Key = key,
            Template = "StoryPoint",
            StartsAt = startsAt,
            EndsAt = endsAt
        };
}
