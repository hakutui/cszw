using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

/// <summary>
/// The rules that vary between activity groups. Calendar and application
/// releases are deliberately absent: an activity profile is reusable content,
/// not an app-version switch.
/// </summary>
public sealed record EventActivityProfile(
    int EventGroupId,
    string ProfileRevision,
    string ShopConfigVersion,
    IReadOnlyDictionary<int, int> UnitPointBonusPercent,
    IReadOnlyDictionary<long, int> EquipmentPointBonusPercent,
    bool ReleaseStaminaOnDefeat = true,
    bool GrantVictoryRewardsOnDefeat = false,
    bool FreezeBattleSnapshot = true,
    bool SupportsSweep = true,
    long SourceDurationSeconds = 0)
{
    internal FollowupEventBonusGroup? NativeBonus { get; init; }
    public TimeSpan ScaleDelay(EventReleaseDeployment deployment, TimeSpan delay)
    {
        var duration = deployment.EndsAtUtc - deployment.StartsAtUtc;
        if (SourceDurationSeconds <= 0 || EventGroupId <= 5 && duration.TotalSeconds >= SourceDurationSeconds) return delay;
        return TimeSpan.FromTicks((long)(delay.Ticks * (decimal)duration.Ticks /
            TimeSpan.FromSeconds(SourceDurationSeconds).Ticks));
    }
    internal int ResolvePointBonusPercent(IReadOnlyList<BattleDeckPositionSnapshot> deck,
        DateTimeOffset? deploymentStartsAt = null, DateTimeOffset? deploymentEndsAt = null, DateTimeOffset? atUtc = null)
    {
        ArgumentNullException.ThrowIfNull(deck);
        if (NativeBonus is not null)
            return NativeBonus.Calculate(deck, 20, deploymentStartsAt, deploymentEndsAt, atUtc);
        var percent = 0;
        foreach (var position in deck)
        {
            percent += UnitPointBonusPercent.GetValueOrDefault(position.UnitId);
            foreach (var equipment in position.Equipments)
            {
                percent += EquipmentPointBonusPercent.GetValueOrDefault(equipment.EquipmentId);
            }
        }

        return percent;
    }

}

public sealed class EventActivityProfileCatalog
{
    public const string FileName = "event-activity-profiles-v1.json";
    public const string SchemaVersion = "lostflag-event-activity-profiles/v1";

    private readonly IReadOnlyDictionary<int, EventActivityProfile> profilesByGroup;

    internal EventActivityProfileCatalog(IReadOnlyList<EventActivityProfile> profiles)
    {
        if (profiles.Count == 0 || profiles.Any(profile => profile.EventGroupId <= 0) ||
            profiles.Select(profile => profile.EventGroupId).Distinct().Count() != profiles.Count)
        {
            throw new InvalidDataException("Activity profiles must contain unique positive group IDs.");
        }

        if (profiles.Any(profile => !profile.ReleaseStaminaOnDefeat || profile.GrantVictoryRewardsOnDefeat ||
                                   !profile.FreezeBattleSnapshot))
        {
            throw new InvalidDataException(
                "Activity profiles must release stamina on defeat, deny victory rewards on defeat and freeze battle snapshots.");
        }

        Profiles = profiles;
        profilesByGroup = new ReadOnlyDictionary<int, EventActivityProfile>(
            profiles.ToDictionary(profile => profile.EventGroupId));
    }

    public IReadOnlyList<EventActivityProfile> Profiles { get; }

    public static EventActivityProfileCatalog Default { get; } = LoadEmbedded();

    private static EventActivityProfileCatalog LoadEmbedded()
    {
        using var stream = typeof(EventActivityProfileCatalog).Assembly
            .GetManifestResourceStream("LostFlag.EventActivityProfiles")
            ?? throw new InvalidDataException("Embedded activity profiles are missing.");
        using var document = JsonDocument.Parse(stream);
        return ParseDocument(document);
    }

    public static EventActivityProfileCatalog LoadFromContentRoot(string contentRoot) =>
        Load(Path.Combine(contentRoot, FileName));

    public static EventActivityProfileCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var document = JsonDocument.Parse(
            new UTF8Encoding(false, true).GetString(File.ReadAllBytes(path)));
        return ParseDocument(document);
    }

    private static EventActivityProfileCatalog ParseDocument(JsonDocument document)
    {
        var root = document.RootElement;
        if (root.GetProperty("schema_version").GetString() != SchemaVersion)
        {
            throw new InvalidDataException("Unsupported activity-profile schema.");
        }

        var profiles = root.GetProperty("profiles").EnumerateArray().Select(Parse).ToArray();
        var catalog = new EventActivityProfileCatalog(profiles);
        foreach (var profile in profiles)
        {
            var config = EventShopPolicy.GetConfigForEventGroup(profile.ShopConfigVersion, profile.EventGroupId);
            if (!string.Equals(config.ConfigVersion, profile.ShopConfigVersion, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"Activity profile {profile.EventGroupId} has an invalid shop config.");
            }
        }

        return catalog;
    }

    public EventActivityProfile GetRequired(int eventGroupId) =>
        profilesByGroup.TryGetValue(eventGroupId, out var profile)
            ? profile
            : throw new InvalidOperationException($"No activity profile is registered for group {eventGroupId}.");

    public bool TryGet(int eventGroupId, out EventActivityProfile? profile) =>
        profilesByGroup.TryGetValue(eventGroupId, out profile);

    private static EventActivityProfile Parse(JsonElement element)
    {
        var units = ParseBonuses(element, "unit_point_bonus_percent", static value => value.GetInt32());
        var equipment = ParseBonuses(element, "equipment_point_bonus_percent", static value => value.GetInt64());
        var profile = new EventActivityProfile(
            element.GetProperty("event_group_id").GetInt32(),
            RequiredText(element, "profile_revision"),
            RequiredText(element, "shop_config_version"),
            units,
            equipment,
            element.GetProperty("release_stamina_on_defeat").GetBoolean(),
            element.GetProperty("grant_victory_rewards_on_defeat").GetBoolean(),
            element.GetProperty("freeze_battle_snapshot").GetBoolean(),
            element.GetProperty("supports_sweep").GetBoolean(),
            element.TryGetProperty("source_duration_seconds", out var duration) ? duration.GetInt64() : 0);
        if (!FollowupEventBonusCatalog.Default.TryGetGroup(profile.EventGroupId, out var native) || native is null)
            return profile;
        return profile with
        {
            UnitPointBonusPercent = native.PointBonuses(10),
            EquipmentPointBonusPercent = new ReadOnlyDictionary<long, int>(
                native.PointBonuses(20).ToDictionary(pair => (long)pair.Key, pair => pair.Value)),
            // The first five retain their established point calculation and
            // stage-phase duration; their shared list does not add a new clock.
            NativeBonus = profile.EventGroupId <= 5 ? null : native,
            SourceDurationSeconds = profile.EventGroupId <= 5 ? profile.SourceDurationSeconds : native.SourceDurationSeconds
        };
    }

    private static IReadOnlyDictionary<TKey, int> ParseBonuses<TKey>(
        JsonElement element,
        string property,
        Func<JsonElement, TKey> keyParser)
        where TKey : notnull
    {
        var values = new Dictionary<TKey, int>();
        foreach (var bonus in element.GetProperty(property).EnumerateArray())
        {
            var key = keyParser(bonus.GetProperty("id"));
            var percent = bonus.GetProperty("percent").GetInt32();
            if (percent <= 0 || !values.TryAdd(key, percent))
            {
                throw new InvalidDataException($"Activity profile contains an invalid {property} entry.");
            }
        }

        return new ReadOnlyDictionary<TKey, int>(values);
    }

    private static string RequiredText(JsonElement element, string property) =>
        element.GetProperty(property).GetString() is { Length: > 0 } value
            ? value
            : throw new InvalidDataException($"Activity profile property '{property}' is required.");
}
