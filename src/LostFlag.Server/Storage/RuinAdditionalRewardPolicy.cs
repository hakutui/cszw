using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal static class RuinAdditionalRewardPolicy
{
    // Native items category 400: 40010001..40010020 each grant one exploration
    // reward for ruin 103..122 respectively; 40020001 works on every ruin.
    public const int CommonItemId = 40020001;
    // Local bounded batch limit, also published as ruins_cardkey_max_use_num.
    public const int MaxUseCount = 99;

    internal static JsonArray Normalize(int ruinId, JsonNode? node)
    {
        if (node is not JsonArray { Count: > 0 and <= MaxUseCount } rows)
            throw Invalid();
        var counts = new SortedDictionary<int, int>();
        var total = 0;
        foreach (var value in rows)
        {
            if (value is not JsonObject row || row.Count != 2 ||
                !row.ContainsKey("item_id") || !row.ContainsKey("use_num"))
                throw Invalid();
            var item = Number(row["item_id"]);
            var count = Number(row["use_num"]);
            if (count < 1 || count > MaxUseCount || total > MaxUseCount - count ||
                item != CommonItemId && (item < 40010001 || item > 40010020 || ruinId != item - 40010000 + 102))
                throw Invalid();
            total += count;
            counts[item] = counts.GetValueOrDefault(item) + count;
        }
        return new JsonArray(counts.Select(row => (JsonNode?)new JsonObject
        { ["item_id"] = row.Key, ["use_num"] = row.Value }).ToArray());
    }

    internal static int Number(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<int>(out var number) => number,
        JsonValue value when value.TryGetValue<string>(out var text) &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
        _ => throw Invalid()
    };

    private static ProtocolException Invalid() =>
        new("invalid_ruin_items", "遗迹钥匙或数量不正确，请重新选择。");
}
