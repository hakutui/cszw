using System.Collections.ObjectModel;

namespace LostFlag.Server.Storage;

/// <summary>
/// Immutable first-event point mission rows recovered from Master 57206.
/// This catalog is intentionally limited to mission IDs 500110112 through
/// 500110121 and does not model unrelated mission conditions.
/// </summary>
public sealed class Event1PointMissionCatalog
{
    public const string Revision = "lostflag-event1-point-missions-master-57206/v1";
    public const int EventGroupId = 1;
    public const int MissionGroupId = 5001101;
    public const int ConditionId = 101200001;

    private readonly IReadOnlyDictionary<int, Event1PointMission> missionsById;

    private Event1PointMissionCatalog(IReadOnlyList<Event1PointMission> missions)
    {
        Missions = new ReadOnlyCollection<Event1PointMission>(missions.ToArray());
        missionsById = new ReadOnlyDictionary<int, Event1PointMission>(
            Missions.ToDictionary(mission => mission.MissionId));
    }

    public IReadOnlyList<Event1PointMission> Missions { get; }

    public static Event1PointMissionCatalog Load()
    {
        var missions = CatalogInput.Read<Event1PointMission[]>("event-point-missions");

        Validate(missions);
        return new Event1PointMissionCatalog(missions);
    }

    public bool TryGetMission(int missionId, out Event1PointMission? mission) =>
        missionsById.TryGetValue(missionId, out mission);

    private static void Validate(IReadOnlyList<Event1PointMission> missions)
    {
        if (missions.Count != 10 ||
            missions.Select(mission => mission.MissionId).Distinct().Count() != missions.Count)
        {
            throw new InvalidOperationException(
                "The first-event point mission catalog must contain 10 unique missions.");
        }

        for (var index = 0; index < missions.Count; index++)
        {
            var mission = missions[index];
            if (mission.MissionGroupId != MissionGroupId ||
                mission.ConditionId != ConditionId ||
                mission.PointThreshold <= 0 ||
                mission.RewardNumber <= 0 ||
                !PlayerAssetPolicy.IsSupported(mission.RewardType, mission.RewardId))
            {
                throw new InvalidOperationException(
                    "The first-event point mission catalog has invalid mission data or rewards.");
            }

            if (index == 0)
            {
                if (mission.PrerequisiteMissionId is not null)
                {
                    throw new InvalidOperationException(
                        "The first-event point mission cannot have a prerequisite.");
                }

                continue;
            }

            var previous = missions[index - 1];
            if (mission.PointThreshold <= previous.PointThreshold ||
                mission.PrerequisiteMissionId != previous.MissionId)
            {
                throw new InvalidOperationException(
                    "First-event point mission thresholds and prerequisites must form one ordered chain.");
            }
        }
    }
}

public sealed record Event1PointMission(
    int MissionId,
    int MissionGroupId,
    int ConditionId,
    int PointThreshold,
    int RewardType,
    long RewardId,
    long RewardNumber,
    int? PrerequisiteMissionId);
