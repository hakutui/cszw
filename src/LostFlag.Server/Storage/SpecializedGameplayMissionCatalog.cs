using System.Globalization;
using System.Numerics;
using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

internal sealed class SpecializedGameplayMissionCatalog
{
    internal const string Revision = "lf-specialized-gameplay-missions-native-v1";
    private readonly Dictionary<int, SpecializedGameplayMission> byId;
    internal IReadOnlyList<SpecializedGameplayMission> Missions { get; }
    internal IReadOnlyDictionary<int, int> SynonymSeries { get; }
    private SpecializedGameplayMissionCatalog(Document document)
    {
        Missions = document.Missions.Select(mission => mission with
        {
            Rewards = Array.AsReadOnly(mission.Rewards.Select(ActivityRecruitmentTicketPolicy.Normalize).ToArray())
        }).ToArray();
        byId = Missions.ToDictionary(m => m.MissionId);
        SynonymSeries = document.Synonyms.ToDictionary(s => s.Id, s => s.SeriesId);
        foreach (var m in Missions)
            m.Target = BigInteger.Parse(m.ConditionType == 1704 ? document.HugeIntConditions[m.ConditionValue] : m.ConditionValue,
                CultureInfo.InvariantCulture);
        int[] eventGroups = [0, 70, 73, 76, 79, 82];
        if (document.Revision != Revision || Missions.Count != 687 ||
            !Missions.Where(m => m.EventTotalWarId > 0).GroupBy(m => m.EventTotalWarId).OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count())).SequenceEqual(new[] { (1, 37), (2, 36), (3, 39), (4, 36), (5, 33) }) ||
            !Missions.Where(m => m.Mode == GameplayMode.TotalWar).GroupBy(m => m.MissionGroupId / 1000 % 1000).OrderBy(g => g.Key)
                .Select(g => (g.Key, g.Count())).SequenceEqual(new[] { (70, 79), (73, 78), (76, 81), (79, 78), (82, 75) }) ||
            Missions.Any(m => m.EventTotalWarId != 0 && (m.EventTotalWarId is < 1 or > 5 ||
                m.MissionGroupId / 1000 % 1000 != eventGroups[m.EventTotalWarId] ||
                m.ConditionType is not (203 or 204 or 311 or 601) ||
                (m.ConditionType == 311 ? m.ConditionId != 0 || m.SubConditionType != 2 || m.SubCondition <= 0
                    : m.ConditionId <= 0 || m.SubConditionType != 0 || m.SubCondition != 0) ||
                m.Rewards.Any(r => r.AnyType == 1032 && r.AnyId != eventGroups[m.EventTotalWarId] ||
                    r.AnyType == 1033 && r.AnyId != m.EventTotalWarId))) ||
            !Missions.Where(m => m.EventTotalWarId == 0).GroupBy(m => m.MissionGroupId).OrderBy(g => g.Key).Select(g => (g.Key, g.Count())).SequenceEqual(
                CatalogInput.Read<Dictionary<int, int>>("mission-group-counts")
                    .OrderBy(pair => pair.Key).Select(pair => (pair.Key, pair.Value))) ||
            Missions.Any(m => m.Target <= 0 || m.ResetType is < 0 or > 2 || m.Rewards.Count == 0 ||
                m.PrerequisiteMissionId is int prior && !byId.ContainsKey(prior) ||
                m.Rewards.Any(r => r.Amount <= 0 || r.AnyType is not (1032 or 1033 or 7011 or 2202) &&
                    !PlayerAssetPolicy.IsSupported(r.AnyType, r.AnyId))))
            throw new InvalidDataException("The specialized mission catalog differs from native Master.");

        // Historical ruin-specific missions are permanent, once-only archives while
        // ruins are published. Keep the existing raid/total-war catalog independent.
        var ruinMissions = LoadRuinEventMissions();
        foreach (var mission in ruinMissions)
            if (!byId.TryAdd(mission.MissionId, mission))
                throw new InvalidDataException("A recovered ruin mission overlaps another gameplay mission.");
        if (ruinMissions.Any(m => m.PrerequisiteMissionId is int prior && !byId.ContainsKey(prior)))
            throw new InvalidDataException("A recovered ruin mission prerequisite is missing.");
        var raidMissions = LoadRaidEventMissions();
        foreach (var old in document.Missions.Where(m => m.Mode == GameplayMode.Raid)) byId.Remove(old.MissionId);
        foreach (var mission in raidMissions)
            if (!byId.TryAdd(mission.MissionId, mission))
                throw new InvalidDataException("A recovered raid mission overlaps another mission.");
        if (raidMissions.Any(m => m.PrerequisiteMissionId is int prior && !byId.ContainsKey(prior)))
            throw new InvalidDataException("A recovered raid prerequisite is missing.");
        Missions = raidMissions.Concat(Missions.Where(m => m.Mode != GameplayMode.Raid)).Concat(ruinMissions).ToArray();
    }

    private static IReadOnlyList<SpecializedGameplayMission> LoadRaidEventMissions()
    {
        using var stream = typeof(SpecializedGameplayMissionCatalog).Assembly.GetManifestResourceStream("LostFlag.RaidEventMissions")
            ?? throw new InvalidDataException("Raid event missions are missing.");
        var document = JsonSerializer.Deserialize<RaidEventDocument>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Raid event missions are empty.");
        var missions = document.Missions.Select(mission => mission with
        {
            Rewards = Array.AsReadOnly(mission.Rewards.Select(ActivityRecruitmentTicketPolicy.Normalize).ToArray())
        }).ToArray();
        foreach (var mission in missions) mission.Target = BigInteger.Parse(mission.ConditionValue, CultureInfo.InvariantCulture);
        if (document.Revision != "lf-raid-event-missions-native-v1" || document.ExpectedMissionCount != 391 || missions.Length != 391 ||
            missions.Select(m => m.MissionId).Distinct().Count() != 391 ||
            Enumerable.Range(1, 17).Any(id => missions.Count(m => m.EventRaidId == id && m.ConditionType == 1) != 1) ||
            missions.Any(m => m.EventRaidId is < 1 or > 17 || m.Target <= 0 || m.PeriodWindowSeconds <= 0 ||
                m.ConditionType is not (1 or 1303 or 1306) ||
                m.ConditionType == 1303 && m.ConditionId != m.EventRaidId ||
                m.ConditionType == 1306 && m.ConditionId != RaidCalendar.EventGroups[m.EventRaidId - 1] ||
                m.Rewards.Count == 0 || m.Rewards.Any(r => r.Amount <= 0 ||
                    r.AnyType is not (7011 or 2501) && !PlayerAssetPolicy.IsSupported(r.AnyType, r.AnyId))))
            throw new InvalidDataException("The recovered raid missions differ from native Master.");
        return missions;
    }

    private static IReadOnlyList<SpecializedGameplayMission> LoadRuinEventMissions()
    {
        using var stream = typeof(SpecializedGameplayMissionCatalog).Assembly.GetManifestResourceStream("LostFlag.RuinEventMissions")
            ?? throw new InvalidDataException("Event ruin missions are missing.");
        var document = JsonSerializer.Deserialize<RuinEventDocument>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Event ruin missions are empty.");
        var missions = document.Missions;
        if (document.Revision != "lf-ruin-event-missions-native-v1" || document.ExpectedMissionCount != 890 || missions.Length != 890 ||
            !document.ExpectedRuinIds.SequenceEqual(Enumerable.Range(101, 22)) ||
            !missions.Select(m => m.ConditionId).Distinct().Order().SequenceEqual(document.ExpectedRuinIds) ||
            missions.Select(m => m.MissionGroupId).Distinct().Count() != 42 ||
            missions.Count(m => m.ConditionType == 1401) != 490 || missions.Count(m => m.ConditionType == 1411) != 400 ||
            missions.Any(m => m.Category != 5 || m.ResetType != 0 || m.EventTotalWarId != 0 ||
                m.StartsAfterSeconds != 0 || m.EndsAfterSeconds != 0 || m.Rewards.Count == 0 ||
                m.Rewards.Any(r => r.Amount <= 0 || r.AnyType is not (10101 or 10201 or 2601) ||
                    !PlayerAssetPolicy.IsSupported(r.AnyType, r.AnyId))))
            throw new InvalidDataException("Event ruin missions differ from their recovered native closure.");
        foreach (var mission in missions)
        {
            mission.Target = BigInteger.Parse(mission.ConditionValue, CultureInfo.InvariantCulture);
            if (mission.Target <= 0) throw new InvalidDataException("Event ruin mission target is invalid.");
        }
        return missions;
    }

    internal static SpecializedGameplayMissionCatalog Load()
    {
        using var stream = typeof(SpecializedGameplayMissionCatalog).Assembly.GetManifestResourceStream("LostFlag.SpecializedMissions")
            ?? throw new InvalidDataException("Specialized missions are missing.");
        return new(JsonSerializer.Deserialize<Document>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new InvalidDataException("Specialized missions are empty."));
    }

    internal bool TryGet(int id, out SpecializedGameplayMission? mission) => byId.TryGetValue(id, out mission);
    internal static DateOnly ClaimDate(SpecializedGameplayMission mission, DateTimeOffset now) => mission.ResetType switch
    {
        1 => GameBusinessCalendar.GetBusinessDate(now),
        2 => GameBusinessCalendar.GetWeekStart(GameBusinessCalendar.GetBusinessDate(now)),
        _ => new DateOnly(1970, 1, 1)
    };
    internal static DateTimeOffset BusinessStart(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.FromTimeSpan(GameBusinessCalendar.DailyResetOffset)), TimeSpan.FromHours(9));
    internal static string ScopeKey(SpecializedGameplayMission mission, GameplayPublicationOptions options) =>
        mission.IsEvent ? "event:" + WindowOptions(mission, options).StartsAtUtc.UtcTicks.ToString(CultureInfo.InvariantCulture) : "permanent";
    private static GameplayPublicationOptions WindowOptions(SpecializedGameplayMission mission, GameplayPublicationOptions options) =>
        mission.Mode == GameplayMode.TotalWar ? options.ForTotalWarPeriod(mission.TotalWarId) :
        mission.EventRaidId > 0 ? options.ForRaidPeriod(mission.EventRaidId) : options;
    internal static DateTimeOffset AvailableFrom(SpecializedGameplayMission mission, GameplayPublicationOptions options)
    {
        options = WindowOptions(mission, options);
        return mission.IsEvent ? options.StartsAtUtc + Scale(mission.StartsAfterSeconds, mission.NativeWindowSeconds, options) : options.StartsAtUtc;
    }
    internal static bool IsAvailable(SpecializedGameplayMission mission, GameplayPublicationOptions options, DateTimeOffset now)
    {
        if (mission.EventRaidId > 0 && options.EnableRaidMonthlyCalendar)
        {
            if (!options.EnforceWindow || !options.EnableRaid) return false;
            var window = RaidCalendar.Window(options, mission.EventRaidId);
            // Retain native claim grace (usually one day; final period eleven days),
            // rather than stretching its grace when compressing combat into a month.
            var end = window.BattleEnd.AddSeconds(Math.Max(0, mission.EndsAfterSeconds + 1 - mission.NativeWindowSeconds));
            return now >= AvailableFrom(mission, options) && now < end;
        }
        if (mission.EventRaidId is > 0 and < 17) return false; // Legacy single-period configuration remains compatible.
        options = WindowOptions(mission, options);
        return options.IsPublished(mission.Mode, now) && (!mission.IsEvent ||
            now >= AvailableFrom(mission, options) && now < options.StartsAtUtc + Scale(mission.EndsAfterSeconds + 1, mission.NativeWindowSeconds, options));
    }
    internal static bool IsForTotalWar(SpecializedGameplayMission mission, TotalWarDefinition totalWar) =>
        (mission.EventTotalWarId == totalWar.Id ||
         mission.ConditionType is 1702 or 1704 && mission.ConditionId == totalWar.Id ||
         mission.ConditionType == 1703 && mission.ConditionId == totalWar.EventGroupId) &&
        mission.Rewards.All(r => r.AnyType switch
        {
            1032 => r.AnyId == totalWar.EventGroupId,
            1033 => r.AnyId == totalWar.Id,
            _ => true
        });
    private static TimeSpan Scale(long seconds, long nativeSeconds, GameplayPublicationOptions options) =>
        TimeSpan.FromTicks(decimal.ToInt64((decimal)seconds * (options.EndsAtUtc - options.StartsAtUtc).Ticks / nativeSeconds));
    private sealed record Document(string Revision, SpecializedGameplayMission[] Missions,
        Dictionary<string, string> HugeIntConditions, Synonym[] Synonyms);
    private sealed record Synonym(int Id, int SeriesId);
    private sealed record RuinEventDocument(string Revision, int ExpectedMissionCount, int[] ExpectedRuinIds,
        SpecializedGameplayMission[] Missions);
    private sealed record RaidEventDocument(string Revision, int ExpectedMissionCount, SpecializedGameplayMission[] Missions);
}

internal sealed record SpecializedGameplayMission(
    int MissionId, int MissionGroupId, int Category, int ResetType,
    int ConditionType, int ConditionId, int SubConditionType, int SubCondition, string ConditionValue,
    int? PrerequisiteMissionId, long StartsAfterSeconds, long EndsAfterSeconds,
    IReadOnlyList<LaunchMissionReward> Rewards, long PeriodWindowSeconds = 0, int EventTotalWarId = 0, int EventRaidId = 0)
{
    internal BigInteger Target { get; set; }
    internal int TotalWarId => EventTotalWarId > 0 ? EventTotalWarId :
        ConditionType == 1703 ? (ConditionId - 70) / 3 + 1 : ConditionId;
    internal bool IsEvent => EventTotalWarId > 0 || ConditionType is 1 or 1303 or 1306 or 1702 or 1703 or 1704;
    internal GameplayMode Mode => EventTotalWarId > 0 ? GameplayMode.TotalWar : ConditionType switch
    {
        1 or 1303 or 1306 => GameplayMode.Raid,
        1702 or 1703 or 1704 => GameplayMode.TotalWar,
        1601 => GameplayMode.Rescue,
        _ => GameplayMode.Ruin
    };
    internal long NativeWindowSeconds => PeriodWindowSeconds > 0 ? PeriodWindowSeconds :
        ConditionType == 1 ? 3_628_800 : Mode == GameplayMode.Raid ? 4_579_200 : 2_592_000;
}
