using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Builds the native notification projection used by the home badges.
/// Counts are derived from durable state on every snapshot so a badge cannot
/// become a fixed placeholder after a restart or a claim.
/// </summary>
internal static class NotificationProtocolProjection
{
    public const string MissionType = "10";
    public const string EventMissionType = "11";
    public const string CharacterMissionType = "12";
    public const string PresentType = "20";
    // Native MenuButtonController.UpdateConquestNotification calls
    // GetNotificationCount(NOTIFICATION_TYPE.Conquest = 30). Type 80 is the
    // separate ruins/exploration system and must not drive the expedition badge.
    public const string ExpeditionType = "30";
    public const string FriendType = "50";
    public const string MercenaryType = "60";
    public const string ExplorationType = "80";
    public const string RescueRequestType = "90";
    private const string AllCategories = "-1";

    public static JsonArray Build(IReadOnlyList<ExpeditionRequestState> expeditionRequests)
    {
        ArgumentNullException.ThrowIfNull(expeditionRequests);

        var claimableExpeditions = expeditionRequests.Count(request =>
            request.Status == ExpeditionLifecycleStatus.Claimable);

        return new JsonArray
        {
            Notification(
                ExpeditionType,
                new JsonArray
                {
                    Property(AllCategories, claimableExpeditions)
                })
        };
    }

    public static JsonArray Build(
        IReadOnlyList<ExpeditionRequestState> expeditionRequests,
        JsonObject? missionBody,
        int presentCount,
        IReadOnlyDictionary<int, int>? characterMissionCounts = null)
    {
        var notifications = Build(expeditionRequests);
        var missions = BuildMissions(missionBody, characterMissionCounts);
        notifications.Insert(0, missions[0]!.DeepClone());
        foreach (var item in missions.Skip(1)) notifications.Add(item!.DeepClone());
        notifications.Add(BuildPresents(presentCount)[0]!.DeepClone());
        return notifications;
    }

    public static JsonArray BuildMissions(
        JsonObject? missionBody,
        IReadOnlyDictionary<int, int>? characterMissionCounts = null)
    {
        var notifications = new JsonArray();
        var characterMissions = new JsonArray();
        if (characterMissionCounts is not null)
            foreach (var (unitId, count) in characterMissionCounts.OrderBy(entry => entry.Key))
                characterMissions.Add(Property(
                    unitId.ToString(CultureInfo.InvariantCulture), count));

        notifications.Add(Notification(CharacterMissionType, characterMissions));
        notifications.Add(Notification(MissionType, new JsonArray
        {
            // Native MissionMode + 1 is the category; the home icon sums these.
            Property("1", CountClaimableMissions(missionBody, "daily_missions")),
            Property("2", CountClaimableMissions(missionBody, "normal_missions")),
            Property("3", CountClaimableMissions(missionBody, "campaign_missions"))
        }));
        notifications.Add(Notification(EventMissionType, new JsonArray
        {
            Property("0", CountClaimableMissions(missionBody, "event_missions"))
        }));
        return notifications;
    }

    public static JsonArray BuildPresents(int count) =>
        new(Notification(PresentType, new JsonArray { Property("0", Math.Max(0, count)) }));

    internal static JsonArray BuildActivities(int incomingFriends, int mercenaryRewards,
        int rescueResults, IReadOnlyDictionary<int, int> ruinStacks) => new(
        Notification(FriendType, new JsonArray { Property(AllCategories, incomingFriends) }),
        Notification(MercenaryType, new JsonArray { Property(AllCategories, mercenaryRewards) }),
        Notification(ExplorationType, ruinStacks.Count == 0
            ? new JsonArray { Property(AllCategories, 0) }
            : new JsonArray(ruinStacks.OrderBy(row => row.Key).Select(row => (JsonNode?)Property(
                row.Key.ToString(CultureInfo.InvariantCulture), row.Value)).ToArray())),
        Notification(RescueRequestType, new JsonArray { Property(AllCategories, rescueResults) }));

    internal static int CountClaimableMissions(JsonObject? missionBody, string category) =>
        missionBody?["missions"]?[category] is JsonArray rows
            ? rows.Count(row => row?["status"]?.GetValue<string>() == "2")
            : 0;

    private static JsonObject Notification(string type, JsonArray data) =>
        new()
        {
            ["type"] = type,
            ["data"] = data
        };

    private static JsonObject Property(string category, int count) =>
        new()
        {
            ["category"] = category,
            ["count"] = count.ToString(CultureInfo.InvariantCulture),
            ["is_full"] = "0"
        };
}
