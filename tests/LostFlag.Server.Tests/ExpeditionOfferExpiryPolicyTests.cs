using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionOfferExpiryPolicyTests
{
    private static readonly DateTimeOffset Acquired = new(2030, 5, 6, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DeadlineBoundaryPreservesSourceAndRequiresAcknowledgementBeforeReusingPosition()
    {
        var source = State();
        Assert.Equal(Acquired.AddDays(1), source.OrderAvailableAtUtc);
        Assert.Equal(source, ExpeditionOfferExpiryPolicy.Refresh(source, source.OrderAvailableAtUtc.AddTicks(-1)));
        var expired = ExpeditionOfferExpiryPolicy.Refresh(source, source.OrderAvailableAtUtc);
        Assert.Equal(source with { Status = ExpeditionLifecycleStatus.Discarded, IsExpired = true }, expired);
        Assert.True(ExpeditionOfferExpiryPolicy.OccupiesPosition(expired));
        var acknowledged = expired with { IsExpired = false };
        Assert.False(ExpeditionOfferExpiryPolicy.OccupiesPosition(acknowledged));
        Assert.Equal(acknowledged, ExpeditionOfferExpiryPolicy.Refresh(acknowledged, Acquired.AddDays(5)));
        foreach (var state in new[] { source, expired, acknowledged })
            Assert.Equal("expedition_offer_expired", Assert.Throws<ExpeditionStateException>(() =>
                ExpeditionOfferExpiryPolicy.RequireAvailable(state, source.OrderAvailableAtUtc)).Code);
    }

    [Fact]
    public void LegacyOfferGetsOneFullGraceWindowWithoutRewritingAcquisitionOrSource()
    {
        var old = State() with { RequestRevision = ExpeditionOfferExpiryPolicy.LegacyRevision, OrderAvailableAtUtc = Acquired };
        var now = Acquired.AddYears(1);
        var upgraded = ExpeditionOfferExpiryPolicy.Refresh(old, now);
        Assert.Equal(old with { RequestRevision = ExpeditionRequestCompatibilityPolicy.Revision, OrderAvailableAtUtc = now.AddDays(1) }, upgraded);
        Assert.Equal(upgraded, ExpeditionOfferExpiryPolicy.Refresh(upgraded, now.AddHours(23)));
        Assert.Equal(ExpeditionLifecycleStatus.Discarded, ExpeditionOfferExpiryPolicy.Refresh(upgraded, now.AddDays(1)).Status);
    }

    [Theory]
    [InlineData(30)] [InlineData(50)] [InlineData(60)]
    public void StartedTripsIgnoreOfferDeadlineAndKeepFrozenRevision(int status)
    {
        var state = State() with { Status = (ExpeditionLifecycleStatus)status, RequestRevision = ExpeditionOfferExpiryPolicy.LegacyRevision };
        Assert.Equal(state, ExpeditionOfferExpiryPolicy.Refresh(state, Acquired.AddYears(1)));
        ExpeditionOfferExpiryPolicy.RequireAvailable(state, Acquired.AddYears(1));
    }

    [Fact]
    public void UnknownRevisionAndSyntheticPermanentAreNotAssignedDrawingExpiry()
    {
        // A synthetic permanent request is one that was never drawn from an ema, so the
        // marker is DrawingItemId — SourceTicketId only records which battle dropped it.
        // Refresh keyed off SourceTicketId until d4f8ff47 moved it to DrawingItemId; this
        // case kept asserting against the old marker and has failed ever since.
        foreach (var state in new[] { State() with { DrawingItemId = null }, State() with { RequestRevision = "future/v3" } })
        {
            Assert.Equal(state, ExpeditionOfferExpiryPolicy.Refresh(state, Acquired.AddDays(3)));
            ExpeditionOfferExpiryPolicy.RequireAvailable(state, Acquired.AddDays(3));
        }
    }

    [Fact]
    public async Task DiagnosticMemoryDropExpiresAcknowledgesAndReusesSlotsWithoutManualDiscardSnapshot()
    {
        var contentRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "src", "LostFlag.Server"));
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(contentRoot);
        var store = new InMemoryBattleSettlementStore(
            ordinaryMainlineDropCatalog: OrdinaryMainlineDropCatalog.LoadFromContentRoot(contentRoot, ledger));
        var first = await Drop(store, Acquired);
        Assert.Equal(Acquired.AddSeconds(1).AddDays(1), first.OrderAvailableAtUtc);
        var expired = Assert.Single(await store.ListAsync(100, first.OrderAvailableAtUtc, CancellationToken.None));
        Assert.Equal(ExpeditionLifecycleStatus.Discarded, expired.Status);
        Assert.True(expired.IsExpired);
        var assets = await store.GetAssetsAsync(100, CancellationToken.None);
        Assert.Equal("expedition_offer_expired", (await Assert.ThrowsAsync<ExpeditionStateException>(() =>
            store.AcceptAsync(new(100, first.AuthId, 1, "[]", "accept", "v1", first.OrderAvailableAtUtc), CancellationToken.None))).Code);
        Assert.Equal("expedition_offer_expired", (await Assert.ThrowsAsync<ExpeditionStateException>(() =>
            store.DiscardAsync(new(100, first.AuthId, false, first.OrderAvailableAtUtc, null, _ => "{}"), CancellationToken.None))).Code);
        var second = await Drop(store, first.OrderAvailableAtUtc);
        Assert.Equal(3, second.Position);
        Assert.False(Assert.Single(await store.CheckExpiredListAsync(100, second.ReceivedAtUtc, CancellationToken.None),
            s => s.AuthId == first.AuthId).IsExpired);
        var third = await Drop(store, second.ReceivedAtUtc);
        Assert.Equal(2, third.Position);
        Assert.Equal(0, (await store.ListAssetLedgerAsync(100, CancellationToken.None)).Count(e => e.SourceKind == "expedition"));
        // Extra assets are only the two additional real battle settlements.
        Assert.True((await store.GetAssetsAsync(100, CancellationToken.None)).OrdinaryCoin >= assets.OrdinaryCoin);
    }

    [Fact]
    public async Task MemoryAcknowledgementClearsOverflowButPreservesNewlyDiscoveredExpirations()
    {
        var contentRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "..", "src", "LostFlag.Server"));
        var ledger = MainlineStageLedgerCatalog.LoadFromContentRoot(contentRoot);
        var clock = new DrawingClock { Now = Acquired };
        var store = new InMemoryBattleSettlementStore(
            ordinaryMainlineDropCatalog: OrdinaryMainlineDropCatalog.LoadFromContentRoot(contentRoot, ledger),
            timeProvider: clock);
        ExpeditionRequestState? last = null;
        for (var index = 0; index < 13; index++)
        {
            clock.Now = Acquired.AddHours(index);
            last = await Drop(store, clock.Now);
        }
        clock.Now = Acquired.AddHours(20);
        var later = await Drop(store, clock.Now);
        var rows = await store.ListAsync(100, last!.OrderAvailableAtUtc, CancellationToken.None);
        Assert.Equal(13, rows.Count(state => state.IsExpired));
        Assert.Equal(ExpeditionLifecycleStatus.Before, Assert.Single(rows, state => state.AuthId == later.AuthId).Status);

        rows = await store.CheckExpiredListAsync(100, last.OrderAvailableAtUtc, CancellationToken.None);
        Assert.Equal(14, rows.Count);
        Assert.DoesNotContain(rows, state => state.IsExpired);
        Assert.All(rows.Where(state => state.AuthId != later.AuthId),
            state => Assert.Equal(ExpeditionLifecycleStatus.Discarded, state.Status));

        // ACK precedes refresh: an offer newly expiring during this request must
        // still notify, even though old hidden notices were cleared as one group.
        rows = await store.CheckExpiredListAsync(100, later.OrderAvailableAtUtc, CancellationToken.None);
        Assert.Equal(later.AuthId, Assert.Single(rows, state => state.IsExpired).AuthId);
        rows = await store.CheckExpiredListAsync(100, later.OrderAvailableAtUtc, CancellationToken.None);
        Assert.Equal(14, rows.Count);
        Assert.DoesNotContain(rows, state => state.IsExpired);
        Assert.DoesNotContain(await store.ListAssetLedgerAsync(100, CancellationToken.None),
            entry => entry.SourceKind == "expedition");
    }

    private static async Task<ExpeditionRequestState> Drop(InMemoryBattleSettlementStore store, DateTimeOffset now)
    {
        var snapshot = OrdinaryBattleDropRollServiceTests.CreateAssetAndExpeditionDropSnapshot();
        var start = await store.StartAsync(100, "expiry", FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)], Guid.NewGuid().ToString(), now, CancellationToken.None,
            allowSameSessionRepeat: true, dropSnapshotFactory: () => snapshot);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = await store.GetTicketAsync(100, "expiry", now, CancellationToken.None);
        var result = await store.FinishAsync(100, "expiry", ticket!.TicketId, Guid.NewGuid().ToString(), 1,
            now.AddSeconds(1), _ => "{}", CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, result.Status);
        return Assert.Single(await store.ListAsync(100, now.AddSeconds(1), CancellationToken.None), s => s.SourceTicketId == ticket.TicketId);
    }

    private static ExpeditionRequestState State() => new(100, 200, Guid.NewGuid(), ExpeditionRequestCompatibilityPolicy.Revision, null,
        ExpeditionLifecycleStatus.Before, 2, 0, 6, 0, 0, ExpeditionOfferExpiryPolicy.Deadline(Acquired), Acquired,
        Acquired.AddHours(3), 10800, 0, false, "[]", null, null, null, Guid.NewGuid(), 3, 13_000_001);

    private sealed class DrawingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
