using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ActiveBattleTicketStoreTests
{
    [Fact]
    public void TicketsAreIdempotentPerPlayerAndSessionUntilTheirTtlExpires()
    {
        var store = new ActiveBattleTicketStore();
        var deck = new[]
        {
            new BattleDeckPositionSnapshot(1, 101)
            {
                Equipments = [new BattleDeckEquipmentSnapshot(1, 1000)]
            },
            new BattleDeckPositionSnapshot(3, 201)
        };
        var startedAt = DateTimeOffset.UtcNow;

        Assert.Equal(
            ActiveBattleTicketStartResult.Created,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "request-a",
                startedAt));
        Assert.Equal(
            ActiveBattleTicketStartResult.Replayed,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "request-a",
                startedAt.AddMinutes(1)));
        Assert.Equal(
            ActiveBattleTicketStartResult.AlreadyActive,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "request-b",
                startedAt.AddMinutes(1)));
        Assert.Equal(
            ActiveBattleTicketStartResult.Created,
            store.Start(
                12,
                "session-two",
                QuestOptions.FirstNormalStageId,
                deck,
                "request-b",
                startedAt.AddMinutes(1)));
        Assert.Equal(
            ActiveBattleTicketStartResult.Created,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "request-b",
                startedAt.Add(ActiveBattleTicketStore.TicketLifetime).AddTicks(1)));
    }
    [Fact]
    public void CompletionIsIdempotentBoundToTicketIdAndClosesTheSessionTicket()
    {
        var store = new ActiveBattleTicketStore();
        var deck = new[]
        {
            new BattleDeckPositionSnapshot(1, 101),
            new BattleDeckPositionSnapshot(3, 201)
        };
        var startedAt = DateTimeOffset.UtcNow;

        Assert.Equal(
            ActiveBattleTicketStartResult.Created,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "start-a",
                startedAt));
        Assert.True(store.TryGet(12, "session-one", startedAt, out var snapshot));
        Assert.NotNull(snapshot);

        Assert.Equal(
            ActiveBattleTicketCompleteResult.Superseded,
            store.Complete(
                12,
                "session-one",
                Guid.NewGuid(),
                "finish-a",
                startedAt.AddMinutes(1)));
        Assert.Equal(
            ActiveBattleTicketCompleteResult.Completed,
            store.Complete(
                12,
                "session-one",
                snapshot.TicketId,
                "finish-a",
                startedAt.AddMinutes(1)));
        Assert.Equal(
            ActiveBattleTicketCompleteResult.Replayed,
            store.Complete(
                12,
                "session-one",
                snapshot.TicketId,
                "finish-a",
                startedAt.AddMinutes(2)));
        Assert.Equal(
            ActiveBattleTicketCompleteResult.AlreadyCompleted,
            store.Complete(
                12,
                "session-one",
                snapshot.TicketId,
                "finish-b",
                startedAt.AddMinutes(2)));
        Assert.True(store.TryGet(12, "session-one", startedAt.AddMinutes(2), out _));
        Assert.Equal(
            ActiveBattleTicketStartResult.AlreadyCompleted,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "start-a",
                startedAt.AddMinutes(2)));
    }

    [Fact]
    public void ExpiredSnapshotCannotCompleteAReplacementTicket()
    {
        var store = new ActiveBattleTicketStore();
        var deck = new[] { new BattleDeckPositionSnapshot(1, 101) };
        var startedAt = DateTimeOffset.UtcNow;

        Assert.Equal(
            ActiveBattleTicketStartResult.Created,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "start-a",
                startedAt));
        Assert.True(store.TryGet(12, "session-one", startedAt, out var expired));
        Assert.NotNull(expired);

        var replacementTime = startedAt.Add(ActiveBattleTicketStore.TicketLifetime);
        Assert.Equal(
            ActiveBattleTicketStartResult.Created,
            store.Start(
                12,
                "session-one",
                QuestOptions.FirstNormalStageId,
                deck,
                "start-b",
                replacementTime));
        Assert.True(store.TryGet(12, "session-one", replacementTime, out var replacement));
        Assert.NotNull(replacement);
        Assert.NotEqual(expired.TicketId, replacement.TicketId);

        Assert.Equal(
            ActiveBattleTicketCompleteResult.Superseded,
            store.Complete(
                12,
                "session-one",
                expired.TicketId,
                "finish-a",
                replacementTime));
        Assert.Equal(
            ActiveBattleTicketCompleteResult.Completed,
            store.Complete(
                12,
                "session-one",
                replacement.TicketId,
                "finish-b",
                replacementTime));
    }

    [Theory]
    [InlineData(948)]
    [InlineData(3660)]
    [InlineData(7199)]
    public void LongWallClockBattleKeepsTheSameTicketAndCompletesOnce(int elapsedSeconds)
    {
        var store = new ActiveBattleTicketStore();
        var started = new DateTimeOffset(2026, 10, 31, 12, 51, 58, TimeSpan.Zero);
        Assert.Equal(ActiveBattleTicketStartResult.Created, store.Start(12, "long-session",
            QuestOptions.FirstNormalStageId, [new BattleDeckPositionSnapshot(1, 101)], "long-start", started));
        Assert.True(store.TryGet(12, "long-session", started, out var original));
        var finished = started.AddSeconds(elapsedSeconds);
        Assert.True(store.TryGet(12, "long-session", finished, out var current));
        Assert.Equal(original!.TicketId, current!.TicketId);
        Assert.Equal(ActiveBattleTicketCompleteResult.Completed, store.Complete(12, "long-session",
            current.TicketId, "long-finish", finished));
        Assert.Equal(ActiveBattleTicketCompleteResult.Replayed, store.Complete(12, "long-session",
            current.TicketId, "long-finish", finished));
    }

    [Fact]
    public void LongWallClockTicketStillExpiresAtExactlyTwoHours()
    {
        var store = new ActiveBattleTicketStore();
        var started = DateTimeOffset.UtcNow;
        store.Start(12, "session", QuestOptions.FirstNormalStageId,
            [new BattleDeckPositionSnapshot(1, 101)], "start", started);
        Assert.True(store.TryGet(12, "session", started.AddSeconds(7199), out _));
        Assert.False(store.TryGet(12, "session", started.AddHours(2), out _));
    }

    [Fact]
    public void TicketDeckSnapshotsAreIsolatedFromCallerMutation()
    {
        var store = new ActiveBattleTicketStore();
        var skillIds = new long[] { 301100101 };
        var deck = new[]
        {
            new BattleDeckPositionSnapshot(1, 101)
            {
                UnitState = new BattleUnitStateSnapshot(
                    101,
                    Level: 2,
                    Exp: 40,
                    PromotionLevel: 1,
                    UnitRank: 2,
                    SkillMaxStep: 4)
                {
                    SkillOverrides =
                    [
                        new BattleUnitSkillSnapshot(0, 1, 400010101, 2)
                    ]
                },
                Equipments =
                [
                    new BattleDeckEquipmentSnapshot(1, 1000)
                    {
                        EquipmentId = 11001,
                        MasterRevision = "57701",
                        SkillIds = skillIds
                    }
                ]
            },
            new BattleDeckPositionSnapshot(3, 201)
        };
        var startedAt = DateTimeOffset.UtcNow;

        store.Start(
            12,
            "session-one",
            QuestOptions.FirstNormalStageId,
            deck,
            "start-a",
            startedAt);
        deck[0] = new BattleDeckPositionSnapshot(1, 999);
        skillIds[0] = 999;
        Assert.True(store.TryGet(12, "session-one", startedAt, out var first));
        Assert.NotNull(first);
        Assert.Equal(101, first.Deck[0].UnitId);
        Assert.Equal(2, first.Deck[0].UnitState!.Level);
        Assert.Equal(2, Assert.Single(first.Deck[0].UnitState!.SkillOverrides).SkillLevel);
        Assert.Equal(1000, Assert.Single(first.Deck[0].Equipments).AuthId);
        Assert.Equal(301100101, Assert.Single(first.Deck[0].Equipments).SkillIds.Single());

        var exposed = Assert.IsType<BattleDeckPositionSnapshot[]>(first.Deck);
        var exposedEquipments = Assert.IsType<BattleDeckEquipmentSnapshot[]>(first.Deck[0].Equipments);
        var exposedSkills = Assert.IsType<BattleUnitSkillSnapshot[]>(
            first.Deck[0].UnitState!.SkillOverrides);
        var exposedSkillIds = Assert.IsType<long[]>(exposedEquipments[0].SkillIds);
        exposedSkills[0] = new BattleUnitSkillSnapshot(0, 1, 400010101, 99);
        exposedSkillIds[0] = 888;
        exposedEquipments[0] = new BattleDeckEquipmentSnapshot(1, 9999);
        exposed[0] = new BattleDeckPositionSnapshot(1, 888);
        Assert.True(store.TryGet(12, "session-one", startedAt, out var second));
        Assert.NotNull(second);
        Assert.Equal(101, second.Deck[0].UnitId);
        Assert.Equal(2, second.Deck[0].UnitState!.Level);
        Assert.Equal(2, Assert.Single(second.Deck[0].UnitState!.SkillOverrides).SkillLevel);
        Assert.Equal(1000, Assert.Single(second.Deck[0].Equipments).AuthId);
        Assert.Equal(301100101, Assert.Single(second.Deck[0].Equipments).SkillIds.Single());
    }

    [Fact]
    public void LegacyTicketJsonWithoutEquipmentDetailsRemainsReadable()
    {
        const string json =
            "[{\"position\":1,\"unitId\":101,\"equipments\":[{\"slot\":1,\"authId\":1000}]}]";
        var deck = JsonSerializer.Deserialize<BattleDeckPositionSnapshot[]>(
            json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

        var position = Assert.Single(deck!);
        var equipment = Assert.Single(position.Equipments);
        Assert.Null(position.UnitState);
        Assert.Equal(1, equipment.Slot);
        Assert.Equal(1000, equipment.AuthId);
        Assert.Equal(0, equipment.EquipmentId);
        Assert.Equal(string.Empty, equipment.MasterRevision);
        Assert.Empty(equipment.SkillIds);
    }

}
