using LostFlag.Server.Storage;
using System.Text.Json.Nodes;
using Xunit;
namespace LostFlag.Server.Tests;

public sealed class PresentboxRetentionTests
{
    [Fact]
    public async Task CapDropsOnlyOverflowAndReplayNeverResurrectsOrRenotifies()
    {
        var store=new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());var now=DateTimeOffset.UtcNow;
        for(int i=0;i<9999;i++) await store.DeliverAsync(Delivery(123,"fill-"+i,now),default);
        var command=Delivery(123,"lost",now) with {Amount=27};
        var lost=await store.DeliverAsync(command,default);
        Assert.Equal("capacity",lost.Item!.LossReason);Assert.Equal(9999,await store.CountPendingAsync(123,now,default));
        Assert.Equal(27,Assert.Single(await store.ListLossNoticesAsync(123,now,default)).Items["1002:0"]);
        Assert.Empty(await store.ListLossNoticesAsync(124,now,default));
        var notice=Assert.Single(await store.ListLossNoticesAsync(123,now,default));
        await store.MarkLossNoticeReadAsync(123,notice.Id,notice.UpdatedAtUtc,now,default);
        Assert.Empty(await store.ListUnreadLossNoticeIdsAsync(123,now,default));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.DeliverAsync(Delivery(123,"audit-fail",now) with { AuditAction="test",AuditReason="test" },default));
        Assert.Equal(27,Assert.Single(await store.ListLossNoticesAsync(123,now,default)).Items["1002:0"]);
        Assert.Empty(await store.ListUnreadLossNoticeIdsAsync(123,now,default));
        var page=await store.ListAsync(123,0,true,"stable",now,default);
        await store.ReceiveAsync(new(123,[page.Items[0].SlotId],now,now,"receive-one","one"),default);
        var replay=await store.DeliverAsync(command,default);Assert.Equal(PresentboxDeliveryStatus.Replayed,replay.Status);
        Assert.Equal("capacity",replay.Item!.LossReason);Assert.Equal(9998,await store.CountPendingAsync(123,now,default));
        Assert.Equal(27,Assert.Single(await store.ListLossNoticesAsync(123,now,default)).Items["1002:0"]);
        var receipt=await store.ReceiveAsync(new(123,[lost.Item.SlotId],now,now,"lost-claim","lost"),default);
        Assert.Empty(JsonNode.Parse(receipt.ResponseJson!)!["received_slots"]!.AsArray());
        Assert.Null((await store.DeliverAsync(Delivery(123,"new",now),default)).Item!.LossReason);
        await store.DeliverAsync(Delivery(123,"another-loss",now),default);
        await store.MarkLossNoticeReadAsync(123,notice.Id,notice.UpdatedAtUtc,now,default);
        Assert.Equal(notice.Id,Assert.Single(await store.ListUnreadLossNoticeIdsAsync(123,now,default)));
        Assert.Equal(28,Assert.Single(await store.ListLossNoticesAsync(123,now,default)).Items["1002:0"]);
    }
    [Fact]
    public async Task SevenDaysExactBoundaryEarlierExpiryAndReadVersionArePreserved()
    {
        var store=new InMemoryPresentboxStore(new InMemoryBattleSettlementStore());var now=DateTimeOffset.UtcNow;
        var gift=(await store.DeliverAsync(Delivery(123,"seven",now) with {ExpiresAtUtc=now.AddDays(30)},default)).Item!;
        Assert.Equal(PresentboxPolicy.TruncateToProtocolSecond(now).AddDays(7),gift.ExpiresAtUtc);
        var early=(await store.DeliverAsync(Delivery(123,"early",now) with {ExpiresAtUtc=now.AddHours(24)},default)).Item!;
        Assert.Equal(PresentboxPolicy.TruncateToProtocolSecond(now).AddHours(24),early.ExpiresAtUtc);
        await store.ExpireAsync(gift.ExpiresAtUtc.AddTicks(-1),default);Assert.Equal(1,await store.CountPendingAsync(123,gift.ExpiresAtUtc.AddTicks(-1),default));
        await store.ExpireAsync(gift.ExpiresAtUtc,default);Assert.Equal(0,await store.CountPendingAsync(123,gift.ExpiresAtUtc,default));
        var notices=await store.ListLossNoticesAsync(123,gift.ExpiresAtUtc,default);Assert.Equal(2,notices.Sum(x=>x.Items["1002:0"]));
        var n=notices[0];await store.MarkLossNoticeReadAsync(124,n.Id,n.UpdatedAtUtc,gift.ExpiresAtUtc,default);
        Assert.Null((await store.ListLossNoticesAsync(123,gift.ExpiresAtUtc,default))[0].ReadAtUtc);
        await store.MarkLossNoticeReadAsync(123,n.Id,n.UpdatedAtUtc,gift.ExpiresAtUtc,default);
        Assert.NotNull((await store.ListLossNoticesAsync(123,gift.ExpiresAtUtc,default))[0].ReadAtUtc);
    }
    internal static PresentboxDeliveryCommand Delivery(long user,string key,DateTimeOffset now)=>new(user,key,"test",1,1002,0,1,"Example reward",now,null,null);
}
