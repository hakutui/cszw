using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal static class RuinExplorationClock
{
    public const string Revision = "ruin-exploration-local/v1";
    public const string PublishedStart = "2018-01-01 00:00:00";
    public const string PublishedEnd = "2037-12-31 23:59:59";
    private static readonly TimeSpan Japan = TimeSpan.FromHours(9);
    public static readonly DateTimeOffset PermanentEnd = new(2050, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // The native header is an offsetless Japan-time string even in older diagnostic
    // profiles whose configured DateTimeOffset uses +00. Match that displayed clock.
    public static DateTimeOffset FromProtocol(DateTimeOffset serverTime) =>
        new DateTimeOffset(serverTime.DateTime, Japan).ToUniversalTime();

    // Native STACK_TIME uses two indexed offsets from the JST 05:00 DAILY_RESET_TIME, not an interval.
    public static JsonArray GameSettings() => new(
        Setting(3100, "daily_reset_time", 0, GameBusinessCalendar.DailyResetTimeSeconds),
        Setting(3101, "stack_time", 0, 0),
        Setting(3102, "stack_time", 1, 43200),
        // Native stage cards use cleared level + indexed offset and clamp absent
        // targets to the last sourced layer. Offer next, +10 and the highest layer.
        Setting(3103, "ruin_battle_possible_level", 1, 1),
        Setting(3104, "ruin_battle_possible_level", 2, 10),
        Setting(3105, "ruin_battle_possible_level", 3, 100),
        // The native client assigns this setting directly to BattleData.TimeLimit.
        // Its missing-key default is zero. Use a local 180-second compatibility
        // limit until an original 7.4.0 server value can be recovered.
        Setting(3106, "ruin_battle_extension_time", 0, 180),
        Setting(3107, "ruins_cardkey_max_use_num", 0, RuinAdditionalRewardPolicy.MaxUseCount),
        Setting(3108, "max_add_reward_effective_value", 0, RuinExplorationBonusPolicy.MaximumBonusDraws * 10000),
        Setting(3109, "limit_open_treasure_num", 0, PostgresRuinInventoryMutationStore.MaxTreasureOpenCount));

    public static int Stacks(DateTimeOffset after, DateTimeOffset now, int cap)
    {
        if (cap < 1) throw new ArgumentOutOfRangeException(nameof(cap));
        if (now <= after) return 0;
        var count = BoundaryIndex(now) - BoundaryIndex(after);
        return (int)Math.Clamp(count, 0, cap);
    }

    private static long BoundaryIndex(DateTimeOffset value) =>
        (value.ToOffset(Japan).DateTime.Ticks - GameBusinessCalendar.DailyResetOffset.Ticks) / TimeSpan.FromHours(12).Ticks;

    public static string Format(DateTimeOffset value) =>
        value.ToOffset(Japan).ToString(ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);

    private static JsonObject Setting(int id, string key, int index, int value) => new()
    {
        ["id"] = id.ToString(CultureInfo.InvariantCulture), ["key_category"] = key,
        ["key_id"] = index.ToString(CultureInfo.InvariantCulture),
        ["value"] = value.ToString(CultureInfo.InvariantCulture)
    };
}
