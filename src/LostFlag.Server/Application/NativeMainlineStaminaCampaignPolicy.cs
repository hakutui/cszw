namespace LostFlag.Server.Application;

internal static class NativeMainlineStaminaCampaignPolicy
{
    // Native 7.4.0 campaigns: content=4, config=7, correction_type=2,
    // correction_value=5000. These seven non-repeating windows do not overlap.
    // CampaignUtility.UpdateCampaignData uses the response's Japan clock;
    // CheckCost halves the cost with integer truncation. Both bounds are inclusive.
    private static readonly (DateTime Start, DateTime End)[] HalfCostWindows =
    [
        (new(2019, 12, 25, 14, 0, 0), new(2020, 1, 1, 13, 59, 59)), // 1
        (new(2020, 2, 26, 14, 0, 0), new(2020, 3, 3, 13, 59, 59)), // 9
        (new(2020, 4, 24, 14, 0, 0), new(2020, 5, 1, 13, 59, 59)), // 10
        (new(2020, 6, 24, 14, 0, 0), new(2020, 6, 30, 13, 59, 59)), // 11
        (new(2020, 8, 24, 14, 0, 0), new(2020, 9, 1, 13, 59, 59)), // 12
        (new(2020, 9, 10, 14, 0, 0), new(2020, 9, 30, 13, 59, 59)), // 13
        (new(2020, 10, 23, 14, 0, 0), new(2020, 10, 30, 13, 59, 59)) // 14
    ];

    public static int Apply(int stageCost, DateTimeOffset? compatibilityTime)
    {
        if (compatibilityTime is null) return stageCost;
        var japanTime = compatibilityTime.Value.ToOffset(TimeSpan.FromHours(9)).DateTime;
        foreach (var (start, end) in HalfCostWindows)
        {
            if (japanTime >= start && japanTime <= end) return stageCost / 2;
        }
        return stageCost;
    }
}
