using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>
/// Compares two protocol payload snapshots taken around a request that is
/// expected to leave the player untouched.
/// </summary>
internal static class ProtocolSnapshotComparison
{
    /// <summary>
    /// The stamina refill stamps are projected against the server_time each
    /// response carries, so they legitimately advance between two reads taken
    /// a second apart even when nothing was mutated. Comparing the raw JSON
    /// therefore treats the passage of time as a mutation and fails at random.
    /// </summary>
    private const string ClockPlaceholder = "<clock>";

    private static readonly string[] ClockDrivenFields =
    [
        "stamina_last_recovery_time",
        "stamina_full_recovery_time",
    ];

    /// <summary>
    /// Asserts that nothing but the clock moved between the two snapshots.
    /// </summary>
    public static void AssertUnchanged(JsonNode before, JsonNode after)
    {
        Assert.Equal(
            PinClockDrivenFields(before).ToJsonString(),
            PinClockDrivenFields(after).ToJsonString());
    }

    /// <summary>
    /// Returns a copy of <paramref name="node"/> with every clock-driven
    /// timestamp replaced by a fixed marker, at any depth.
    /// </summary>
    private static JsonNode PinClockDrivenFields(JsonNode node)
    {
        var copy = JsonNode.Parse(node.ToJsonString())!;
        Pin(copy);
        return copy;

        static void Pin(JsonNode? current)
        {
            switch (current)
            {
                case JsonObject obj:
                    foreach (var key in obj.Select(pair => pair.Key).ToArray())
                    {
                        if (ClockDrivenFields.Contains(key))
                        {
                            obj[key] = ClockPlaceholder;
                        }
                        else
                        {
                            Pin(obj[key]);
                        }
                    }

                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Pin(item);
                    }

                    break;
            }
        }
    }
}
