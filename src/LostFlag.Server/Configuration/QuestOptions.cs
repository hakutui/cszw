namespace LostFlag.Server.Configuration;

public sealed class QuestOptions
{
    public const string SectionName = "Quest";
    public const int FirstNormalStageId = 110110101;
    public const int SecondNormalStageId = 110110102;
    public const int ThirdNormalStageId = 110110103;
    public const int FourthNormalStageId = 110110104;
    public const int FifthNormalStageId = 110110105;
    public const int SixthNormalStageId = 110110106;
    public const int SeventhNormalStageId = 110110107;
    public const int EighthNormalStageId = 110110108;
    public const int NinthNormalStageId = 110110201;
    public const int TenthNormalStageId = 110110202;
    public const int EleventhNormalStageId = 110110203;
    public const int Q205NormalStageId = 110110205;
    public const int Q206NormalStageId = 110110206;
    public const int Q207NormalStageId = 110110207;
    public const int Q208NormalStageId = 110110208;
    public const int Q301NormalStageId = 110110301;
    public const int Q302NormalStageId = 110110302;
    public const int Q303NormalStageId = 110110303;
    public const int Q410NormalStageId = 110110410;
    public const int Q503NormalStageId = 110110503;
    public const int Q510NormalStageId = 110110510;
    public const int Q1303NormalStageId = 110111303;

    /// <summary>
    /// Requires an explicit opt-in before any configured normal stage is
    /// projected to the client. The default is false until its playable
    /// request/response flow has been recovered.
    /// </summary>
    public bool EnablePublishedStages { get; init; }

    /// <summary>
    /// Enables the diagnostic-only first normal-stage battle-start bridge.
    /// This remains false until the real encrypted start request has been
    /// captured and the stage is explicitly published in the same runtime.
    /// </summary>
    public bool EnableBattleStartBridge { get; init; }

    /// <summary>
    /// Enables the diagnostic-only first normal-stage battle-finish bridge.
    /// It validates a captured result against the process-local start ticket
    /// and returns a zero-change response without settling player progress.
    /// </summary>
    public bool EnableBattleFinishBridge { get; init; }

    /// <summary>
    /// Enables the isolated, zero-settlement second normal-stage practice
    /// slice. This remains false until the recovered Q102 request shape can
    /// be exercised in an explicitly non-Formal runtime.
    /// </summary>
    public bool EnableSecondNormalPractice { get; init; }

    /// <summary>
    /// Enables the ReleaseCandidate-only persistent settlement slice for the
    /// recovered second normal-stage request. This remains independently
    /// gated so the existing Q102 practice flow stays zero-write by default.
    /// </summary>
    public bool EnableSecondNormalSettlement { get; init; }

    /// <summary>
    /// Enables the first recovered persistent settlement slice. This remains
    /// disabled by default and requires both captured start and finish bridges
    /// to be enabled for the explicitly published first normal stage.
    /// </summary>
    public bool EnableBattleSettlement { get; init; }

    /// <summary>
    /// Enables the cleared-stage ordinary battle skip transaction. The gate
    /// stays independent from normal battle settlement so the client never
    /// receives skip settings while the endpoint is capture-only.
    /// </summary>
    public bool EnableBattleSkip { get; init; }

    /// <summary>
    /// Allows a completed first-stage ticket to be followed by another start
    /// in the same authenticated game session. The recovered finish request
    /// has no attempt identifier, so this remains a separate diagnostic gate.
    /// </summary>
    public bool EnableSameSessionBattleRepeat { get; init; }

    /// <summary>
    /// Enables the diagnostic-only starter skill projection required by the
    /// recovered first-stage battle HUD. The projection is a documented local
    /// compatibility rule, not an original player-response fixture.
    /// </summary>
    public bool EnableStarterSkillCompatibilityProjection { get; init; }

    /// <summary>
    /// Normal stage IDs approved after Master and client evidence has been
    /// recorded. This is a read projection gate; it does not implement battle
    /// settlement by itself.
    /// </summary>
    public List<int> PublishedStageIds { get; init; } = [];

    /// <summary>
    /// Stage IDs exposed only by an isolated encrypted-request capture run.
    /// Capture stages never create settlement state and are intentionally
    /// separate from the production publication allow-list.
    /// </summary>
    public List<int> CaptureStageIds { get; init; } = [];

    /// <summary>
    /// Enables local, diagnostic-only artifacts for authenticated encrypted
    /// Quest requests. Disabled by default because artifacts contain
    /// decrypted gameplay request bodies.
    /// </summary>
    public bool EnableDecryptedRequestCapture { get; init; }

    /// <summary>
    /// Directory for diagnostic Quest request artifacts, resolved relative to
    /// the application content root. It must remain outside the web root.
    /// </summary>
    public string DecryptedRequestCaptureDirectory { get; init; } =
        "diagnostics/quest-captures";

    public bool HasOnlySupportedStageIds() =>
        PublishedStageIds.Count == 0 ||
        (PublishedStageIds.Contains(FirstNormalStageId) &&
         PublishedStageIds.All(stageId =>
             stageId >= 110000000 && stageId <= 110999999));

    public bool HasOnlySupportedCaptureStageIds() =>
        CaptureStageIds.All(stageId =>
            stageId >= 110000000 && stageId <= 110999999);

    /// <summary>
    /// Capture stages are an isolated evidence boundary. They may create a
    /// diagnostic start ticket, but they must never share finish, settlement,
    /// or repeat behavior with the playable Q101 slice.
    /// </summary>
    public bool HasIsolatedCaptureBoundary() =>
        CaptureStageIds.Count == 0 ||
        (!EnableBattleFinishBridge &&
         !EnableBattleSettlement &&
         !EnableSameSessionBattleRepeat);

    /// <summary>
    /// Formal runtimes must not expose diagnostic Quest behavior.
    /// Keep this check independent of the publication switch so an injected
    /// allow-list cannot silently widen the production surface.
    /// </summary>
    public bool IsFormalFailClosed() =>
        PublishedStageIds.Count == 0 &&
        CaptureStageIds.Count == 0 &&
        !EnablePublishedStages &&
        !EnableBattleStartBridge &&
        !EnableBattleFinishBridge &&
        !EnableSecondNormalPractice &&
        !EnableSecondNormalSettlement &&
        !EnableBattleSettlement &&
        !EnableBattleSkip &&
        !EnableSameSessionBattleRepeat &&
        !EnableStarterSkillCompatibilityProjection &&
        !EnableDecryptedRequestCapture;

    public bool IsStagePublished(int stageId) =>
        EnablePublishedStages &&
        PublishedStageIds.Contains(FirstNormalStageId) &&
        PublishedStageIds.Contains(stageId);

    public bool IsStageCapturePublished(int stageId) =>
        EnableDecryptedRequestCapture &&
        EnableBattleStartBridge &&
        stageId >= 110000000 && stageId <= 110999999 &&
        CaptureStageIds.Contains(stageId);

    public bool IsSecondNormalPracticePublished(int stageId) =>
        EnableSecondNormalPractice &&
        stageId == SecondNormalStageId;

    public bool IsSecondNormalSettlementEnabled(int stageId) =>
        EnableSecondNormalSettlement &&
        EnableSecondNormalPractice &&
        EnableBattleSettlement &&
        EnableSameSessionBattleRepeat &&
        stageId == SecondNormalStageId;

    public IReadOnlySet<int> GetPublishedStageIds() =>
        EnablePublishedStages && PublishedStageIds.Contains(FirstNormalStageId)
            ? PublishedStageIds
                .ToHashSet()
            : new HashSet<int>();

    public IReadOnlySet<int> GetCaptureStageIds() =>
        EnableDecryptedRequestCapture && EnableBattleStartBridge
            ? CaptureStageIds
                .Where(stageId => stageId >= 110000000 && stageId <= 110999999)
                .ToHashSet()
            : new HashSet<int>();

    public IReadOnlySet<int> GetPracticeStageIds() =>
        EnableSecondNormalPractice
            ? new HashSet<int> { SecondNormalStageId }
            : new HashSet<int>();
}
