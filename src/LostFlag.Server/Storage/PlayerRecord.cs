using System.Text.Json.Serialization;

namespace LostFlag.Server.Storage;

public sealed record PlayerRecord(
    long UserId,
    string DeviceUuid,
    string AliasId,
    string UserName,
    string CryptoKey,
    string AccessToken,
    string SessionId,
    bool IsCreated,
    int TotalLoginCount,
    DateTimeOffset? LastLoginAt,
    int IntroductionCheckpoint,
    bool TutorialGachaPlayed,
    IReadOnlyList<int> CheckedFunctionIds)
{
    public int UserRank { get; init; } = 1;

    public int UserExp { get; init; }

    public string UserComment { get; init; } = string.Empty;

    public PlayerProfileSettingRecord? ProfileSetting { get; init; }

    public IReadOnlyList<PlayerUnitRecord> Units { get; init; } = [];

    public IReadOnlyList<PlayerDeckRecord> Decks { get; init; } = [];

    public IReadOnlyList<PlayerDeckRecord> ExpeditionDecks { get; init; } = [];

    public int FavoriteUnitId { get; init; }

    public bool IsFavoriteUnitPromotion { get; init; }

    public int HomeBackgroundId { get; init; }

    public int HomeBgmId { get; init; }

    public IReadOnlyList<int> HomeBackgroundEntitlementItemIds { get; init; } = [];

    public IReadOnlyList<int> HomeBgmEntitlementItemIds { get; init; } = [];

    public IReadOnlyList<int> ProfileCharacterItemEntitlementItemIds { get; init; } = [];

    /// <summary>
    /// Retained for wire compatibility. Public Alpha BGM authorization no
    /// longer requires a legacy read-through path, so stores keep this false.
    /// </summary>
    public bool AllowLegacyHomeBgmSelectionReadThrough { get; init; }

    /// <summary>
    /// Accounts created after tutorial-completion reward migration are eligible
    /// for the one-time settlement. Existing accounts deliberately remain false.
    /// </summary>
    public bool TutorialCompletionRewardEligible { get; init; } = true;

    public string? TutorialCompletionRewardRevision { get; init; }

    public DateTimeOffset? TutorialCompletionRewardGrantedAtUtc { get; init; }
}

public sealed record PlayerProfileSettingRecord(
    [property: JsonPropertyName("word_speaker")] string WordSpeaker,
    [property: JsonPropertyName("word_comment")] string WordComment,
    [property: JsonPropertyName("balloon_type")] int BalloonType,
    [property: JsonPropertyName("background_id")] int BackgroundId,
    [property: JsonPropertyName("bgm_id")] int BgmId,
    [property: JsonPropertyName("character_info")]
    IReadOnlyList<PlayerProfileCharacterRecord> Characters)
{
    // Cleared speaker/comment text is a valid customisation; only null is missing.
    public bool HasValidShape =>
        WordSpeaker is not null &&
        WordComment is not null &&
        BalloonType is >= 1 and <= 3 &&
        BackgroundId >= 0 &&
        BgmId >= 0 &&
        Characters is { Count: > 0 and <= ProfileLayerPolicy.MaximumLayers } &&
        Characters.All(IsValidCharacter) &&
        Characters.Select(character => character.LayerType).Distinct().Count() ==
            Characters.Count;

    private static bool IsValidCharacter(PlayerProfileCharacterRecord? character) =>
        character is not null &&
        character.LayerType is >= 0 and < ProfileLayerPolicy.MaximumLayers &&
        (character.ItemId == 0
            ? ProfileLayerPolicy.IsPlayableArt(character.UnitId) &&
              character.CharacterVariationId >= 0 && character.FaceId >= -1
            : ProfileCharacterItemCatalog.IsSupportedCharacter(character)) &&
        character.DisplayType is >= 0 and <= 2 &&
        character.IsDarken is >= 0 and <= 1 &&
        character.FanType is >= 0 and <= 2 &&
        character.ScalePercent > 0;

    public PlayerProfileSettingRecord Snapshot()
    {
        ArgumentNullException.ThrowIfNull(Characters);
        return this with { Characters = Array.AsReadOnly(Characters.ToArray()) };
    }
}

public sealed record PlayerProfileCharacterRecord(
    [property: JsonPropertyName("layer_type")] int LayerType,
    [property: JsonPropertyName("unit_id")] int UnitId,
    [property: JsonPropertyName("item_id")] int ItemId,
    [property: JsonPropertyName("character_variation_id")] int CharacterVariationId,
    [property: JsonPropertyName("face_id")] int FaceId,
    [property: JsonPropertyName("display_type")] int DisplayType,
    [property: JsonPropertyName("is_darken")] int IsDarken,
    [property: JsonPropertyName("fan_type")] int FanType,
    [property: JsonPropertyName("scale_percent")] int ScalePercent,
    [property: JsonPropertyName("position_x")] int PositionX,
    [property: JsonPropertyName("position_y")] int PositionY,
    [property: JsonPropertyName("angle")] int Angle);

public sealed record PlayerUnitRecord(
    int UnitId,
    DateTimeOffset GotAt,
    int Level,
    int Exp,
    int PromotionLevel,
    int UnitRank,
    int SkillMaxStep,
    bool IsViewPromotion,
    int SynonymMaxHp,
    int SynonymAttack,
    IReadOnlyList<PlayerUnitSynonymSlot>? SynonymSlots = null);

public sealed record PlayerDeckRecord(
    int DeckId,
    IReadOnlyList<PlayerDeckPositionRecord> Positions)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PlayerDeckAutoSettings? AutoSettings { get; init; }
}

public sealed record PlayerDeckAutoSettings(
    IReadOnlyList<PlayerDeckAutoEntry> Timeline, int LoopStart, int LoopEnd, int SkipSetting);

public sealed record PlayerDeckAutoEntry(int Id, int Pos, int AutoSetting);

[method: JsonConstructor]
public sealed record PlayerDeckPositionRecord(
    int Pos,
    int UnitId,
    IReadOnlyList<PlayerDeckEquipmentRecord> Equipments)
{
    public PlayerDeckPositionRecord(int pos, int unitId)
        : this(pos, unitId, Array.Empty<PlayerDeckEquipmentRecord>())
    {
    }
}

public sealed record PlayerDeckEquipmentRecord(
    int Slot,
    int AuthId);

public static class TutorialProgress
{
    // Checkpoint 21 is the local completed-tutorial boundary emitted after the
    // one-shot tutorial draw. It closes the client's tutorial gate without
    // changing the published story or economy rules.
    public const int CompatibilityPostGachaCheckpoint = 21;
}

public sealed record TutorialGachaCompletion(
    PlayerRecord? Player,
    bool IsFirstCompletion,
    bool IsAuthorized)
{
    public static TutorialGachaCompletion Unauthorized() =>
        new(null, false, false);
}

public sealed record TutorialGachaRewardCompletion(
    PlayerRecord? Player,
    bool IsFirstCompletion,
    bool IsRewardGranted,
    bool IsAuthorized)
{
    public static TutorialGachaRewardCompletion Unauthorized() =>
        new(null, false, false, false);
}
