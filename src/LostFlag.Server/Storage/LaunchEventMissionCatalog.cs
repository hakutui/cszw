using System.Globalization;
using System.Text.Json;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public sealed class LaunchEventMissionCatalog
{
    public const string Revision = "lostflag-launch-event-missions-master57201/v1";
    public const string ReleaseRevision = "lostflag-mission-launch-events/v5";
    private readonly IReadOnlyDictionary<int, LaunchEventMission> byId;
    private LaunchEventMissionCatalog(IReadOnlyList<LaunchEventMission> missions)
    {
        Missions = missions;
        byId = missions.ToDictionary(m => m.MissionId);
    }
    public IReadOnlyList<LaunchEventMission> Missions { get; }
    public bool TryGet(int id, out LaunchEventMission? mission) => byId.TryGetValue(id, out mission);

    public static LaunchEventMissionCatalog Load()
    {
        var data = ReadDocument("LostFlag.LaunchEventMissions");
        var followup = ReadDocument("LostFlag.FollowupEventMissions");
        if (data.SchemaVersion != Revision || data.Missions.Length != 185 ||
            followup.SchemaVersion != Revision || followup.Missions.Length < 161 ||
            data.Missions.Select(m => m.MissionId).Concat(followup.Missions.Select(m => m.MissionId)).Distinct().Count() !=
            data.Missions.Length + followup.Missions.Length ||
            !data.Missions.GroupBy(m => m.EventGroupId).OrderBy(g => g.Key).Select(g => (g.Key, g.Count()))
                .SequenceEqual(new[] { (1, 27), (2, 43), (3, 33), (4, 47), (5, 35) }) ||
            followup.Missions.Any(m => m.EventGroupId < 7))
            throw new InvalidOperationException("The launch mission source scope differs from Master.");
        var missions = data.Missions.Concat(followup.Missions).Select(mission => mission with
        {
            Rewards = Array.AsReadOnly(mission.Rewards.Select(ActivityRecruitmentTicketPolicy.Normalize).ToArray())
        }).ToArray();
        var ids = missions.Select(m => m.MissionId).ToHashSet();
        foreach (var m in missions)
            if (m.ConditionType is not (1 or 203 or 204 or 301 or 302 or 311 or 601 or 1012) || m.ConditionTarget <= 0 ||
                m.ResetType is not (0 or 1) || m.StartsAfterSeconds < 0 || m.EndsAfterSeconds < m.StartsAfterSeconds ||
                m.PrerequisiteMissionId is int prior && !ids.Contains(prior) ||
                m.ConditionType == 302 && m.ConditionStageIds.Count == 0 ||
                m.ConditionType == 311 && (m.SubConditionType != 2 || m.SubCondition <= 0) ||
                m.AvailabilityWindows.Any(w => w.StartsAfterSeconds < 0 || w.EndsAfterSeconds < w.StartsAfterSeconds ||
                    ResolveMissionFamily(w.EventGroupId) != ResolveMissionFamily(m.EventGroupId)) ||
                m.Rewards.Count == 0 || m.Rewards.Any(r => r.Amount <= 0 || r.AnyType is not (1002 or 1030 or 1101 or 2201 or 2202 or 2501 or 2601 or 4204)) ||
                m.Rewards.Any(r => r.AnyType == 2601 && !PlayerAssetPolicy.IsSupported(r.AnyType, r.AnyId)) ||
                m.Rewards.Any(r => r.AnyType == 4204) && m.UnlocksEpisodeId is null &&
                    m.StoryUnlockEvidence is not { State: "no_episode_gate_in_original_master", EpisodeIds.Count: 0 })
                throw new InvalidOperationException($"Mission {m.MissionId} has an unsupported Master binding.");
        foreach (var reward in missions.SelectMany(m => m.Rewards).Where(r => r.AnyType == 2202))
        {
            if (reward.Amount != 1)
                throw new InvalidOperationException("Unsupported mission expedition reward amount.");
            foreach (var requestId in OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(reward.AnyId))
            {
                _ = ExpeditionRequestCompatibilityPolicy.ResolveDurationSeconds(requestId);
                _ = ExpeditionRequestCompatibilityPolicy.ResolveRecommendedStrength(requestId);
                _ = PermanentExpeditionRewardPolicy.ResolveFixedReward(requestId);
                if (requestId >= ExpeditionRequestCompatibilityPolicy.EventFirstRequestId &&
                    !RedWhiteExpeditionRewards.Supports(requestId))
                    throw new InvalidDataException("Missing event expedition reward dependency.");
            }
        }
        return new LaunchEventMissionCatalog(Array.AsReadOnly(missions));
    }

    private static Document ReadDocument(string resourceName)
    {
        using var stream = typeof(LaunchEventMissionCatalog).Assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"The launch mission catalog '{resourceName}' is missing.");
        return JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidOperationException($"The launch mission catalog '{resourceName}' is empty.");
    }

    public static DateOnly BusinessDate(DateTimeOffset now) => GameBusinessCalendar.GetBusinessDate(now);
    public static DateTimeOffset BusinessDayStart(DateTimeOffset now) =>
        new(BusinessDate(now).ToDateTime(TimeOnly.FromTimeSpan(GameBusinessCalendar.DailyResetOffset)), TimeSpan.FromHours(9));
    public static DateOnly ClaimDate(LaunchEventMission mission, DateTimeOffset now) =>
        mission.ResetType == 1 ? BusinessDate(now) : new DateOnly(1970, 1, 1);

    /// <summary>
    /// The sword-slave and lost-country reruns use one native mission and
    /// event-point family even though the release timeline exposes them as
    /// two sequential event groups.
    /// </summary>
    public static int ResolveMissionFamily(int eventGroupId) => eventGroupId == 8 ? 7 : eventGroupId;

    private static LaunchMissionAvailabilityWindow? ResolveWindow(LaunchEventMission mission, EventReleaseDeployment deployment) =>
        mission.AvailabilityWindows.Count > 0
            ? mission.AvailabilityWindows.SingleOrDefault(window => window.EventGroupId == deployment.EventGroupId)
            : ResolveMissionFamily(mission.EventGroupId) == ResolveMissionFamily(deployment.EventGroupId)
                ? new(deployment.EventGroupId, mission.StartsAfterSeconds, mission.EndsAfterSeconds) : null;

    internal static DateTimeOffset AvailableFrom(LaunchEventMission mission, EventReleaseDeployment deployment) =>
        deployment.StartsAtUtc + EventActivityProfileCatalog.Default.GetRequired(deployment.EventGroupId)
            .ScaleDelay(deployment, TimeSpan.FromSeconds(ResolveWindow(mission, deployment)?.StartsAfterSeconds ?? mission.StartsAfterSeconds));

    public static bool IsAvailable(LaunchEventMission mission, EventReleaseDeployment deployment, DateTimeOffset now) =>
        deployment.IsCurrentAt(now) && ResolveWindow(mission, deployment) is { } window &&
        now >= AvailableFrom(mission, deployment) &&
        now <= deployment.StartsAtUtc + EventActivityProfileCatalog.Default.GetRequired(deployment.EventGroupId)
            .ScaleDelay(deployment, TimeSpan.FromSeconds(window.EndsAfterSeconds));

    private sealed record Document(string SchemaVersion, LaunchEventMission[] Missions);
}

public sealed record LaunchEventMission(
    int MissionId, int EventGroupId, int MissionGroupId, int ConditionType, int ConditionId,
    long ConditionTarget, int? PrerequisiteMissionId, int ResetType, int Category,
    long StartsAfterSeconds, long EndsAfterSeconds, IReadOnlyList<LaunchMissionReward> Rewards,
    int? UnlocksEpisodeId)
{
    public IReadOnlyList<int> ConditionStageIds { get; init; } = [];
    public int SubConditionType { get; init; }
    public int SubCondition { get; init; }
    public int PointEventGroupId { get; init; }
    public IReadOnlyList<LaunchMissionAvailabilityWindow> AvailabilityWindows { get; init; } = [];
    public LaunchMissionStoryUnlockEvidence? StoryUnlockEvidence { get; init; }
}
public sealed record LaunchMissionAvailabilityWindow(int EventGroupId, long StartsAfterSeconds, long EndsAfterSeconds);
public sealed record LaunchMissionStoryUnlockEvidence(string State, IReadOnlyList<int> EpisodeIds);
public sealed record LaunchMissionReward(int AnyType, long AnyId, long Amount);
internal sealed record LaunchMissionProgress(LaunchEventMission Mission, long Progress, bool Claimed);
