using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Storage;

/// <summary>
/// Immutable character-mission definitions exported from the versioned Master
/// snapshot. The JSON is embedded by the host project; it is not read from a
/// mutable content-root file at runtime.
/// </summary>
public sealed class CharacterMissionCatalog
{
    public const string Revision = "lf-character-missions-v1";
    public const string FileName = "character-missions-v1.json";
    public const string ResourceName = "LostFlag.CharacterMissions";

    /// <summary>Mission rewardType whose rewardId names a Master assortment group.</summary>
    public const int AssortmentGroupRewardType = 101;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly IReadOnlySet<int> SupportedConditionTypes =
        new HashSet<int> { 202, 203, 204, 205, 206, 207, 311, 1202, 1204 };

    private readonly IReadOnlyDictionary<int, CharacterMissionGroup> groupsById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<CharacterMissionGroup>> groupsByUnitId;
    private readonly IReadOnlyDictionary<int, CharacterMissionDefinition> missionsById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<CharacterMissionDefinition>> missionsByUnitId;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<CharacterMissionAssortmentRow>> assortmentsByGroupId;

    private CharacterMissionCatalog(
        IReadOnlyList<CharacterMissionGroup> groups,
        IReadOnlyList<CharacterMissionAssortmentRow> assortments)
    {
        Groups = new ReadOnlyCollection<CharacterMissionGroup>(groups.ToArray());
        Assortments = new ReadOnlyCollection<CharacterMissionAssortmentRow>(assortments.ToArray());
        groupsById = new ReadOnlyDictionary<int, CharacterMissionGroup>(
            Groups.ToDictionary(group => group.GroupId));
        missionsById = new ReadOnlyDictionary<int, CharacterMissionDefinition>(
            Groups.SelectMany(group => group.Missions)
                .ToDictionary(mission => mission.MissionId));
        groupsByUnitId = new ReadOnlyDictionary<int, IReadOnlyList<CharacterMissionGroup>>(
            Groups.GroupBy(group => group.UnitId)
                .ToDictionary(
                    grouped => grouped.Key,
                    grouped => (IReadOnlyList<CharacterMissionGroup>)
                        new ReadOnlyCollection<CharacterMissionGroup>(grouped.ToArray())));
        assortmentsByGroupId = new ReadOnlyDictionary<int, IReadOnlyList<CharacterMissionAssortmentRow>>(
            Assortments.GroupBy(row => row.AssortmentGroupId)
                .ToDictionary(
                    grouped => grouped.Key,
                    grouped => (IReadOnlyList<CharacterMissionAssortmentRow>)
                        new ReadOnlyCollection<CharacterMissionAssortmentRow>(grouped.ToArray())));
        missionsByUnitId = new ReadOnlyDictionary<int, IReadOnlyList<CharacterMissionDefinition>>(
            groupsByUnitId.ToDictionary(
                pair => pair.Key,
                pair => (IReadOnlyList<CharacterMissionDefinition>)
                    new ReadOnlyCollection<CharacterMissionDefinition>(
                        pair.Value.SelectMany(group => group.Missions).ToArray())));
        MaxMissionsPerUnit = missionsByUnitId.Values
            .Select(missions => missions.Count)
            .DefaultIfEmpty(0)
            .Max();
    }

    public IReadOnlyList<CharacterMissionGroup> Groups { get; }

    internal IReadOnlyList<CharacterMissionAssortmentRow> Assortments { get; }

    /// <summary>
    /// Most missions any one unit owns across its groups. The client's claim-all
    /// sends every mission ID of the tab, so this bounds a reward_gain request.
    /// </summary>
    public int MaxMissionsPerUnit { get; }

    /// <summary>
    /// Ledger grants paid for <paramref name="mission"/>, filtered by
    /// <see cref="PlayerAssetPolicy.IsSupported"/>.
    /// </summary>
    internal IReadOnlyList<CharacterMissionRewardGrant> GetRewardGrants(
        CharacterMissionDefinition mission)
    {
        ArgumentNullException.ThrowIfNull(mission);
        if (mission.RewardType == AssortmentGroupRewardType)
        {
            var assortmentGroupId = checked((int)mission.RewardId);
            return assortmentsByGroupId.TryGetValue(assortmentGroupId, out var rows)
                ? rows
                    .Where(row => PlayerAssetPolicy.IsSupported(row.AnyType, row.AnyId))
                    .OrderBy(row => row.Id)
                    .Select(row => new CharacterMissionRewardGrant(
                        row.AnyType,
                        row.AnyId,
                        row.AnyNum,
                        row.AssortmentGroupId,
                        row.Id))
                    .ToArray()
                : Array.Empty<CharacterMissionRewardGrant>();
        }

        if (!PlayerAssetPolicy.IsSupported(mission.RewardType, mission.RewardId))
        {
            return Array.Empty<CharacterMissionRewardGrant>();
        }

        return
        [
            new CharacterMissionRewardGrant(
                mission.RewardType,
                mission.RewardId,
                mission.RewardNum,
                AssortmentGroupId: 0,
                AssortmentId: 0)
        ];
    }

    public bool TryGetGroup(int groupId, out CharacterMissionGroup? group) =>
        groupsById.TryGetValue(groupId, out group);

    public bool TryGetMission(int missionId, out CharacterMissionDefinition? mission) =>
        missionsById.TryGetValue(missionId, out mission);

    public IReadOnlyList<CharacterMissionGroup> GetGroupsForUnit(int unitId) =>
        groupsByUnitId.TryGetValue(unitId, out var groups) ? groups : Array.Empty<CharacterMissionGroup>();

    public IReadOnlyList<CharacterMissionDefinition> GetMissionsForUnit(int unitId) =>
        missionsByUnitId.TryGetValue(unitId, out var missions)
            ? missions
            : Array.Empty<CharacterMissionDefinition>();

    /// <summary>
    /// Loads the catalog from the resource registered by the server project.
    /// The resource name is intentionally a logical name so this code never
    /// depends on the deployment content-root path.
    /// </summary>
    public static CharacterMissionCatalog Load()
    {
        using var stream = typeof(CharacterMissionCatalog).Assembly
            .GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"The embedded character-mission catalog '{ResourceName}' is missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Load(buffer.ToArray());
    }

    /// <summary>
    /// Parses a schema-shaped document for focused validation fixtures. The
    /// production <see cref="Load()"/> path remains embedded-resource based.
    /// </summary>
    internal static CharacterMissionCatalog Load(ReadOnlySpan<byte> json)
    {
        var document = JsonSerializer.Deserialize<Document>(json, JsonOptions)
            ?? throw new InvalidDataException("The character-mission catalog is empty.");
        var validated = Validate(document);
        return new CharacterMissionCatalog(validated.Groups, validated.Assortments);
    }

    internal static CharacterMissionCatalog LoadJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return Load(Encoding.UTF8.GetBytes(json));
    }

    private static ValidatedCatalog Validate(Document document)
    {
        if (!string.Equals(document.Revision, Revision, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"Unsupported character-mission catalog revision '{document.Revision}'.");
        }

        if (document.Groups is null || document.Groups.Length == 0)
        {
            throw new InvalidDataException("The character-mission catalog has no groups.");
        }

        var groups = new List<CharacterMissionGroup>(document.Groups.Length);
        var groupIds = new HashSet<int>();
        var missionIds = new HashSet<int>();
        var previousGroupId = 0;

        foreach (var sourceGroup in document.Groups)
        {
            if (sourceGroup is null || sourceGroup.GroupId <= 0 || sourceGroup.UnitId <= 0 ||
                sourceGroup.Missions is null || sourceGroup.Missions.Count == 0 ||
                sourceGroup.GroupId <= previousGroupId || !groupIds.Add(sourceGroup.GroupId))
            {
                throw new InvalidDataException(
                    "Character-mission groups must have unique positive IDs and be sorted by groupId.");
            }

            previousGroupId = sourceGroup.GroupId;
            var missions = new List<CharacterMissionDefinition>(sourceGroup.Missions.Count);
            var previousSortNo = 0;
            foreach (var sourceMission in sourceGroup.Missions)
            {
                if (sourceMission is null || sourceMission.MissionId <= 0 ||
                    sourceMission.SortNo < previousSortNo ||
                    !missionIds.Add(sourceMission.MissionId) ||
                    string.IsNullOrWhiteSpace(sourceMission.Description) ||
                    !SupportedConditionTypes.Contains(sourceMission.ConditionType) ||
                    sourceMission.ConditionValue < 0 || sourceMission.RewardNum <= 0)
                {
                    throw new InvalidDataException(
                        $"Character-mission group {sourceGroup.GroupId} contains invalid or unsorted data.");
                }
                if (sourceMission.RewardType == AssortmentGroupRewardType)
                {
                    if (sourceMission.RewardId <= 0 || sourceMission.RewardId > int.MaxValue)
                    {
                        throw new InvalidDataException(
                            $"Character mission {sourceMission.MissionId} has an invalid assortment group ID.");
                    }
                }
                else if (!PlayerAssetPolicy.IsSupported(sourceMission.RewardType, sourceMission.RewardId))
                {
                    throw new InvalidDataException(
                        $"Character mission {sourceMission.MissionId} has an unsupported direct reward.");
                }

                previousSortNo = sourceMission.SortNo;
                missions.Add(sourceMission with
                {
                    SubCondition = sourceMission.SubCondition ?? string.Empty
                });
            }

            groups.Add(sourceGroup with
            {
                Missions = new ReadOnlyCollection<CharacterMissionDefinition>(missions)
            });
        }

        var assortmentRows = document.Assortments ?? [];
        var uniqueAssortmentIds = new HashSet<int>();
        var previousAssortmentGroupId = 0;
        var previousAssortmentId = 0;
        foreach (var row in assortmentRows)
        {
            if (row is null || row.Id <= 0 || row.AssortmentGroupId <= 0 || row.AnyType <= 0 ||
                row.AnyId < 0 || row.AnyNum <= 0 || !uniqueAssortmentIds.Add(row.Id) ||
                row.AssortmentGroupId < previousAssortmentGroupId ||
                row.AssortmentGroupId == previousAssortmentGroupId && row.Id <= previousAssortmentId)
            {
                throw new InvalidDataException(
                    "Character-mission assortment rows must be valid, unique, and sorted by group ID and row ID.");
            }

            previousAssortmentGroupId = row.AssortmentGroupId;
            previousAssortmentId = row.Id;
        }

        var referencedAssortmentGroupIds = groups
            .SelectMany(group => group.Missions)
            .Where(mission => mission.RewardType == AssortmentGroupRewardType)
            .Select(mission => checked((int)mission.RewardId))
            .ToHashSet();
        var rowsByAssortmentGroupId = assortmentRows
            .GroupBy(row => row.AssortmentGroupId)
            .ToDictionary(group => group.Key, group => group.ToArray());

        if (rowsByAssortmentGroupId.Keys.Any(groupId => !referencedAssortmentGroupIds.Contains(groupId)))
        {
            throw new InvalidDataException(
                "Character-mission catalog contains an unreferenced assortment group.");
        }

        foreach (var assortmentGroupId in referencedAssortmentGroupIds)
        {
            if (!rowsByAssortmentGroupId.TryGetValue(assortmentGroupId, out var rows) || rows.Length == 0)
            {
                throw new InvalidDataException(
                    $"Character-mission reward references missing assortment group {assortmentGroupId}.");
            }

            if (!rows.Any(row => PlayerAssetPolicy.IsSupported(row.AnyType, row.AnyId)))
            {
                throw new InvalidDataException(
                    $"Character-mission assortment group {assortmentGroupId} has no supported reward rows.");
            }
        }

        return new ValidatedCatalog(
            new ReadOnlyCollection<CharacterMissionGroup>(groups),
            new ReadOnlyCollection<CharacterMissionAssortmentRow>(assortmentRows));
    }

    private sealed record Document(
        string? Revision,
        CharacterMissionGroup[]? Groups,
        CharacterMissionAssortmentRow[]? Assortments);

    private sealed record ValidatedCatalog(
        IReadOnlyList<CharacterMissionGroup> Groups,
        IReadOnlyList<CharacterMissionAssortmentRow> Assortments);
}

/// <summary>One Master <c>assortments</c> row referenced by a rewardType 101 mission.</summary>
public sealed record CharacterMissionAssortmentRow(
    int Id,
    int AssortmentGroupId,
    int AnyType,
    long AnyId,
    long AnyNum);

public sealed record CharacterMissionGroup(
    int GroupId,
    int UnitId,
    int Priority,
    int ResetType,
    IReadOnlyList<CharacterMissionDefinition> Missions);

public sealed record CharacterMissionDefinition(
    int MissionId,
    int SortNo,
    string Description,
    int ConditionType,
    int ConditionId,
    int SubConditionType,
    string SubCondition,
    long ConditionValue,
    int RewardType,
    long RewardId,
    long RewardNum,
    int UnlockConditionType,
    int UnlockConditionId,
    long UnlockConditionValue);
