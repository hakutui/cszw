using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PresentboxCountdownProjectionTests
{
    [Theory]
    [InlineData(2020, 7 * 24 * 60 * 60)]
    [InlineData(2020, 24 * 60 * 60)]
    [InlineData(2020, 60)]
    [InlineData(2020, 0)]
    [InlineData(2020, -1)]
    [InlineData(2026, 7 * 24 * 60 * 60)]
    [InlineData(2032, 7 * 24 * 60 * 60)]
    public void CountdownPreservesActualRemainingLifetimeAndReceiveCursor(
        int protocolYear, int remainingSeconds)
    {
        var now = new DateTimeOffset(2026, 11, 3, 1, 20, 0, TimeSpan.Zero);
        var protocolNow = new DateTimeOffset(protocolYear, 10, 19, 10, 20, 0, TimeSpan.FromHours(9));
        var item = new PresentboxItem(123, 456, "gift", "event_login", 1,
            2001, 1001, 10, "活动特别登录奖励", now.AddHours(-1),
            now.AddSeconds(remainingSeconds), null);
        var page = new PresentboxPage([item], 1);

        var body = PresentboxProtocolProjection.BuildList(page, now, protocolNow);
        var listed = Assert.Single(body["user_presents"]!.AsArray())!;

        Assert.True(PresentboxPolicy.TryParseProtocolTime(
            listed["expire_time"]!.GetValue<string>(), out var expiry));
        Assert.Equal(TimeSpan.FromSeconds(remainingSeconds), expiry - protocolNow);
        Assert.Equal(PresentboxPolicy.FormatProtocolTime(item.PostedAtUtc),
            listed["posted_time"]!.GetValue<string>());
        Assert.Equal("123", listed["slot_id"]!.GetValue<string>());
        Assert.Equal("10", listed["any_num"]!.GetValue<string>());
        Assert.Equal(item.Message, listed["message"]!.GetValue<string>());
        Assert.Equal("1", body["user_presents_num"]!.GetValue<string>());
        Assert.Same(item, Assert.Single(page.Items));
        Assert.Equal(now.AddSeconds(remainingSeconds), item.ExpiresAtUtc);
    }

    [Fact]
    public void ChangingHistoricalClockOrRefreshingDoesNotRenewTheGift()
    {
        var now = new DateTimeOffset(2026, 11, 3, 1, 20, 0, TimeSpan.Zero);
        var item = new PresentboxItem(123, 456, "gift", "event_login", 1,
            2001, 1001, 10, "活动特别登录奖励", now.AddDays(-6), now.AddDays(1), null);
        var page = new PresentboxPage([item], 1);
        foreach (var protocolYear in new[] { 2020, 2022, 2032 })
        {
            var protocolNow = new DateTimeOffset(protocolYear, 10, 19, 10, 20, 0, TimeSpan.FromHours(9));
            var body = PresentboxProtocolProjection.BuildList(page, now.AddHours(2), protocolNow);
            var listed = Assert.Single(body["user_presents"]!.AsArray())!;
            Assert.True(PresentboxPolicy.TryParseProtocolTime(
                listed["expire_time"]!.GetValue<string>(), out var expiry));
            Assert.Equal(TimeSpan.FromHours(22), expiry - protocolNow);
            Assert.Equal(now.AddDays(1), item.ExpiresAtUtc);
        }
    }
}
