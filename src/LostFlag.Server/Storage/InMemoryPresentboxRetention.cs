namespace LostFlag.Server.Storage;

public sealed partial class InMemoryPresentboxStore
{
    private readonly Dictionary<int,PresentboxLossNotice> lossNotices=[];
    private int nextNoticeId=1700000000;

    private PresentboxItem ApplyRetention(PresentboxItem item,DateTimeOffset now)
    {
        ExpireCore(item.UserId,now);
        var reason=item.ExpiresAtUtc<=now ? "expired" : items.Values.Count(x=>x.UserId==item.UserId && x.ReceivedAtUtc is null && x.LossReason is null && x.ExpiresAtUtc>now)>=PresentboxPolicy.Capacity ? "capacity" : null;
        if(reason is null) return item;
        var lost=item with { LossReason=reason };RecordLoss(lost,now);return lost;
    }
    private void ExpireCore(long? user,DateTimeOffset now)
    {
        foreach(var item in items.Values.Where(x=>(user is null || x.UserId==user) && x.ReceivedAtUtc is null && x.LossReason is null && x.ExpiresAtUtc<=now).ToArray())
        {
            var lost=item with { LossReason="expired" };items[item.SlotId]=lost;RecordLoss(lost,now);
        }
        foreach(var n in lossNotices.Values.Where(x=>x.ExpiresAtUtc<=now).ToArray()) lossNotices.Remove(n.Id);
    }
    private void RecordLoss(PresentboxItem item,DateTimeOffset now)
    {
        var day=now.ToOffset(TimeSpan.FromHours(8)).Date;
        var existing=lossNotices.Values.SingleOrDefault(x=>x.UserId==item.UserId && x.Reason==item.LossReason && x.UpdatedAtUtc.ToOffset(TimeSpan.FromHours(8)).Date==day);
        var lines=existing is null ? new Dictionary<string,decimal>() : existing.Items.ToDictionary(x=>x.Key,x=>x.Value);
        var key=$"{item.AssortmentType}:{item.AssetId}";lines[key]=lines.GetValueOrDefault(key)+item.Amount;
        var version=existing is not null && existing.UpdatedAtUtc>=now ? existing.UpdatedAtUtc.AddTicks(10) : now;
        var notice=new PresentboxLossNotice(existing?.Id??nextNoticeId++,item.UserId,item.LossReason!,lines,version,now.AddDays(30),null);
        lossNotices[notice.Id]=notice;
    }
    public async Task<int> CountPendingAsync(long userId,DateTimeOffset nowUtc,CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);try { ExpireCore(userId,nowUtc);return CurrentItems(userId,false,nowUtc).Count(); } finally { gate.Release(); }
    }
    public Task<int> RefreshAndCountPendingAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        return CountPendingAsync(userId, nowUtc, cancellationToken);
    }
    public async Task<IReadOnlyList<int>> ListUnreadLossNoticeIdsAsync(long userId,DateTimeOffset nowUtc,CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try { return lossNotices.Values.Where(x=>x.UserId==userId && x.ReadAtUtc is null && x.ExpiresAtUtc>nowUtc).OrderByDescending(x=>x.UpdatedAtUtc).ThenByDescending(x=>x.Id).Take(64).Select(x=>x.Id).ToArray(); }
        finally { gate.Release(); }
    }
    public async Task<IReadOnlyList<PresentboxLossNotice>> ListLossNoticesAsync(long userId,DateTimeOffset nowUtc,CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);try { return lossNotices.Values.Where(x=>x.UserId==userId && x.ExpiresAtUtc>nowUtc).OrderByDescending(x=>x.UpdatedAtUtc).Take(64).ToArray(); } finally { gate.Release(); }
    }
    public async Task MarkLossNoticeReadAsync(long userId,int noticeId,DateTimeOffset version,DateTimeOffset nowUtc,CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);try { if(lossNotices.TryGetValue(noticeId,out var n)&&n.UserId==userId&&n.UpdatedAtUtc==version) lossNotices[noticeId]=n with {ReadAtUtc=nowUtc}; } finally {gate.Release();}
    }
    public async Task ExpireAsync(DateTimeOffset nowUtc,CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);try {ExpireCore(null,nowUtc);} finally {gate.Release();}
    }
}
