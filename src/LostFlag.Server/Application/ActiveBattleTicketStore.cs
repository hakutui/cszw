using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace LostFlag.Server.Application;

/// <summary>
/// Process-local diagnostic battle-start tickets. This is deliberately not a
/// settlement store: tickets are neither persisted nor returned to clients.
/// </summary>
internal sealed class ActiveBattleTicketStore
{
    internal static readonly TimeSpan TicketLifetime = TimeSpan.FromHours(2);

    private readonly object sync = new();
    private readonly Dictionary<ActiveBattleTicketKey, ActiveBattleTicket> tickets = [];

    public ActiveBattleTicketStartResult Start(
        long authorizedUserId,
        string sessionId,
        int stageId,
        IReadOnlyList<BattleDeckPositionSnapshot> deck,
        string requestFingerprint,
        DateTimeOffset startedAtUtc)
    {
        var sessionFingerprint = ComputeSha256(sessionId);
        var key = new ActiveBattleTicketKey(authorizedUserId, sessionFingerprint);

        lock (sync)
        {
            RemoveExpired(startedAtUtc);

            if (tickets.TryGetValue(key, out var active))
            {
                if (active.CompletedRequestFingerprint is not null)
                {
                    return ActiveBattleTicketStartResult.AlreadyCompleted;
                }

                return string.Equals(
                    active.RequestFingerprint,
                    requestFingerprint,
                    StringComparison.Ordinal)
                    ? ActiveBattleTicketStartResult.Replayed
                    : ActiveBattleTicketStartResult.AlreadyActive;
            }

            tickets[key] = new ActiveBattleTicket(
                Guid.NewGuid(),
                stageId,
                CloneDeck(deck),
                requestFingerprint,
                startedAtUtc,
                null,
                null);
            return ActiveBattleTicketStartResult.Created;
        }
    }

    public bool TryGet(
        long authorizedUserId,
        string sessionId,
        DateTimeOffset now,
        out ActiveBattleTicketSnapshot? snapshot)
    {
        var key = new ActiveBattleTicketKey(
            authorizedUserId,
            ComputeSha256(sessionId));

        lock (sync)
        {
            RemoveExpired(now);
            if (!tickets.TryGetValue(key, out var active))
            {
                snapshot = null;
                return false;
            }

            snapshot = new ActiveBattleTicketSnapshot(
                active.TicketId,
                active.StageId,
                CloneDeck(active.Deck),
                active.StartedAtUtc)
            {
                RequestFingerprint = active.RequestFingerprint,
                IsCompleted = active.CompletedRequestFingerprint is not null,
                CompletedRequestFingerprint = active.CompletedRequestFingerprint
            };
            return true;
        }
    }

    public ActiveBattleTicketCompleteResult Complete(
        long authorizedUserId,
        string sessionId,
        Guid ticketId,
        string requestFingerprint,
        DateTimeOffset completedAtUtc)
    {
        var key = new ActiveBattleTicketKey(
            authorizedUserId,
            ComputeSha256(sessionId));

        lock (sync)
        {
            RemoveExpired(completedAtUtc);
            if (!tickets.TryGetValue(key, out var active))
            {
                return ActiveBattleTicketCompleteResult.Missing;
            }

            if (active.TicketId != ticketId)
            {
                return ActiveBattleTicketCompleteResult.Superseded;
            }

            if (active.CompletedRequestFingerprint is not null)
            {
                return string.Equals(
                    active.CompletedRequestFingerprint,
                    requestFingerprint,
                    StringComparison.Ordinal)
                    ? ActiveBattleTicketCompleteResult.Replayed
                    : ActiveBattleTicketCompleteResult.AlreadyCompleted;
            }

            tickets[key] = active with
            {
                CompletedRequestFingerprint = requestFingerprint,
                CompletedAtUtc = completedAtUtc
            };
            return ActiveBattleTicketCompleteResult.Completed;
        }
    }

    private void RemoveExpired(DateTimeOffset now)
    {
        foreach (var key in tickets
                     .Where(entry => now - entry.Value.StartedAtUtc >= TicketLifetime)
                     .Select(entry => entry.Key)
                     .ToArray())
        {
            tickets.Remove(key);
        }
    }

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static BattleDeckPositionSnapshot[] CloneDeck(
        IReadOnlyList<BattleDeckPositionSnapshot> deck) =>
        deck.Select(
                position => position with
                {
                    UnitState = position.UnitState is null
                        ? null
                        : position.UnitState with
                        {
                            SkillOverrides = position.UnitState.SkillOverrides
                                .Select(skill => skill with { })
                                .ToArray()
                        },
                    Equipments = position.Equipments
                        .Select(equipment => equipment with
                        {
                            SkillIds = equipment.SkillIds.ToArray()
                        })
                        .ToArray()
                })
            .ToArray();

    private sealed record ActiveBattleTicket(
        Guid TicketId,
        int StageId,
        IReadOnlyList<BattleDeckPositionSnapshot> Deck,
        string RequestFingerprint,
        DateTimeOffset StartedAtUtc,
        string? CompletedRequestFingerprint,
        DateTimeOffset? CompletedAtUtc);

    private sealed record ActiveBattleTicketKey(long AuthorizedUserId, string SessionFingerprint);
}

internal enum ActiveBattleTicketStartResult
{
    Created,
    Replayed,
    AlreadyActive,
    AlreadyCompleted
}

internal sealed record BattleDeckPositionSnapshot(int Position, int UnitId)
{
    // Optional for old persisted tickets. Only a server-validated owner snapshot may set this.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BattleMercenaryIdentitySnapshot? Mercenary { get; init; }

    public BattleUnitStateSnapshot? UnitState { get; init; }

    public IReadOnlyList<BattleDeckEquipmentSnapshot> Equipments { get; init; } = [];

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RescueCompletionSnapshot? RescueCompletion { get; init; }
}

internal sealed record RescueCompletionSnapshot(long RequestAuthId, long AcceptUserId, bool IsAssured);

internal sealed record BattleMercenaryIdentitySnapshot(
    long OwnerUserId, int MercenaryId, int AuthId, string RuleRevision);

internal sealed record BattleUnitStateSnapshot(
    int UnitId,
    int Level,
    int Exp,
    int PromotionLevel,
    int UnitRank,
    int SkillMaxStep)
{
    // Absent in legacy tickets; keep their serialized shape and default behavior unchanged.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsViewPromotion { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SynonymMaxHp { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int SynonymAttack { get; init; }

    public IReadOnlyList<BattleUnitSkillSnapshot> SkillOverrides { get; init; } = [];
}

internal sealed record BattleUnitSkillSnapshot(
    int LearningType,
    int SkillSlot,
    int SkillId,
    int SkillLevel);

internal static class BattleUnitStateSnapshotPolicy
{
    // Unit IDs alone are not ownership: a borrowed variant may also exist in the borrower's inventory.
    public static int[] GetOwnedGrowthRecipientIds(IReadOnlyList<BattleDeckPositionSnapshot> deck) =>
        deck.Where(position => position.Mercenary is null)
            .Select(position => position.UnitId).Distinct().Order().ToArray();

    public static bool IsComplete(IReadOnlyList<BattleDeckPositionSnapshot> deck) =>
        deck.Count > 0 && deck.All(IsComplete);

    private static bool IsComplete(BattleDeckPositionSnapshot position)
    {
        if (position.Mercenary is { } guest &&
            (guest.OwnerUserId <= 0 || guest.MercenaryId is < 1 or > 3 || guest.AuthId <= 0 ||
             string.IsNullOrWhiteSpace(guest.RuleRevision))) return false;
        var state = position.UnitState;
        if (state is null ||
            state.UnitId != position.UnitId ||
            state.Level <= 0 ||
            state.Exp < 0 ||
            state.PromotionLevel < 0 ||
            state.UnitRank <= 0 ||
            state.SkillMaxStep < 0)
        {
            return false;
        }

        return state.SkillOverrides.All(skill =>
                   skill.LearningType >= 0 &&
                   skill.SkillSlot > 0 &&
                   skill.SkillId > 0 &&
                   skill.SkillLevel > 0) &&
               state.SkillOverrides
                   .Select(skill => (skill.LearningType, skill.SkillSlot))
                   .Distinct()
                   .Count() == state.SkillOverrides.Count;
    }
}

internal sealed record BattleDeckEquipmentSnapshot(int Slot, int AuthId)
{
    public int EquipmentId { get; init; }

    public int Status { get; init; }

    public int Level { get; init; }

    public int Exp { get; init; }

    public int ExtendedCount { get; init; }

    public string MasterRevision { get; init; } = string.Empty;

    public int BasicMaxHp { get; init; }

    public int BasicAttack { get; init; }

    public int GrowthMaxHp { get; init; }

    public int GrowthAttack { get; init; }

    public IReadOnlyList<long> SkillIds { get; init; } = [];
}

internal sealed record ActiveBattleTicketSnapshot(
    Guid TicketId,
    int StageId,
    IReadOnlyList<BattleDeckPositionSnapshot> Deck,
    DateTimeOffset StartedAtUtc)
{
    public string RequestFingerprint { get; init; } = string.Empty;

    public bool IsCompleted { get; init; }

    public string? CompletedRequestFingerprint { get; init; }
}

internal enum ActiveBattleTicketCompleteResult
{
    Completed,
    Replayed,
    AlreadyCompleted,
    Missing,
    Superseded
}
