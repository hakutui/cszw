using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionNativeWindowTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ClaimAfterEarlierSlotsDisappearSelectsTheDisplayedAuthId(bool permanent)
    {
        var now = DateTimeOffset.UtcNow;
        var player = new PlayerRecord(1208, "offline", "offline", "offline", "", "", "", true, 1, now, 0, false, []);
        // Production incident: slots 2/3/4 were claimed, while slot5 remains.
        var states = new[] { State(5, 5), State(6, 0), State(7, 0) };
        var response = ExpeditionEndpoints.BuildVisibleRequestsForStartup(player, states, permanent, now, now);
        foreach (var row in response)
        {
            var index = int.Parse(row!["position"]!.GetValue<string>()) - 1;
            Assert.Same(row, response[index]);
        }
        var waiting = Assert.Single(response, row => row!["auth_id"]!.GetValue<string>() == "1000008001")!;
        Assert.Equal("1000008001", response[int.Parse(waiting["position"]!.GetValue<string>()) - 1]!["auth_id"]!.GetValue<string>());
        Assert.Equal(new[] { 5, 6, 7 }, states.Select(state => state.Position));

        ExpeditionRequestState State(int position, int deck) => new(player.UserId, position == 5 ? 1000008001 : 1000008000 + position,
            Guid.NewGuid(), "v1", null, deck > 0 ? ExpeditionLifecycleStatus.Claimable : ExpeditionLifecycleStatus.Before,
            position, 0, 10, deck, 388, now.AddDays(1), now.AddHours(-4), now.AddHours(-1),
            10800, 0, false, "[]", null, null, null);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, -150)]
    [InlineData(false, -150)]
    public void UndispatchedOffersDoNotEnterNativeRepatriationNotifications(bool permanent, int clockOffsetDays)
    {
        var now = new DateTimeOffset(2026, 10, 14, 9, 30, 0, TimeSpan.Zero);
        var compatibilityNow = now.AddDays(clockOffsetDays).ToOffset(TimeSpan.FromHours(9));
        var player = new PlayerRecord(273, "offline", "offline", "offline", "", "", "", true, 1, now, 0, false, []);
        var states = new[]
        {
            State(2, ExpeditionLifecycleStatus.Before, 0, now.AddHours(3)),
            State(3, ExpeditionLifecycleStatus.Before, 0, now.AddHours(2)),
            State(4, ExpeditionLifecycleStatus.Discarded, 0, now.AddHours(1)),
            State(5, ExpeditionLifecycleStatus.Running, 1, now.AddHours(3)),
            State(6, ExpeditionLifecycleStatus.Claimable, 2, now.AddMinutes(-10)),
            State(7, ExpeditionLifecycleStatus.Claimed, 3, now.AddHours(-1))
        };
        var response = ExpeditionEndpoints.BuildVisibleRequestsForStartup(player, states, permanent, now, compatibilityNow);

        // Shipped 1.8.5 SaveRepatriation filters only future end_time, then adds
        // deck_id to a dictionary. Two future offers otherwise add the same "0".
        var notifications = new Dictionary<string, string>();
        foreach (var row in response)
        {
            var end = ParseTime(row!["end_time"]!.GetValue<string>());
            if (end > compatibilityNow.DateTime)
                notifications.Add(row["deck_id"]!.GetValue<string>(), row["end_time"]!.GetValue<string>());
            if (row["status"]!.GetValue<string>() is "20" or "40")
                Assert.True(end < compatibilityNow.DateTime);
        }
        Assert.Equal("1", Assert.Single(notifications).Key);
        Assert.Equal(compatibilityNow.AddHours(3).DateTime, ParseTime(notifications["1"]));
        Assert.Equal(response.Count, response.Select(r => r!["position"]!.GetValue<string>()).Distinct().Count());
        Assert.All(response, r => Assert.InRange(int.Parse(r!["position"]!.GetValue<string>()), 1, 7));
        foreach (var state in states)
        {
            var row = Assert.Single(response, r => r!["auth_id"]!.GetValue<string>() == state.AuthId.ToString())!;
            Assert.Equal(compatibilityNow.AddDays(1).DateTime, ParseTime(row["order_available_time"]!.GetValue<string>()));
            var guestEnd = ParseTime(row["mercenary"]!["end_time"]!.GetValue<string>());
            Assert.Equal(ParseTime(row["end_time"]!.GetValue<string>()), guestEnd);
        }
        Assert.Equal(now.AddHours(3), states[0].EndAtUtc);

        ExpeditionRequestState State(int position, ExpeditionLifecycleStatus status, int deck, DateTimeOffset end) =>
            new(player.UserId, 1_000_000_000 + position, Guid.NewGuid(), "expedition-permanent/v1", null,
                status, position, 0, 1, deck, 0, now.AddDays(1), now, end,
                10800, 0, false, "[]", null, null, null,
                MercenaryJson: new JsonObject { ["end_time"] = "obsolete" }.ToJsonString());
        static DateTime ParseTime(string value) => DateTime.ParseExact(value, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CompletionWithQueuedDrawingsCanBeAppliedToTheNativeSevenSlotArray(bool permanent)
    {
        var now = new DateTimeOffset(2026, 10, 3, 9, 30, 0, TimeSpan.Zero);
        var player = new PlayerRecord(273, "offline", "offline", "offline", "", "", "", true, 1, now, 0, false, []);
        var states = Enumerable.Range(2, 18).Select(position => new ExpeditionRequestState(
            player.UserId, 1_000_000_000 + position, Guid.NewGuid(), "expedition-permanent/v1", null,
            position == 8 ? ExpeditionLifecycleStatus.Claimable : ExpeditionLifecycleStatus.Before,
            position, 0, 1, position == 8 ? 1 : 0, 0, now.AddDays(1), now.AddHours(-3), now,
            10800, 0, false, "[]", null, null, null)).ToArray();
        var response = ExpeditionEndpoints.BuildVisibleRequestsForStartup(player, states, permanent, now, now);

        // Conquest.Controller.applyRequest does this on every Update. An illegal
        // response position must fail this test just as it fails the native array write.
        var slots = new long?[7];
        foreach (var row in response)
        {
            var index = int.Parse(row!["position"]!.GetValue<string>(), CultureInfo.InvariantCulture) - 1;
            Assert.Null(slots[index]);
            slots[index] = long.Parse(row["auth_id"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        }
        Assert.Equal(7, response.Count);
        var completed = Assert.Single(response, row => row!["auth_id"]!.GetValue<string>() == "1000000008")!;
        Assert.Equal("30", completed["status"]!.GetValue<string>());
        Assert.Equal("0", completed["is_expired"]!.GetValue<string>());
        Assert.Equal(8, states[6].Position);
        Assert.Equal(19, states[^1].Position);
    }
}
