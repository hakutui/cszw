namespace LostFlag.Server.Storage;

/// <summary>Local reward projection; recovered evidence and persisted receipts stay unchanged.</summary>
internal static class ActivityRecruitmentTicketPolicy
{
    private static readonly Lazy<HashSet<long>> Tickets = new(() =>
        CatalogInput.Read<HashSet<long>>("recruitment-tickets"));
    internal static bool IsPoolTicket(int anyType, long anyId) =>
        anyType == 2201 && Tickets.Value.Contains(anyId);

    internal static LaunchMissionReward Normalize(LaunchMissionReward reward) =>
        IsPoolTicket(reward.AnyType, reward.AnyId)
            ? reward with { AnyId = NormalGachaAlphaPolicy.UniversalTicketItemId }
            : reward;
}
