using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

internal static class ExpeditionDrawingSelectionPolicy
{
    public static bool IsDisabled(int anyType, long anyId) =>
        anyType == 2202 && anyId == 13_000_001;

    public static JsonArray FilterDisabledRaidDrops(JsonArray drops)
    {
        for (var i = drops.Count - 1; i >= 0; i--)
            if (drops[i] is JsonObject row && row["reward_type"]?.ToString() == "2202" &&
                row["reward_id"]?.ToString() == "13000001")
                drops.RemoveAt(i);
        return drops;
    }

    // Original Master expedition_drawing_elements weights, in the approved
    // request-group order. Four-star and red-white groups retain equal choice.
    public static IReadOnlyList<int> GetWeights(long drawingItemId) => drawingItemId switch
    {
        13_000_001 or 13_000_002 => Array.AsReadOnly([30, 30, 20, 20, 10, 10]),
        13_000_003 => Array.AsReadOnly([35, 35, 20, 20, 10, 10, 60, 60, 40, 40, 20, 20]),
        _ => Array.AsReadOnly(Enumerable.Repeat(1,
            OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(drawingItemId).Count).ToArray())
    };

    public static int SelectRequest(long drawingItemId, Func<int, int> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        var requests = OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(drawingItemId);
        var weights = GetWeights(drawingItemId);
        var total = weights.Sum();
        var ticket = next(total);
        if (ticket < 0 || ticket >= total)
            throw new InvalidOperationException("The expedition drawing random source returned an out-of-range value.");
        for (var index = 0; index < requests.Count; index++)
        {
            if (ticket < weights[index]) return requests[index];
            ticket -= weights[index];
        }
        throw new InvalidOperationException("The expedition drawing weighted choice did not resolve a request.");
    }
}
