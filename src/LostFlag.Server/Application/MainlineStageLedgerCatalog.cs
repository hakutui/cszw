using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable inspection ledger for persistent-map stage candidates. Static
/// reference closure does not publish a stage or authorize settlement.
/// </summary>
public sealed class MainlineStageLedgerCatalog
{
    public const string FileName = "mainline-stage-ledger-740-v1.json";
    public const string SchemaVersion = "lostflag-mainline-stage-ledger/v1";
    public const string RevisionId = "mainline-stage-ledger-740-v1";
    public const string CatalogState = "immutable_static_content_only";
    public const string CompleteStatus = "complete";
    public const int ExpectedCandidateStageCount = 423;
    public const int ExpectedCompleteStageCount = 423;
    public const int ExpectedBlockedStageCount = 0;

    // Master ships one deck whose trailing slots name enemy rows that enemies.csv
    // does not contain at all (1100485-1100489 are absent; 1100484 and 1100490 are
    // both present). That same deck already leaves slot 6 at enemy_id=0, so the
    // build collapses the dangling ids onto the identical empty-slot shape and the
    // stage publishes with the five enemies Master actually defines. The ids stay
    // declared in the integrity block for audit.
    public const int ExpectedDanglingStageId = 110110707;
    public const int ExpectedDanglingStageResolvedEnemyCount = 5;

    private const string RuntimeProjection = "disabled";
    private const string ScopeKind = "persistent_map_side_candidates";
    private const string StageIdPrefix = "110";
    private const int ExpectedSourceStageCount = 1251;
    private const int ExpectedSourceEnemyDeckCount = 1171;
    private const int ExpectedSourceEnemyCount = 4051;
    private const int ExpectedSourceStageMissionCount = 40;
    private const string ExpectedCatalogFileSha256 =
        "bda0256ce56584bba96df71b126002dce3de39f1d3ac82959b4b47dcd00dd4b1";
    private const string ExpectedStagesCsvSha256 =
        "814efa1c4eaef366267ce1d277ed33fa81da46e0acd03014f28ffdcf6610b338";
    private const string ExpectedEnemyDecksCsvSha256 =
        "411577dc5f1690399abc6ebc6a5dacba5220441ee437a8b87d2fe8e54f0b1be1";
    private const string ExpectedEnemiesCsvSha256 =
        "50b7cf5b30090fa21d4ab5a18c13fdf08e7cac120be77913f62defc798a54e25";
    private const string ExpectedStageMissionsCsvSha256 =
        "f4baad4ef4daf7696a73484b9eb2ee8d3a5ea2118f3087f46cd92f9d11f92060";

    private static readonly int[] ExpectedMissingEnemyIds =
        [1100486, 1100487, 1100488];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, MainlineStageLedgerStage> stagesById;
    private readonly IReadOnlyDictionary<int, MainlineStageLedgerStage> completeStagesById;

    private MainlineStageLedgerCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts!;
        Publication = document.Publication!;
        Scope = document.Scope!;
        Stages = ReadOnly(document.Stages!.Select(Snapshot).ToArray());
        stagesById = new ReadOnlyDictionary<int, MainlineStageLedgerStage>(
            Stages.ToDictionary(stage => stage.StageId));
        completeStagesById = new ReadOnlyDictionary<int, MainlineStageLedgerStage>(
            Stages
                .Where(stage => stage.Integrity.Status == CompleteStatus)
                .ToDictionary(stage => stage.StageId));
    }

    public MainlineStageLedgerSourceRevision SourceRevision { get; }

    public MainlineStageLedgerCounts Counts { get; }

    public MainlineStageLedgerPublication Publication { get; }

    public MainlineStageLedgerScope Scope { get; }

    public IReadOnlyList<MainlineStageLedgerStage> Stages { get; }

    public static MainlineStageLedgerCatalog LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName));
    }

    public static MainlineStageLedgerCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var bytes = File.ReadAllBytes(path);
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, ExpectedCatalogFileSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The mainline stage ledger file does not match the approved immutable artifact.");
        }

        var utf8 = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(bytes),
            JsonOptions) ?? throw new InvalidOperationException(
            "The mainline stage ledger is empty.");
        Validate(document);
        return new MainlineStageLedgerCatalog(document);
    }

    public bool TryGetStage(int stageId, out MainlineStageLedgerStage? stage) =>
        stagesById.TryGetValue(stageId, out stage);

    public bool TryGetCompleteStage(int stageId, out MainlineStageLedgerStage? stage) =>
        completeStagesById.TryGetValue(stageId, out stage);

    private static void Validate(CatalogDocument document)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            document.Publication is null ||
            !string.Equals(
                document.Publication.RuntimeProjection,
                RuntimeProjection,
                StringComparison.Ordinal) ||
            document.Scope is null ||
            !string.Equals(document.Scope.Kind, ScopeKind, StringComparison.Ordinal) ||
            !string.Equals(document.Scope.StageIdPrefix, StageIdPrefix, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The mainline stage ledger has an unsupported schema, scope, or publication state.");
        }

        ValidateSourceRevision(document.SourceRevision);
        ValidateCounts(document.Counts);
        var stages = document.Stages ?? throw new InvalidOperationException(
            "The mainline stage ledger has no stages.");
        if (stages.Count != ExpectedCandidateStageCount ||
            !stages.Select(stage => stage.StageId).SequenceEqual(
                stages.Select(stage => stage.StageId).Order()))
        {
            throw new InvalidOperationException(
                "The mainline stage ledger stages are incomplete or not deterministically sorted.");
        }

        var ids = new HashSet<int>();
        var completeCount = 0;
        var blockedCount = 0;
        foreach (var stage in stages)
        {
            ValidateStage(stage, ids);
            if (stage.Integrity.Status == CompleteStatus)
            {
                completeCount++;
            }
            else
            {
                blockedCount++;
            }
        }

        if (ids.Count != ExpectedCandidateStageCount ||
            completeCount != ExpectedCompleteStageCount ||
            blockedCount != ExpectedBlockedStageCount)
        {
            throw new InvalidOperationException(
                "The mainline stage ledger integrity counts do not match the approved revision.");
        }
    }

    private static void ValidateSourceRevision(MainlineStageLedgerSourceRevision? revision)
    {
        if (revision is null ||
            !string.Equals(revision.StagesMasterVersion, "57602", StringComparison.Ordinal) ||
            !string.Equals(revision.StageMissionsMasterVersion, "57602", StringComparison.Ordinal) ||
            !string.Equals(revision.EnemiesMasterVersion, "57202", StringComparison.Ordinal) ||
            !string.Equals(revision.EnemyDecksSource, "decoded-tutorial-7.4.0", StringComparison.Ordinal) ||
            !string.Equals(revision.StagesCsvSha256, ExpectedStagesCsvSha256, StringComparison.Ordinal) ||
            !string.Equals(
                revision.EnemyDecksCsvSha256,
                ExpectedEnemyDecksCsvSha256,
                StringComparison.Ordinal) ||
            !string.Equals(revision.EnemiesCsvSha256, ExpectedEnemiesCsvSha256, StringComparison.Ordinal) ||
            !string.Equals(
                revision.StageMissionsCsvSha256,
                ExpectedStageMissionsCsvSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The mainline stage ledger source revision is not approved.");
        }
    }

    private static void ValidateCounts(MainlineStageLedgerCounts? counts)
    {
        if (counts is null ||
            counts.SourceStages != ExpectedSourceStageCount ||
            counts.SourceEnemyDecks != ExpectedSourceEnemyDeckCount ||
            counts.SourceEnemies != ExpectedSourceEnemyCount ||
            counts.SourceStageMissions != ExpectedSourceStageMissionCount ||
            counts.CandidateStages != ExpectedCandidateStageCount ||
            counts.CompleteStages != ExpectedCompleteStageCount ||
            counts.BlockedStages != ExpectedBlockedStageCount ||
            counts.MissingEnemyRecords != ExpectedMissingEnemyIds.Length)
        {
            throw new InvalidOperationException(
                "The mainline stage ledger counts do not match the approved revision.");
        }
    }

    private static void ValidateStage(
        MainlineStageLedgerStage? stage,
        ISet<int> ids)
    {
        if (stage is null || stage.StageId <= 0 || !ids.Add(stage.StageId) ||
            !stage.StageId.ToString(CultureInfo.InvariantCulture).StartsWith(
                StageIdPrefix,
                StringComparison.Ordinal) ||
            stage.AreaId <= 0 || stage.Position is null || stage.Position.Count != 2 ||
            string.IsNullOrWhiteSpace(stage.Name) || stage.EnemyDeckId <= 0 ||
            stage.TimeLimit <= 0 || stage.UnlockConditions is null ||
            stage.UnlockConditions.Count != 3 || stage.Rewards is null ||
            stage.EnemyDeck is null || stage.StageMissions is null ||
            stage.StageMissions.Count != 3 || stage.StageMissionCompleteReward is null ||
            stage.WinCondition is null || stage.Integrity is null)
        {
            throw new InvalidOperationException(
                "The mainline stage ledger contains an invalid stage record.");
        }

        ValidateSequentialSlots(
            stage.UnlockConditions.Select(condition => condition.Slot),
            3,
            "unlock conditions");
        ValidateEnemyDeck(stage);
        ValidateMissions(stage);
    }

    private static void ValidateEnemyDeck(MainlineStageLedgerStage stage)
    {
        var deck = stage.EnemyDeck;
        if (deck.EnemyDeckId != stage.EnemyDeckId || deck.Slots is null || deck.Slots.Count != 9)
        {
            throw new InvalidOperationException(
                "The mainline stage ledger contains an invalid enemy deck join.");
        }

        ValidateSequentialSlots(deck.Slots.Select(slot => slot.Slot), 9, "enemy deck");
        var missingIds = new List<int>();
        foreach (var slot in deck.Slots)
        {
            if (slot.EnemyId == 0)
            {
                if (slot.Enemy is not null)
                {
                    throw new InvalidOperationException(
                        "The mainline stage ledger has an enemy in an empty slot.");
                }

                continue;
            }

            if (slot.EnemyId < 0)
            {
                throw new InvalidOperationException(
                    "The mainline stage ledger has a negative enemy id.");
            }

            if (slot.Enemy is null)
            {
                missingIds.Add(slot.EnemyId);
                continue;
            }

            if (slot.Enemy.EnemyId != slot.EnemyId || slot.Enemy.EnemyUnitId <= 0 ||
                slot.Enemy.EnemyLevel < 0 || slot.Enemy.WeaknessAttributes is null ||
                slot.Enemy.WeaknessAttributes.Count != 4 ||
                string.IsNullOrWhiteSpace(slot.Enemy.Name))
            {
                throw new InvalidOperationException(
                    "The mainline stage ledger contains an invalid enemy record.");
            }
        }

        // Every populated slot must join an enemy record the ledger carries. The
        // build collapses Master's dangling references onto empty slots, so an
        // unresolved join here means the ledger itself is inconsistent.
        if (missingIds.Count != 0)
        {
            throw new InvalidOperationException(
                "The mainline stage ledger has an enemy deck slot that does not join an enemy record.");
        }

        if (!string.Equals(stage.Integrity.Status, CompleteStatus, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The mainline stage ledger has an invalid complete-stage state.");
        }

        var declaredMissing = stage.Integrity.MissingEnemyIds ?? [];
        if (declaredMissing.Count == 0)
        {
            if (stage.StageId == ExpectedDanglingStageId)
            {
                throw new InvalidOperationException(
                    "The mainline stage ledger dropped the approved dangling-enemy declaration.");
            }

            return;
        }

        if (stage.StageId != ExpectedDanglingStageId ||
            stage.EnemyDeckId != ExpectedDanglingStageId ||
            !declaredMissing.SequenceEqual(ExpectedMissingEnemyIds) ||
            deck.Slots.Count(slot => slot.EnemyId != 0) !=
                ExpectedDanglingStageResolvedEnemyCount)
        {
            throw new InvalidOperationException(
                "The mainline stage ledger contains an unapproved dangling enemy declaration.");
        }
    }

    private static void ValidateMissions(MainlineStageLedgerStage stage)
    {
        ValidateSequentialSlots(
            stage.StageMissions.Select(mission => mission.Slot),
            3,
            "stage missions");
        foreach (var slot in stage.StageMissions)
        {
            if (slot.MissionId <= 0 || slot.Mission is null ||
                slot.Mission.MissionId != slot.MissionId ||
                string.IsNullOrWhiteSpace(slot.Mission.Description) ||
                slot.Mission.RewardType <= 0 || slot.Mission.RewardNum < 0)
            {
                throw new InvalidOperationException(
                    "The mainline stage ledger contains an invalid mission join.");
            }
        }
    }

    private static void ValidateSequentialSlots(
        IEnumerable<int> slots,
        int expectedCount,
        string description)
    {
        if (!slots.SequenceEqual(Enumerable.Range(1, expectedCount)))
        {
            throw new InvalidOperationException(
                $"The mainline stage ledger has invalid {description} slot order.");
        }
    }

    private static MainlineStageLedgerStage Snapshot(MainlineStageLedgerStage stage) =>
        stage with
        {
            Position = ReadOnly(stage.Position),
            UnlockConditions = ReadOnly(stage.UnlockConditions),
            EnemyDeck = stage.EnemyDeck with
            {
                Slots = ReadOnly(stage.EnemyDeck.Slots.Select(slot => slot with
                {
                    Enemy = slot.Enemy is null
                        ? null
                        : slot.Enemy with
                        {
                            WeaknessAttributes = ReadOnly(slot.Enemy.WeaknessAttributes)
                        }
                }).ToArray())
            },
            StageMissions = ReadOnly(stage.StageMissions),
            Integrity = stage.Integrity with
            {
                MissingEnemyIds = ReadOnly(stage.Integrity.MissingEnemyIds)
            }
        };

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string RevisionId,
        string CatalogState,
        MainlineStageLedgerPublication? Publication,
        MainlineStageLedgerScope? Scope,
        MainlineStageLedgerSourceRevision? SourceRevision,
        MainlineStageLedgerCounts? Counts,
        IReadOnlyList<MainlineStageLedgerStage>? Stages);
}

public sealed record MainlineStageLedgerPublication(string RuntimeProjection);

public sealed record MainlineStageLedgerScope(string Kind, string StageIdPrefix);

public sealed record MainlineStageLedgerSourceRevision(
    string StagesMasterVersion,
    string StageMissionsMasterVersion,
    string EnemiesMasterVersion,
    string EnemyDecksSource,
    string StagesCsvSha256,
    string EnemyDecksCsvSha256,
    string EnemiesCsvSha256,
    string StageMissionsCsvSha256);

public sealed record MainlineStageLedgerCounts(
    int SourceStages,
    int SourceEnemyDecks,
    int SourceEnemies,
    int SourceStageMissions,
    int CandidateStages,
    int CompleteStages,
    int BlockedStages,
    int MissingEnemyRecords);

public sealed record MainlineStageLedgerStage(
    int StageId,
    int AreaId,
    IReadOnlyList<int> Position,
    int StageNo,
    int StageType,
    string Name,
    string Description,
    string LandmarkImagePath,
    int FieldBackgroundId,
    int UseCost,
    int TimeLimit,
    int FieldWidth,
    int SurprisePerformanceGroupId,
    int EnemyDeckId,
    IReadOnlyList<MainlineStageUnlockCondition> UnlockConditions,
    MainlineStageRewards Rewards,
    int DropBoxGroupId,
    MainlineStageEnemyDeck EnemyDeck,
    IReadOnlyList<MainlineStageMissionSlot> StageMissions,
    MainlineStageReward StageMissionCompleteReward,
    MainlineStageWinCondition WinCondition,
    int IsSkip,
    int GroundEffect,
    string BgmPath,
    string PeriodStartTime,
    string PeriodEndTime,
    MainlineStageIntegrity Integrity);

public sealed record MainlineStageUnlockCondition(
    int Slot,
    int ConditionType,
    int ConditionId,
    int ConditionValue);

public sealed record MainlineStageRewards(
    int UserExp,
    int FirstClearUserExp,
    int UnitExp,
    int OrdinaryCoin,
    int SkillPoint);

public sealed record MainlineStageEnemyDeck(
    int EnemyDeckId,
    int ProloguePerformancePos,
    int ProloguePerformanceGroupId,
    IReadOnlyList<MainlineStageEnemySlot> Slots);

public sealed record MainlineStageEnemySlot(
    int Slot,
    int EnemyId,
    MainlineStageEnemy? Enemy);

public sealed record MainlineStageEnemy(
    int EnemyId,
    int EnemyUnitId,
    int EnemyLevel,
    int EnemySkillGroupId,
    IReadOnlyList<int> WeaknessAttributes,
    int BossId,
    string Name);

public sealed record MainlineStageMissionSlot(
    int Slot,
    int MissionId,
    MainlineStageMission? Mission);

public sealed record MainlineStageMission(
    int MissionId,
    string Description,
    int ConditionType,
    int ConditionId,
    int ConditionValue,
    int RewardType,
    int RewardId,
    int RewardNum);

public sealed record MainlineStageReward(int RewardType, int RewardId, int RewardNum);

public sealed record MainlineStageWinCondition(int ConditionType, int ConditionId);

public sealed record MainlineStageIntegrity(
    string Status,
    IReadOnlyList<int> MissingEnemyIds);
