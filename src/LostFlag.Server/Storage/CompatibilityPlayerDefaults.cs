namespace LostFlag.Server.Storage;

public static class CompatibilityPlayerDefaults
{
    public const int FirstStarterUnitId = 101;

    public const int FavoriteUnitId = 201;

    public const int StarterLevel = 1;

    public const int StarterExp = 0;

    public const int StarterPromotionLevel = 0;

    public const int StarterUnitRank = 1;

    /// <summary>
    /// 契約 Lv0 baseline; must equal <c>UnitPromotionCatalog</c> <c>BaselineSkillMaxStep</c>
    /// (catalog rejects any other baseline at <c>UnitPromotionCatalog.cs:149</c>).
    /// Promotion transitions raise it to 3 through the existing promotion path.
    /// </summary>
    public const int StarterSkillMaxStep = 2;

    public static IReadOnlyList<int> StarterUnitIds { get; } =
        [FirstStarterUnitId, FavoriteUnitId];

    /// <summary>
    /// Local starter compatibility projection derived from the verified 7.4.0
    /// unit and skill Master rows. This is not an original player-response
    /// fixture. Rank-up passive skills are intentionally excluded at rank 1.
    /// </summary>
    public static IReadOnlyDictionary<int, IReadOnlyList<CompatibilityUnitSkill>>
        StarterUnitSkills
    { get; } =
        new Dictionary<int, IReadOnlyList<CompatibilityUnitSkill>>
        {
            [FirstStarterUnitId] =
            [
                new(Slot: 1, SkillId: 400010101, SkillLevel: 1),
                new(Slot: 2, SkillId: 100010101, SkillLevel: 1)
            ],
            [FavoriteUnitId] =
            [
                new(Slot: 1, SkillId: 400020101, SkillLevel: 1),
                new(Slot: 2, SkillId: 100020101, SkillLevel: 1)
            ]
        };

    public static IReadOnlyDictionary<int, IReadOnlyList<int>> StarterUnitMessageIds { get; } =
        new Dictionary<int, IReadOnlyList<int>>
        {
            [FirstStarterUnitId] = [101001, 101002, 101003],
            [FavoriteUnitId] = [201001, 201002, 201003]
        };

    public const int HomeBackgroundId = 16000001;

    public const int HomeBgmId = 17000003;

    public const int StarterDeckId = 1;

    public const int StarterFirstPosition = 1;

    public const int StarterSecondPosition = 2;

    public static IReadOnlyList<PlayerUnitRecord> CreateStarterUnits(DateTimeOffset gotAt) =>
        [
            CreateStarterUnit(FirstStarterUnitId, gotAt),
            CreateStarterUnit(FavoriteUnitId, gotAt)
        ];

    public static IReadOnlyList<PlayerDeckRecord> CreateStarterDecks() =>
        [
            new(
                StarterDeckId,
                [
                    new PlayerDeckPositionRecord(StarterFirstPosition, FirstStarterUnitId),
                    new PlayerDeckPositionRecord(StarterSecondPosition, FavoriteUnitId)
                ])
        ];

    private static PlayerUnitRecord CreateStarterUnit(int unitId, DateTimeOffset gotAt)
    {
        return new PlayerUnitRecord(
            unitId,
            gotAt,
            Level: StarterLevel,
            Exp: StarterExp,
            PromotionLevel: StarterPromotionLevel,
            UnitRank: StarterUnitRank,
            SkillMaxStep: StarterSkillMaxStep,
            IsViewPromotion: false,
            SynonymMaxHp: 0,
            SynonymAttack: 0);
    }
}

public sealed record CompatibilityUnitSkill(int Slot, int SkillId, int SkillLevel);
