namespace LostFlag.Server.Tests;

public sealed record P1EventStageScenario(
    int StageId,
    IReadOnlyList<int> PublishedStageIds,
    IReadOnlyList<int> ClearedStageIdsBefore,
    int? RequiredClearedStageId)
{
    public IReadOnlyList<int> VisibleStageIdsWhenLocked =>
        PublishedStageIds.Where(stageId => stageId != StageId).ToArray();

    public IReadOnlyList<int> ClearedStageIdsWhenUnlocked =>
        RequiredClearedStageId is int stageId
            ? [.. ClearedStageIdsBefore, stageId]
            : ClearedStageIdsBefore;

    public override string ToString() => $"P1-{StageId}";
}

public sealed record P1EventStageLifecycleScenario(
    P1EventStageScenario Unlock,
    int StaminaCost,
    int EventPoint,
    int PlayerExperience,
    int UnitExperience,
    int SkillPoints = 10,
    int FirstClearBonusPlayerExperience = 1000,
    int VictoryFreeCoin = 20)
{
    public int StageId => Unlock.StageId;

    public int FirstClearPlayerExperience =>
        PlayerExperience + FirstClearBonusPlayerExperience;

    public override string ToString() => Unlock.ToString();
}

internal static class P1EventStageScenarios
{
    public static IReadOnlyList<P1EventStageScenario> FirstFive { get; } =
    [
        new(5001101, [5001101], [], null),
        new(5001102, [5001101, 5001102], [], 5001101),
        new(5001103, [5001101, 5001102, 5001103], [5001101], 5001102),
        new(
            5001104,
            [5001101, 5001102, 5001103, 5001104],
            [5001101, 5001102],
            5001103),
        new(
            5001105,
            [5001101, 5001102, 5001103, 5001104, 5001105],
            [5001101, 5001102, 5001103],
            5001104)
    ];

    public static IReadOnlyList<P1EventStageScenario> FirstTen { get; } =
    [
        .. FirstFive,
        new(
            5001106,
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106],
            [5001101, 5001102, 5001103, 5001104, 5001105],
            5001105),
        new(
            5001107,
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107],
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106],
            5001106),
        new(
            5001108,
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107, 5001108],
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107],
            5001107),
        new(
            5001109,
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107, 5001108, 5001109],
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107, 5001108],
            5001108),
        new(
            5001110,
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107, 5001108, 5001109, 5001110],
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106, 5001107, 5001108, 5001109],
            5001109)
    ];

    public static IReadOnlyList<P1EventStageLifecycleScenario> PostStageFiveLifecycle { get; } =
    [
        new(FirstTen[5], 15, 20, 69, 60),
        new(FirstTen[6], 16, 25, 81, 64),
        new(FirstTen[7], 16, 25, 98, 80),
        new(FirstTen[8], 16, 25, 112, 80),
        new(FirstTen[9], 16, 30, 112, 80)
    ];

    public static IReadOnlyList<int> TenStagePublishedEpisodeIds { get; } =
    [
        30010001,
        30010002,
        30010003,
        30010004,
        30010005,
        30010006,
        30010007,
        30010008,
        30010009,
        30010010,
        30010011,
        30010012,
        30010013,
        30010014
    ];

    public static IEnumerable<object[]> UnlockFailureCases =>
        FirstFive
            .Where(scenario => scenario.RequiredClearedStageId is not null)
            .Select(scenario => new object[] { scenario });

    public static IEnumerable<object[]> UnlockSuccessCases =>
        FirstFive
            .Where(scenario => scenario.RequiredClearedStageId is not null)
            .Select(scenario => new object[] { scenario });

    public static IEnumerable<object[]> PostStageFiveUnlockSuccessCases =>
        PostStageFiveLifecycle.Select(scenario => new object[] { scenario.Unlock });

    public static IEnumerable<object[]> PostStageFiveLifecycleCases =>
        PostStageFiveLifecycle.Select(scenario => new object[] { scenario });
}
