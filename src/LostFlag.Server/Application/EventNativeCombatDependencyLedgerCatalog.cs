using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable Event 1 Master-combat candidate ledger. This verifies static
/// Master and recovered-event bindings only; it does not claim physical
/// resource, protocol, PostgreSQL, or device closure.
/// </summary>
public sealed class EventNativeCombatDependencyLedgerCatalog
{
    public const string FileName = "event-native-combat-dependency-ledger-740-v1.json";
    public const string TenStageFileName = "event-native-combat-dependency-ledger-740-v2.json";
    public const string SchemaVersion = "lostflag-event-native-combat-dependency-ledger/v1";
    public const string RevisionId = "event-native-combat-dependency-ledger-740-v1";
    public const string CatalogState = "immutable_static_content_only";
    public const int EventGroupId = 1;
    public const int RootEventId = 11;

    private const string ExpectedCatalogFileSha256 =
        "2a686fec4c52e6f8e092c687ef30a99a3116021521b50eac14eec63c7d92964b";
    private const string ExpectedTenStageCatalogFileSha256 =
        "0766812c92d90116c35578fb096aa7fddb418f50bade20977e5596b431a28aeb";
    private const string TenStageRevisionId = "event-native-combat-dependency-ledger-740-v2";
    private const string ExpectedResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string ExpectedScopeKind =
        "first_event_stage_1_to_10_native_combat_candidates";
    private const string ExpectedRecoveredEventSchemaVersion = "recovered-events-740/v1";
    private const string ExpectedRuntimeProjection = "restricted_to_existing_verified_stages";
    private const string ExpectedTenStageRuntimeProjection = "explicit_opt_in_ten_stage_candidate";

    private static readonly int[] ExpectedRuntimePublishedStageIds = CatalogInput.Read<int[]>("event-open-stages");
    private static readonly int[] ExpectedPendingStageIds = CatalogInput.Read<int[]>("event-pending-stages");
    private static readonly int[] ExpectedCandidateStageIds =
        ExpectedRuntimePublishedStageIds.Concat(ExpectedPendingStageIds).ToArray();

    private static readonly int[] ExpectedNoPendingStageIds = [];

    private static readonly IReadOnlyDictionary<string, ExpectedPackage> ExpectedPackages =
        new ReadOnlyDictionary<string, ExpectedPackage>(
            new Dictionary<string, ExpectedPackage>(StringComparer.Ordinal)
            {
                ["stages"] = new("Master/stages_57601.pack", "57601", "e406822ad652f36e337d32be473857d593e17f04bd103f3ad8f67e15cf2c5bc6a5b70fbf1b63ecc4e56aa101c23c2d118ea39c6e56887a2bc29a7c87687ed33f", 438030),
                ["enemy_decks"] = new("Master/enemy_decks_57201.pack", "57201", "d478bb5a166ec03dfe4795a4b7bc6afd6ad62a6d655dc38db829f5e336d20dc0fefd3d0de374a835fdf1b1bfac23f520d16632784565f62c6f32274ce233c1ff", 93198),
                ["enemies"] = new("Master/enemies_57201.pack", "57201", "c1ff777e2f22fc0463e769ce17c60ed9c8e9ea0a9b05aa9e0ffbb51b304c30f93c0e11aaee384fd649b5871a8b599b6a455a7e4ae1f6b82dcf580f9618d3b9c4", 293902),
                ["stage_missions"] = new("Master/stage_missions_57601.pack", "57601", "21e621245b1eefcf68779d4c8ab00189ab8d7ce9225fac5370d64aede7e1227ffc81d936bf678f5585398328ac5742c28e2c795b8c423f7afc932df7338fdab9", 2318),
                ["units"] = new("Master/units_57201.pack", "57201", "79779d2606e538cd048b729d3661217248e242bcc4f64dab46c8cf60c1dbb1640d3ff2491c644c653389bebf08dc1485dc4b47ec7d436e725159d45e0f701a3e", 656910),
                ["enemy_skills"] = new("Master/enemy_skills_57201.pack", "57201", "b5c9b9cd265cc8150bf59180398b00ecc83e702bd1208e03b541cdd3ba02b7cc7fee56f828d7355fbd3ea1b544b8a59cda7d458a2c4ebb041874a0a30f5012bb", 329998),
                ["skills"] = new("Master/skills_57701.pack", "57701", "7de189c450d3d402f986e7dd20bfb4e4477345c08eb0e0ca74637f0452a74098231b55a48717b836a9c6a257ea7380c444d8cbc3a365994c97348041b1fd7a35", 391694),
                ["skill_levels"] = new("Master/skill_levels_12100.pack", "12100", "6c6c3f299ea0d37b310983e8917a5df2077f304cc30932931057836855d9fad5948c1c94b84cfdc239792f4a125e5bd37de924fdfe66df645ef4ec57b627c31b", 23566),
                ["active_skills"] = new("Master/active_skills_57402.pack", "57402", "b1ed68072593755dfa4df759e4d2f22abf9325045f791d3f570a762a6df01080755412dc6f821cf6c49b6b5ec81ed72bf5692c12b02b11b04e155f57f0bde3b2", 21262),
                ["active_skill_images"] = new("Master/active_skill_images_57002.pack", "57002", "f4ea36a434d6d43735c0400aa9053c9c15cfafc3e3398ab64cee8ecc5b87cb0b490c074cb31dfd1699cf97f0d5aa26a765b501483c324fe859108ca9ce297b39", 33550),
                ["passive_skills"] = new("Master/passive_skills_57701.pack", "57701", "0ddb04d05d41587ecde0b5a9ff01d3e9911006e0ab6927181e6b0b7d49f073a1a6c1f7a1b9a320262d55f1e07822533a0bb0377ee8eb1cc412305a956ec44cba", 2073614),
                ["passive_skill_additions"] = new("Master/passive_skill_additions_57402.pack", "57402", "3749f7bfdb2b1b6ebff2da6e60173befe45d4ac4931f24b735d73e6eb8b756aa1f433f27af3249382e2b361dd4dcb5ee809da2547378fcb739932187bd897e06", 948238),
                ["skill_steps"] = new("Master/skill_steps_57402.pack", "57402", "70fbdd178f6ffc57ece8b0466bf6d92dab04045ad8ba46aec81431d6e42316b0748358000770f8b5d5d19e5852efe059da97efffc58bf338213ea81219f14cb6", 973070),
                ["skill_step_additions"] = new("Master/skill_step_additions_57402.pack", "57402", "80740f80476c770e65e234654b249bdce342383bedb5bd9b549effc55a9561229e85471496d51152069e16f890aff8d770e4dabc85fc92b060a405f38b7e5c62", 74766),
                ["skill_effects"] = new("Master/skill_effects_57402.pack", "57402", "a8b5d61fec5085090b1cf8f0441d256c1566386afb6d5cd1d7d0612a514e5f8365d96e561937db97913b8f991160e0ed660f6990bdaa7209d4bb16aa18672b82", 3870222),
                ["skill_conditions"] = new("Master/skill_conditions_57402.pack", "57402", "964e04c0feaaed6bc53eead339f83c618af68b1c7d6bb2f78748e8c7d61eea61646ea788d4780093da8b6702938136eac5f887eb836da181c641cee5511ce7f4", 5646),
                ["skill_areas"] = new("Master/skill_areas_48302.pack", "48302", "99c885db9824d0c157d58bf215a44c8eb6ad60bcee7d21f8f3dcd671309bb50911bcf6639dced5fd6df6c9412f0517c77a64959e5599ea62d3cf61d1f0ab2418", 4110),
                ["skill_growth_parameters"] = new("Master/skill_growth_parameters_57201.pack", "57201", "777390127d2dae8aa6f9e7c69f87cabb06452c1eff8147fa6d8a8aa8138e7f251ee4d66640850984f1f44016a593e410f04c01fc4f19b3ae516cbda36c088fce", 64526),
                ["buff_informations"] = new("Master/buff_informations_57201.pack", "57201", "35ee2289d5c47a6ddf70b6c21317687f2ffd2f36f89c8bd43dc75a217a9a2099d4e6e3259e64737a6a94bbdd1a25dd2c882762dd1e29d6a48b5c5d3cc49325ad", 8718)
            });

    private static readonly IReadOnlyDictionary<string, int> ExpectedCounts =
        new ReadOnlyDictionary<string, int>(
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["active_skill_images"] = 0,
                ["active_skills"] = 3,
                ["buff_informations"] = 0,
                ["enemies"] = 25,
                ["enemy_decks"] = 10,
                ["enemy_skill_groups"] = 8,
                ["enemy_skills"] = 18,
                ["event_catalog_master_exact_matches"] = 10,
                ["event_catalog_stages"] = 10,
                ["event_master_packages"] = 19,
                ["master_complete_candidate_stages"] = 10,
                ["missing_required_keys"] = 0,
                ["passive_skill_additions"] = 0,
                ["passive_skills"] = 15,
                ["resource_protocol_pending_stages"] = 5,
                ["runtime_published_stages"] = 5,
                ["skill_areas"] = 6,
                ["skill_attack_groups"] = 3,
                ["skill_conditions"] = 3,
                ["skill_effects"] = 17,
                ["skill_growth_groups"] = 16,
                ["skill_growth_parameters"] = 16,
                ["skill_level_groups"] = 2,
                ["skill_levels"] = 1015,
                ["skill_step_additions"] = 0,
                ["skill_steps"] = 9,
                ["skills"] = 18,
                ["stage_missions"] = 3,
                ["stages"] = 10,
                ["unit_declared_skills"] = 4,
                ["unit_declared_skills_outside_enemy_runtime_groups"] = 3,
                ["units"] = 14
            });

    private static readonly IReadOnlyDictionary<string, ExpectedLedgerArtifact> ExpectedArtifacts =
        new ReadOnlyDictionary<string, ExpectedLedgerArtifact>(
            new Dictionary<string, ExpectedLedgerArtifact>(StringComparer.Ordinal)
            {
                [FileName] = new(
                    RevisionId,
                    ExpectedCatalogFileSha256,
                    ExpectedRuntimeProjection,
                    ExpectedRuntimePublishedStageIds,
                    ExpectedPendingStageIds,
                    CreateExpectedCounts(
                        runtimePublishedStages: ExpectedRuntimePublishedStageIds.Length,
                        pendingStages: ExpectedPendingStageIds.Length)),
                [TenStageFileName] = new(
                    TenStageRevisionId,
                    ExpectedTenStageCatalogFileSha256,
                    ExpectedTenStageRuntimeProjection,
                    ExpectedCandidateStageIds,
                    ExpectedNoPendingStageIds,
                    CreateExpectedCounts(
                        runtimePublishedStages: ExpectedCandidateStageIds.Length,
                        pendingStages: ExpectedNoPendingStageIds.Length))
            });

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, EventNativeCombatMasterCompleteStage> stagesById;
    private readonly IReadOnlySet<int> runtimePublishedStageIdSet;

    private EventNativeCombatDependencyLedgerCatalog(CatalogDocument document)
    {
        CandidateStageIds = Freeze(document.Scope!.MasterCompleteCandidateStageIds!);
        RuntimePublishedStageIds = Freeze(document.Publication!.RuntimePublishedStageIds!);
        PendingStageIds = Freeze(document.Publication.ResourceProtocolPendingStageIds!);
        SourceRevision = new EventNativeCombatDependencySourceRevision(
            document.SourceRevision!.ResourceSnapshotArchiveSha256,
            Freeze(document.SourceRevision.MasterPackages!
                .Select(package => new EventNativeCombatDependencySourcePackage(
                    package.Key,
                    package.RemotePath,
                    package.PackageVersion,
                    package.PackageSha512,
                    package.FileSize))));
        Counts = new ReadOnlyDictionary<string, int>(
            new Dictionary<string, int>(document.Counts!, StringComparer.Ordinal));
        MasterCompleteStages = Freeze(document.Stages!
            .Select(stage => ToMasterCompleteStage(stage.EventCatalogBinding!)));
        stagesById = new ReadOnlyDictionary<int, EventNativeCombatMasterCompleteStage>(
            MasterCompleteStages.ToDictionary(stage => stage.StageId));
        runtimePublishedStageIdSet = RuntimePublishedStageIds.ToHashSet();
    }

    public IReadOnlyList<int> CandidateStageIds { get; }

    public IReadOnlyList<int> RuntimePublishedStageIds { get; }

    public IReadOnlyList<int> PendingStageIds { get; }

    public EventNativeCombatDependencySourceRevision SourceRevision { get; }

    public IReadOnlyDictionary<string, int> Counts { get; }

    public IReadOnlyList<EventNativeCombatMasterCompleteStage> MasterCompleteStages { get; }

    public static EventNativeCombatDependencyLedgerCatalog LoadFromContentRoot(
        string contentRoot,
        RecoveredEventCatalog eventCatalog,
        string? fileName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        var resolvedFileName = fileName ?? FileName;
        return Load(
            Path.Combine(contentRoot, "Content", resolvedFileName),
            eventCatalog,
            resolvedFileName);
    }

    public static EventNativeCombatDependencyLedgerCatalog Load(
        string path,
        RecoveredEventCatalog eventCatalog,
        string? fileName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(eventCatalog);

        var artifact = ResolveArtifact(fileName ?? Path.GetFileName(path));

        var bytes = File.ReadAllBytes(path);
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, artifact.CatalogFileSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The event native-combat dependency ledger does not match the approved artifact.");
        }

        var utf8 = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(utf8.GetString(bytes), JsonOptions)
            ?? throw new InvalidOperationException(
                "The event native-combat dependency ledger is empty.");
        Validate(document, eventCatalog, artifact);
        return new EventNativeCombatDependencyLedgerCatalog(document);
    }

    public void ValidatePublishedStages(int eventGroupId, IEnumerable<int> stageIds)
    {
        ValidateEventGroup(eventGroupId);
        ArgumentNullException.ThrowIfNull(stageIds);

        var publishedStageIds = new HashSet<int>();
        foreach (var stageId in stageIds)
        {
            if (!publishedStageIds.Add(stageId))
            {
                throw new EventNativeCombatPublicationException(
                    EventNativeCombatPublicationFailureReason.DuplicateStage);
            }

            if (PendingStageIds.Contains(stageId))
            {
                throw new EventNativeCombatPublicationException(
                    EventNativeCombatPublicationFailureReason.PendingStage);
            }

            if (!runtimePublishedStageIdSet.Contains(stageId))
            {
                throw new EventNativeCombatPublicationException(
                    EventNativeCombatPublicationFailureReason.OutsideLedgerScope);
            }
        }

        if (publishedStageIds.Count > 0 &&
            !publishedStageIds.SetEquals(runtimePublishedStageIdSet))
        {
            throw new EventNativeCombatPublicationException(
                EventNativeCombatPublicationFailureReason.IncompleteStageSet);
        }
    }

    public bool IsPublishedStageSetClosed(int eventGroupId, IEnumerable<int> stageIds)
    {
        ArgumentNullException.ThrowIfNull(stageIds);
        var publishedStageIds = stageIds.ToArray();
        return eventGroupId == EventGroupId &&
            publishedStageIds.Length == runtimePublishedStageIdSet.Count &&
            publishedStageIds.Distinct().Count() == publishedStageIds.Length &&
            publishedStageIds.All(runtimePublishedStageIdSet.Contains);
    }

    public bool TryGetMasterCompleteStage(
        int eventGroupId,
        int stageId,
        out EventNativeCombatMasterCompleteStage? stage)
    {
        if (eventGroupId != EventGroupId)
        {
            stage = null;
            return false;
        }

        return stagesById.TryGetValue(stageId, out stage);
    }

    private static void Validate(
        CatalogDocument document,
        RecoveredEventCatalog eventCatalog,
        ExpectedLedgerArtifact artifact)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, artifact.RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            document.SourceRevision is null ||
            document.SourceRevision.EventCatalog is null ||
            document.SourceRevision.MasterPackages is null ||
            document.Scope is null ||
            document.Publication is null ||
            document.Counts is null ||
            document.Stages is null)
        {
            throw new InvalidOperationException(
                "The event native-combat dependency ledger metadata is incomplete.");
        }

        ValidateSourceRevision(document.SourceRevision);
        ValidateScopeAndPublication(document.Scope, document.Publication, artifact);
        ValidateCounts(document.Counts, artifact);
        ValidateRecoveredEventBinding(document, eventCatalog);
    }

    private static void ValidateSourceRevision(SourceRevisionDocument source)
    {
        if (!string.Equals(
                source.ResourceSnapshotArchiveSha256,
                ExpectedResourceSnapshotArchiveSha256,
                StringComparison.Ordinal) ||
            source.EventCatalog is null ||
            !string.Equals(
                source.EventCatalog.SchemaVersion,
                ExpectedRecoveredEventSchemaVersion,
                StringComparison.Ordinal) ||
            source.EventCatalog.EventGroupId != EventGroupId ||
            source.EventCatalog.RootEventId != RootEventId ||
            source.EventCatalog.StageIds is null ||
            !source.EventCatalog.StageIds.SequenceEqual(ExpectedCandidateStageIds) ||
            source.MasterPackages is null ||
            source.MasterPackages.Count != ExpectedPackages.Count ||
            source.MasterPackages.Any(package =>
                !ExpectedPackages.TryGetValue(package.Key, out var expected) ||
                !string.Equals(package.RemotePath, expected.RemotePath, StringComparison.Ordinal) ||
                !string.Equals(package.PackageVersion, expected.PackageVersion, StringComparison.Ordinal) ||
                !string.Equals(package.PackageSha512, expected.PackageSha512, StringComparison.Ordinal) ||
                package.FileSize != expected.FileSize) ||
            !source.MasterPackages.Select(package => package.Key)
                .ToHashSet(StringComparer.Ordinal)
                .SetEquals(ExpectedPackages.Keys))
        {
            throw new InvalidOperationException(
                "The event native-combat source revision is not the approved 7.4.0 snapshot.");
        }
    }

    private static void ValidateScopeAndPublication(
        ScopeDocument scope,
        PublicationDocument publication,
        ExpectedLedgerArtifact artifact)
    {
        if (!string.Equals(scope.Kind, ExpectedScopeKind, StringComparison.Ordinal) ||
            scope.EventGroupId != EventGroupId ||
            scope.RootEventId != RootEventId ||
            scope.MasterCompleteCandidateStageIds is null ||
            !scope.MasterCompleteCandidateStageIds.SequenceEqual(ExpectedCandidateStageIds) ||
            !string.Equals(
                publication.RuntimeProjection,
                artifact.RuntimeProjection,
                StringComparison.Ordinal) ||
            publication.RuntimePublishedStageIds is null ||
            !publication.RuntimePublishedStageIds.SequenceEqual(artifact.RuntimePublishedStageIds) ||
            publication.ResourceProtocolPendingStageIds is null ||
            !publication.ResourceProtocolPendingStageIds.SequenceEqual(artifact.PendingStageIds) ||
            publication.RuntimePublishedStageIds.Intersect(
                    publication.ResourceProtocolPendingStageIds)
                .Any() ||
            !publication.RuntimePublishedStageIds
                .Concat(publication.ResourceProtocolPendingStageIds)
                .Order()
                .SequenceEqual(ExpectedCandidateStageIds))
        {
            throw new InvalidOperationException(
                "The event native-combat candidate/publication partition is invalid.");
        }
    }

    private static void ValidateCounts(
        IReadOnlyDictionary<string, int> counts,
        ExpectedLedgerArtifact artifact)
    {
        if (counts.Count != artifact.Counts.Count ||
            counts.Any(pair => !artifact.Counts.TryGetValue(pair.Key, out var expected) ||
                pair.Value != expected))
        {
            throw new InvalidOperationException(
                "The event native-combat dependency counts are invalid.");
        }
    }

    private static void ValidateRecoveredEventBinding(
        CatalogDocument document,
        RecoveredEventCatalog eventCatalog)
    {
        if (!eventCatalog.TryGetGroup(EventGroupId, out var group) ||
            group is null ||
            group.RootEvent.EventId != RootEventId ||
            document.Stages!.Count != ExpectedCandidateStageIds.Length ||
            !document.Stages.Select(stage => stage.StageId)
                .SequenceEqual(ExpectedCandidateStageIds))
        {
            throw new InvalidOperationException(
                "The event native-combat ledger does not match recovered Event 1 identity.");
        }

        var candidateStages = group.Stages
            .Where(stage => ExpectedCandidateStageIds.Contains(stage.StageId))
            .ToArray();
        if (!candidateStages.Select(stage => stage.StageId)
                .SequenceEqual(ExpectedCandidateStageIds))
        {
            throw new InvalidOperationException(
                "The event native-combat ledger does not match recovered Event 1 identity.");
        }

        var candidateStagesById = candidateStages.ToDictionary(stage => stage.StageId);
        foreach (var stage in document.Stages)
        {
            if (!candidateStagesById.TryGetValue(stage.StageId, out var recoveredStage) ||
                recoveredStage is null ||
                !MatchesRecoveredStage(stage, recoveredStage))
            {
                throw new InvalidOperationException(
                    $"Event native-combat stage {stage.StageId} does not match the recovered event catalog.");
            }
        }
    }

    private static bool MatchesRecoveredStage(
        StageDocument stage,
        RecoveredEventStage recoveredStage)
    {
        var binding = stage.EventCatalogBinding;
        return binding is not null &&
            stage.StageId == binding.StageId &&
            stage.EnemyDeckId == binding.EnemyDeckId &&
            binding.EventStageId == recoveredStage.EventStageId &&
            binding.StageId == recoveredStage.StageId &&
            binding.StageNo == recoveredStage.StageNo &&
            binding.StageType == recoveredStage.StageType &&
            binding.Cost == recoveredStage.Cost &&
            binding.EnemyDeckId == recoveredStage.EnemyDeck.EnemyDeckId &&
            MatchesUnlockConditions(
                binding.RawUnlockConditionTuples,
                recoveredStage.RawUnlockConditionTuples) &&
            MatchesEnemySlots(binding.EnemySlots, recoveredStage.EnemyDeck.Slots);
    }

    private static bool MatchesUnlockConditions(
        IReadOnlyList<UnlockConditionDocument>? actual,
        IReadOnlyList<RecoveredUnlockCondition> expected) =>
        actual is { Count: 3 } &&
        actual.Select(condition => new RecoveredUnlockCondition(
                condition.Type,
                condition.Id,
                condition.Value))
            .SequenceEqual(expected);

    private static bool MatchesEnemySlots(
        IReadOnlyList<EnemySlotDocument>? actual,
        IReadOnlyList<RecoveredEnemySlot> expected) =>
        actual is { Count: 9 } &&
        actual.Select(slot => new RecoveredEnemySlot(slot.Slot, slot.EnemyId))
            .SequenceEqual(expected);

    private static EventNativeCombatMasterCompleteStage ToMasterCompleteStage(
        EventCatalogBindingDocument binding) =>
        new(
            binding.EventStageId,
            binding.StageId,
            binding.StageNo,
            binding.StageType,
            binding.Cost,
            Freeze(binding.RawUnlockConditionTuples!
                .Select(condition => new RecoveredUnlockCondition(
                    condition.Type,
                    condition.Id,
                    condition.Value))),
            new RecoveredEnemyDeck(
                binding.EnemyDeckId,
                Freeze(binding.EnemySlots!
                    .Select(slot => new RecoveredEnemySlot(slot.Slot, slot.EnemyId)))));

    private static void ValidateEventGroup(int eventGroupId)
    {
        if (eventGroupId != EventGroupId)
        {
            throw new EventNativeCombatPublicationException(
                EventNativeCombatPublicationFailureReason.OutsideLedgerScope);
        }
    }

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) =>
        Array.AsReadOnly(values.ToArray());

    private static ExpectedLedgerArtifact ResolveArtifact(string fileName)
    {
        if (!ExpectedArtifacts.TryGetValue(fileName, out var artifact))
        {
            throw new InvalidOperationException(
                "The event native-combat dependency ledger file name is not an approved artifact.");
        }

        return artifact;
    }

    private static IReadOnlyDictionary<string, int> CreateExpectedCounts(
        int runtimePublishedStages,
        int pendingStages)
    {
        var counts = new Dictionary<string, int>(ExpectedCounts, StringComparer.Ordinal)
        {
            ["runtime_published_stages"] = runtimePublishedStages,
            ["resource_protocol_pending_stages"] = pendingStages
        };
        return new ReadOnlyDictionary<string, int>(counts);
    }

    private sealed record ExpectedPackage(
        string RemotePath,
        string PackageVersion,
        string PackageSha512,
        long FileSize);

    private sealed record ExpectedLedgerArtifact(
        string RevisionId,
        string CatalogFileSha256,
        string RuntimeProjection,
        IReadOnlyList<int> RuntimePublishedStageIds,
        IReadOnlyList<int> PendingStageIds,
        IReadOnlyDictionary<string, int> Counts);

    private sealed class CatalogDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;

        public string RevisionId { get; init; } = string.Empty;

        public string CatalogState { get; init; } = string.Empty;

        public SourceRevisionDocument? SourceRevision { get; init; }

        public ScopeDocument? Scope { get; init; }

        public PublicationDocument? Publication { get; init; }

        public Dictionary<string, int>? Counts { get; init; }

        public List<StageDocument>? Stages { get; init; }
    }

    private sealed class SourceRevisionDocument
    {
        public string ResourceSnapshotArchiveSha256 { get; init; } = string.Empty;

        public EventCatalogSourceDocument? EventCatalog { get; init; }

        public List<SourcePackageDocument>? MasterPackages { get; init; }
    }

    private sealed class EventCatalogSourceDocument
    {
        public int EventGroupId { get; init; }

        public int RootEventId { get; init; }

        public string SchemaVersion { get; init; } = string.Empty;

        public List<int>? StageIds { get; init; }
    }

    private sealed class SourcePackageDocument
    {
        public string Key { get; init; } = string.Empty;

        public string RemotePath { get; init; } = string.Empty;

        public string PackageVersion { get; init; } = string.Empty;

        public string PackageSha512 { get; init; } = string.Empty;

        public long FileSize { get; init; }
    }

    private sealed class ScopeDocument
    {
        public int EventGroupId { get; init; }

        public string Kind { get; init; } = string.Empty;

        public List<int>? MasterCompleteCandidateStageIds { get; init; }

        public int RootEventId { get; init; }
    }

    private sealed class PublicationDocument
    {
        public string RuntimeProjection { get; init; } = string.Empty;

        public List<int>? RuntimePublishedStageIds { get; init; }

        public List<int>? ResourceProtocolPendingStageIds { get; init; }
    }

    private sealed class StageDocument
    {
        public int StageId { get; init; }

        public int EnemyDeckId { get; init; }

        public EventCatalogBindingDocument? EventCatalogBinding { get; init; }
    }

    private sealed class EventCatalogBindingDocument
    {
        public int EventStageId { get; init; }

        public int StageId { get; init; }

        public int StageNo { get; init; }

        public int StageType { get; init; }

        public int Cost { get; init; }

        public int EnemyDeckId { get; init; }

        public List<UnlockConditionDocument>? RawUnlockConditionTuples { get; init; }

        public List<EnemySlotDocument>? EnemySlots { get; init; }
    }

    private sealed class UnlockConditionDocument
    {
        public int Type { get; init; }

        public int Id { get; init; }

        public int Value { get; init; }
    }

    private sealed class EnemySlotDocument
    {
        public int Slot { get; init; }

        public int EnemyId { get; init; }
    }
}

public sealed record EventNativeCombatDependencySourceRevision(
    string ResourceSnapshotArchiveSha256,
    IReadOnlyList<EventNativeCombatDependencySourcePackage> MasterPackages);

public sealed record EventNativeCombatDependencySourcePackage(
    string Key,
    string RemotePath,
    string PackageVersion,
    string PackageSha512,
    long FileSize);

public sealed record EventNativeCombatMasterCompleteStage(
    int EventStageId,
    int StageId,
    int StageNo,
    int StageType,
    int Cost,
    IReadOnlyList<RecoveredUnlockCondition> RawUnlockConditionTuples,
    RecoveredEnemyDeck EnemyDeck);

public enum EventNativeCombatPublicationFailureReason
{
    PendingStage,
    OutsideLedgerScope,
    DuplicateStage,
    IncompleteStageSet
}

public sealed class EventNativeCombatPublicationException(
    EventNativeCombatPublicationFailureReason reason) : InvalidOperationException(
    $"Event native-combat publication validation failed: {reason}.")
{
    public EventNativeCombatPublicationFailureReason Reason { get; } = reason;
}
