using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable physical and story-presentation evidence for Event 1 stages
/// 5001106-5001110. Loading this catalog proves only the recorded evidence;
/// it deliberately keeps every stage outside the runtime publication set.
/// </summary>
public sealed class Event1StageSixToTenEvidenceCatalog
{
    private readonly IReadOnlyList<PhysicalPackageEvidence> physicalPackages;
    private readonly SilentDirectionOverlayManifestEvidence silentDirectionOverlays;

    public const string PhysicalFileName =
        "event-native-combat-physical-resource-closure-740-v1.json";
    public const string StoryFileName =
        "event-story-direction-voice-evidence-740-v4.json";
    public const string DispatcherFileName =
        "story-command-dispatcher-evidence-740-v1.json";
    public const string PhysicalRevision =
        "event-native-combat-physical-resource-closure-740-v1";
    public const string StoryRevision =
        "event-story-direction-voice-evidence-740-v4";
    public const string DispatcherRevision =
        "story-command-dispatcher-evidence-740-v1";

    private const string PhysicalSchema =
        "lostflag-event-native-combat-physical-resource-closure/v1";
    private const string StorySchema =
        "lostflag-event-story-direction-voice-evidence/v4";
    private const string DispatcherSchema =
        "lostflag-story-command-dispatcher-evidence/v1";
    private const string PhysicalState = "verified_physical_battle_packages_only";
    private const string StoryState =
        "verified_silent_direction_overlays_with_verified_dispatcher";
    private const string SilentDirectionOverlayRevision =
        "event1-story-silent-direction-overlays-740-v1";
    private const string PhysicalSha256 =
        "a2c7877395c0fd8a2a01b9bef5e34f33fde845734b3db4831e8b5f6c720262b9";
    private const string StorySha256 =
        "200521fa0ff9863c98d9be1eb0a2d943c1173116782af97c0aa65cfa62aea7ea";
    private const string PriorStorySha256 =
        "794724c538b2481dc9a0e926186ad13ae0335157bed5c646d650bafd17808ea9";
    private const string PriorStoryRevision =
        "event-story-direction-voice-evidence-740-v3";
    private const string DispatcherSha256 =
        "8132ce58cb3a0eb412e140d927305a5cd69d3d87297544aaf10f64a55cf73ff3";
    private const string MasterLedgerSha256 =
        "2a686fec4c52e6f8e092c687ef30a99a3116021521b50eac14eec63c7d92964b";
    private const string ResourceSnapshotSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string StoryArchiveSha256 =
        "257bed3afb56395a5e4a2bc8672e93e2ec6a3d96d0008e476f6144539bf47983";
    private const string StoryArchiveSchema = "recovered-event-story-archive-740/v1";
    private const string SilentVoiceAvailability = "absent_from_source_snapshot";
    private const string SilentVoiceFallback = "silent_playback_authorized";
    private const string SilentVoiceFutureReplacement =
        "separate_versioned_voice_release";
    private const string SilentVoicePolicySource = "product_rule_silent_voice_v1";
    private static readonly int[] ExpectedPendingStageIds = CatalogInput.Read<int[]>("event-pending-stages");
    private static readonly int[] ExpectedRuntimeStageIds = CatalogInput.Read<int[]>("event-open-stages");
    private static readonly int[] ExpectedEpisodeIds = CatalogInput.Read<int[]>("event-episodes");
    private static readonly int[] ExpectedDirectPackageCounts = CatalogInput.Read<int[]>("event-package-counts");
    private static readonly int[] ExpectedPrologueGroupIds = CatalogInput.Read<int[]>("event-prologues");
    private static readonly string[] ExpectedPresentationBlockers =
    [
        "activeskill_0001",
        "battle_058_002",
        "battle_058_004",
        "battle_058_005",
        "battle_058_008"
    ];

    private Event1StageSixToTenEvidenceCatalog(
        IEnumerable<PhysicalPackageEvidence> physicalPackages,
        SilentDirectionOverlayManifestEvidence silentDirectionOverlays)
    {
        this.physicalPackages = Freeze(physicalPackages);
        this.silentDirectionOverlays = silentDirectionOverlays;
        PendingStageIds = Freeze(ExpectedPendingStageIds);
        BlockedStoryEpisodeIds = Freeze(Array.Empty<int>());
        SilentFallbackStoryEpisodeIds = Freeze(
            silentDirectionOverlays.Overlays.Select(overlay => overlay.EpisodeId));
    }

    public IReadOnlyList<int> PendingStageIds { get; }

    public IReadOnlyList<int> BlockedStoryEpisodeIds { get; }

    public IReadOnlyList<int> SilentFallbackStoryEpisodeIds { get; }

    public bool MissingVoiceBlocksPublication => false;

    public bool DirectionDispatcherSemanticsVerified => true;

    public bool DirectionVoiceParameterValuesVerified => true;

    public int PhysicalPackageCount => 48;

    public long PhysicalPackageBytes => 45_102_640;

    public bool PublicationAuthorized => false;

    public static Event1StageSixToTenEvidenceCatalog LoadFromContentRoot(
        string contentRoot,
        EventNativeCombatDependencyLedgerCatalog masterLedger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(
            Path.Combine(contentRoot, "Content", PhysicalFileName),
            Path.Combine(contentRoot, "Content", StoryFileName),
            Path.Combine(contentRoot, "Content", DispatcherFileName),
            masterLedger);
    }

    public static Event1StageSixToTenEvidenceCatalog Load(
        string physicalPath,
        string storyPath,
        string dispatcherPath,
        EventNativeCombatDependencyLedgerCatalog masterLedger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(physicalPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(storyPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(dispatcherPath);
        ArgumentNullException.ThrowIfNull(masterLedger);

        ValidateMasterLedger(masterLedger);
        var physical = ReadApprovedArtifact(physicalPath, PhysicalSha256, "physical");
        var story = ReadApprovedArtifact(storyPath, StorySha256, "story");
        var dispatcher = ReadApprovedArtifact(
            dispatcherPath,
            DispatcherSha256,
            "story command dispatcher");
        var physicalPackages = ValidatePhysical(physical, masterLedger);
        var silentDirectionOverlays = ValidateStory(story, dispatcher, masterLedger);
        return new Event1StageSixToTenEvidenceCatalog(
            physicalPackages,
            silentDirectionOverlays);
    }

    public void ValidateNativeCombatResourceCatalog(ResourceCatalog resources) =>
        ValidateResourceCatalog(resources, ResourceSnapshotSha256, physicalPackages);

    public void ValidateOptionalSilentDirectionOverlayResources(ResourceCatalog resources) =>
        ValidateSilentDirectionOverlayResources(resources, silentDirectionOverlays);

    internal static void ValidateSilentDirectionOverlayResources(
        ResourceCatalog resources,
        SilentDirectionOverlayManifestEvidence expectedManifest)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentNullException.ThrowIfNull(expectedManifest);

        resources.Initialize();
        if (!resources.OverrideSnapshotLoaded ||
            resources.OverridePackageCount != expectedManifest.CombinedOverridePackageCount)
        {
            throw new InvalidOperationException(
                "The Event 1 silent direction overlays are not loaded from the approved override manifest.");
        }

        var availableOverrides = resources.GetAvailableOverridePackages();
        foreach (var expected in expectedManifest.Overlays)
        {
            var matches = availableOverrides
                .Where(package => string.Equals(
                    package.FileName,
                    expected.FileName,
                    StringComparison.Ordinal))
                .ToArray();
            if (matches.Length != 1 ||
                !resources.OverridePackageNames.Contains(expected.FileName))
            {
                throw new InvalidOperationException(
                    $"The Event 1 silent direction overlay '{expected.FileName}' is missing from the override manifest.");
            }

            var package = matches[0];
            if (!string.Equals(package.PackageVersion, expected.PackageVersion, StringComparison.Ordinal) ||
                !string.Equals(package.FilePath, expected.FilePath, StringComparison.Ordinal) ||
                !string.Equals(package.FileHash, expected.FileHashSha512, StringComparison.Ordinal) ||
                package.FileSize != expected.FileSize ||
                !string.Equals(package.PackageType, expected.PackageType, StringComparison.Ordinal) ||
                !string.Equals(package.PackageId, expected.PackageId, StringComparison.Ordinal) ||
                !string.Equals(package.RemotePath, expected.RemotePath, StringComparison.Ordinal) ||
                !string.Equals(package.StoragePath, expected.StoragePath, StringComparison.Ordinal) ||
                !resources.TryGetStaticFile(package.RemotePath, out var resource))
            {
                throw new InvalidOperationException(
                    $"The Event 1 silent direction overlay metadata for '{expected.FileName}' has drifted.");
            }

            using var stream = File.OpenRead(resource.AbsolutePath);
            var actualHash = Convert.ToHexString(SHA512.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(actualHash, expected.FileHashSha512, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The Event 1 silent direction overlay '{expected.FileName}' does not match the approved bytes.");
            }
        }
    }

    internal static void ValidateResourceCatalog(
        ResourceCatalog resources,
        string expectedArchiveSha256,
        IReadOnlyList<PhysicalPackageEvidence> expectedPackages)
    {
        ArgumentNullException.ThrowIfNull(resources);
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedArchiveSha256);
        ArgumentNullException.ThrowIfNull(expectedPackages);
        if (expectedPackages.Count != 48)
        {
            throw new InvalidOperationException(
                "The Event 1 physical package validator requires the approved 48-package scope.");
        }

        resources.Initialize();
        if (!resources.SnapshotLoaded ||
            !string.Equals(
                resources.ArchiveSha256,
                expectedArchiveSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The resource catalog does not use the approved Event 1 evidence archive.");
        }

        var available = resources.GetAvailablePackages();
        foreach (var expected in expectedPackages)
        {
            var matches = available
                .Where(package => string.Equals(
                    package.FileName,
                    expected.FileName,
                    StringComparison.Ordinal))
                .ToArray();
            if (matches.Length != 1)
            {
                throw new InvalidOperationException(
                    $"The resource catalog does not expose exactly one approved Event 1 package '{expected.FileName}'.");
            }

            var package = matches[0];
            var source = new NativeCombatDependencySourcePackage(
                expected.FileName,
                expected.RemotePath,
                expected.PackageVersion,
                expected.FileHashSha512,
                expected.FileSize);
            var usesOriginalPackage =
                string.Equals(
                    package.PackageVersion,
                    expected.PackageVersion,
                    StringComparison.Ordinal) &&
                string.Equals(
                    package.FileHash,
                    expected.FileHashSha512,
                    StringComparison.Ordinal) &&
                package.FileSize == expected.FileSize &&
                string.Equals(
                    package.RemotePath,
                    expected.RemotePath,
                    StringComparison.Ordinal);
            if (!NativeCombatDependencyLedgerCatalog.TryGetApprovedPackageHash(
                    source,
                    package,
                    out var approvedHash) ||
                (usesOriginalPackage &&
                 !string.Equals(
                     package.StoragePath,
                     expected.StoragePath,
                     StringComparison.Ordinal)) ||
                (!usesOriginalPackage &&
                 (!resources.OverrideSnapshotLoaded ||
                  !resources.OverridePackageNames.Contains(expected.FileName))) ||
                !resources.TryGetStaticFile(package.RemotePath, out var resource))
            {
                throw new InvalidOperationException(
                    $"The resource catalog metadata for Event 1 package '{expected.FileName}' has drifted.");
            }

            using var stream = File.OpenRead(resource.AbsolutePath);
            var actualHash = Convert.ToHexString(SHA512.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(actualHash, approvedHash, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The Event 1 package '{expected.FileName}' does not match the approved bytes.");
            }
        }
    }

    private static JsonObject ReadApprovedArtifact(
        string path,
        string expectedSha256,
        string label)
    {
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(hash, expectedSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The Event 1 {label} evidence does not match the approved artifact.");
        }

        var utf8 = new UTF8Encoding(false, true);
        return JsonNode.Parse(utf8.GetString(bytes))?.AsObject()
            ?? throw new InvalidOperationException($"The Event 1 {label} evidence is empty.");
    }

    private static void ValidateMasterLedger(
        EventNativeCombatDependencyLedgerCatalog masterLedger)
    {
        if (!masterLedger.PendingStageIds.SequenceEqual(ExpectedPendingStageIds) ||
            !masterLedger.RuntimePublishedStageIds.SequenceEqual(ExpectedRuntimeStageIds) ||
            masterLedger.PendingStageIds.Intersect(masterLedger.RuntimePublishedStageIds).Any())
        {
            throw new InvalidOperationException(
                "The Event 1 evidence is not bound to the approved pending-stage partition.");
        }
    }

    private static IReadOnlyList<PhysicalPackageEvidence> ValidatePhysical(
        JsonObject root,
        EventNativeCombatDependencyLedgerCatalog masterLedger)
    {
        if (ReadString(root, "schema_version") != PhysicalSchema ||
            ReadString(root, "revision_id") != PhysicalRevision ||
            ReadString(root, "closure_state") != PhysicalState)
        {
            throw new InvalidOperationException("The Event 1 physical evidence identity is invalid.");
        }

        ValidateSource(ReadObject(root, "source_revision"), includeStory: false);
        ValidateScope(ReadObject(root, "scope"), includeEpisodes: false);
        var publication = ReadObject(root, "publication");
        if (ReadBoolean(publication, "authorized") ||
            !ReadIntArray(publication, "runtime_published_stage_ids")
                .SequenceEqual(ExpectedRuntimeStageIds))
        {
            throw new InvalidOperationException(
                "The Event 1 physical evidence must not authorize publication.");
        }

        var counts = ReadObject(root, "counts");
        if (ReadInt(counts, "stage_count") != 5 ||
            ReadInt(counts, "shared_package_count") != 18 ||
            ReadInt(counts, "direct_package_count") != 30 ||
            ReadInt(counts, "unique_package_count") != 48 ||
            ReadLong(counts, "total_file_size") != 45_102_640 ||
            ReadInt(counts, "unresolved_presentation_reference_count") != 5)
        {
            throw new InvalidOperationException("The Event 1 physical evidence counts are invalid.");
        }

        var shared = ReadArray(root, "shared_packages");
        var direct = ReadArray(root, "direct_packages");
        ValidatePackages(shared, 18);
        ValidatePackages(direct, 30);
        var packages = shared.Concat(direct).Select(node => node!.AsObject()).ToArray();
        if (packages.Select(package => ReadString(package, "remote_path"))
                .Distinct(StringComparer.Ordinal).Count() != 48 ||
            packages.Sum(package => ReadLong(package, "file_size")) != 45_102_640)
        {
            throw new InvalidOperationException("The Event 1 physical package closure has drifted.");
        }

        var directNames = direct.Select(node => ReadString(node!.AsObject(), "file_name"))
            .ToHashSet(StringComparer.Ordinal);
        ValidatePhysicalStages(ReadArray(root, "stages"), directNames, masterLedger);
        if (!ReadStringArray(root, "unresolved_presentation_references")
                .SequenceEqual(ExpectedPresentationBlockers))
        {
            throw new InvalidOperationException(
                "The Event 1 unresolved presentation references have drifted.");
        }

        return Freeze(packages.Select(package => new PhysicalPackageEvidence(
            ReadString(package, "file_name"),
            ReadString(package, "package_version"),
            ReadString(package, "file_hash_sha512"),
            ReadLong(package, "file_size"),
            ReadString(package, "remote_path"),
            ReadString(package, "storage_path"))));
    }

    private static void ValidatePhysicalStages(
        JsonArray stages,
        IReadOnlySet<string> directPackageNames,
        EventNativeCombatDependencyLedgerCatalog masterLedger)
    {
        if (stages.Count != ExpectedPendingStageIds.Length)
        {
            throw new InvalidOperationException("The Event 1 physical stage scope is invalid.");
        }

        for (var index = 0; index < ExpectedPendingStageIds.Length; index++)
        {
            var stage = stages[index]?.AsObject()
                ?? throw new InvalidOperationException("The Event 1 physical stage is missing.");
            var stageId = ExpectedPendingStageIds[index];
            var masterStage = masterLedger.MasterCompleteStages.Single(row => row.StageId == stageId);
            var packageNames = ReadStringArray(stage, "direct_package_names");
            if (ReadInt(stage, "stage_id") != stageId ||
                ReadInt(stage, "enemy_deck_id") != masterStage.EnemyDeck.EnemyDeckId ||
                ReadInt(stage, "shared_package_count") != 18 ||
                ReadInt(stage, "prologue_performance_group_id") !=
                    ExpectedPrologueGroupIds[index] ||
                packageNames.Count != ExpectedDirectPackageCounts[index] ||
                packageNames.Distinct(StringComparer.Ordinal).Count() != packageNames.Count ||
                packageNames.Any(package => !directPackageNames.Contains(package)))
            {
                throw new InvalidOperationException(
                    $"The Event 1 physical evidence for stage {stageId} is invalid.");
            }

            var conditions = masterStage.RawUnlockConditionTuples;
            if (conditions.Count < 2 ||
                ReadInt(stage, "prerequisite_stage_id") != conditions[0].Id ||
                ReadInt(stage, "prerequisite_story_episode_id") != conditions[1].Id ||
                !ReadEnemySlots(stage).SequenceEqual(masterStage.EnemyDeck.Slots))
            {
                throw new InvalidOperationException(
                    $"The Event 1 physical evidence for stage {stageId} does not match Master.");
            }
        }
    }

    private static SilentDirectionOverlayManifestEvidence ValidateStory(
        JsonObject root,
        JsonObject dispatcher,
        EventNativeCombatDependencyLedgerCatalog masterLedger)
    {
        if (ReadString(root, "schema_version") != StorySchema ||
            ReadString(root, "revision_id") != StoryRevision ||
            ReadString(root, "evidence_state") != StoryState)
        {
            throw new InvalidOperationException("The Event 1 story evidence identity is invalid.");
        }

        var sourceRevision = ReadObject(root, "source_revision");
        ValidateSource(sourceRevision, includeStory: true);
        if (ReadString(sourceRevision, "prior_story_evidence_revision_id") !=
                PriorStoryRevision ||
            ReadString(sourceRevision, "prior_story_evidence_artifact_sha256") !=
                PriorStorySha256)
        {
            throw new InvalidOperationException(
                "The Event 1 prior story evidence reference is invalid.");
        }
        ValidateScope(ReadObject(root, "scope"), includeEpisodes: true);
        var publication = ReadObject(root, "publication");
        if (ReadBoolean(publication, "authorized") ||
            !ReadIntArray(publication, "runtime_published_stage_ids")
                .SequenceEqual(ExpectedRuntimeStageIds))
        {
            throw new InvalidOperationException(
                "The Event 1 story evidence must not authorize pending-stage publication.");
        }

        var counts = ReadObject(root, "counts");
        if (ReadInt(counts, "episode_count") != 5 ||
            ReadInt(counts, "blocked_episode_count") != 0 ||
            ReadInt(counts, "direction_resource_count") != 5 ||
            ReadInt(counts, "message_resource_count") != 5 ||
            ReadInt(counts, "episode_panel_count") != 5 ||
            ReadInt(counts, "missing_story_voice_package_count") != 5 ||
            ReadInt(counts, "silent_fallback_episode_count") != 5 ||
            ReadInt(counts, "verified_direction_overlay_count") != 5)
        {
            throw new InvalidOperationException("The Event 1 story evidence counts are invalid.");
        }

        ValidateDispatcherReference(ReadObject(root, "client_dispatcher_evidence"));
        ValidateClientDispatcherEvidence(dispatcher);

        var chapter = ReadObject(root, "chapter");
        if (ReadInt(chapter, "id") != 300100)
        {
            throw new InvalidOperationException("The Event 1 story chapter identity is invalid.");
        }
        ValidatePackage(ReadObject(chapter, "panel_resource"), "Panel_Chapter_300100", "47200");
        ValidatePackage(
            ReadObject(root, "non_substitute_chapter_voice_resource"),
            "Sound_StoryVoice_30010001",
            expectedVersion: null);

        var stories = ReadArray(root, "stories");
        if (stories.Count != ExpectedPendingStageIds.Length)
        {
            throw new InvalidOperationException("The Event 1 story scope is invalid.");
        }
        var overlays = new List<SilentDirectionOverlayPackageEvidence>(stories.Count);
        var directionRowCount = 0;
        var displayMessageCommandCount = 0;
        var sourceNonEmptyVoiceParameterCount = 0;
        var clearedVoiceParameterCount = 0;
        var remainingNonEmptyVoiceParameterCount = 0;
        for (var index = 0; index < stories.Count; index++)
        {
            var story = stories[index]!.AsObject();
            var stageId = ExpectedPendingStageIds[index];
            var episodeId = ExpectedEpisodeIds[index];
            var masterStage = masterLedger.MasterCompleteStages.Single(row => row.StageId == stageId);
            if (ReadInt(story, "stage_id") != stageId ||
                ReadString(story, "state") != "verified_silent_playback_overlay" ||
                ReadStringArray(story, "blockers").Count != 0 ||
                ReadString(story, "expected_voice_package_name") !=
                    $"Sound_StoryVoice_{episodeId}" ||
                masterStage.RawUnlockConditionTuples.Count < 2 ||
                masterStage.RawUnlockConditionTuples[1].Id != episodeId)
            {
                throw new InvalidOperationException(
                    $"The Event 1 story blocker for stage {stageId} is invalid.");
            }

            var voicePolicy = ReadObject(story, "voice_policy");
            if (ReadString(voicePolicy, "availability") != SilentVoiceAvailability ||
                ReadString(voicePolicy, "fallback") != SilentVoiceFallback ||
                ReadString(voicePolicy, "future_replacement") !=
                    SilentVoiceFutureReplacement ||
                ReadString(voicePolicy, "source") != SilentVoicePolicySource)
            {
                throw new InvalidOperationException(
                    $"The Event 1 silent voice policy for episode {episodeId} is invalid.");
            }

            var episode = ReadObject(story, "episode");
            if (ReadInt(episode, "id") != episodeId ||
                ReadInt(episode, "chapter_id") != 300100 ||
                ReadInt(episode, "voice_type") != 1)
            {
                throw new InvalidOperationException(
                    $"The Event 1 story episode {episodeId} is invalid.");
            }
            ValidatePackage(
                ReadObject(story, "direction_resource"),
                $"StoryData/{episodeId}/direction",
                "5801");
            ValidatePackage(
                ReadObject(story, "message_resource"),
                $"StoryData/{episodeId}/message",
                "5801");
            ValidatePackage(
                ReadObject(story, "episode_panel"),
                $"Panel_Episode_{episodeId}",
                "47200");

            var directionOverlay = ReadObject(story, "direction_overlay");
            if (ReadString(directionOverlay, "file_name") !=
                    $"StoryData/{episodeId}/direction" ||
                ReadString(directionOverlay, "package_version") != "5802" ||
                ReadString(directionOverlay, "file_path") != "Master" ||
                !IsLowerHex(ReadString(directionOverlay, "file_hash"), 128) ||
                ReadLong(directionOverlay, "file_size") <= 0 ||
                ReadString(directionOverlay, "package_type") != "1" ||
                ReadString(directionOverlay, "package_id") != "0" ||
                string.IsNullOrWhiteSpace(ReadString(directionOverlay, "remote_path")) ||
                string.IsNullOrWhiteSpace(ReadString(directionOverlay, "storage_path")) ||
                ReadString(directionOverlay, "overlay_revision") !=
                    SilentDirectionOverlayRevision ||
                ReadString(directionOverlay, "source_package_version") != "5801" ||
                ReadString(directionOverlay, "source_file_hash_sha512") !=
                    ReadString(ReadObject(story, "direction_resource"), "file_hash_sha512") ||
                ReadLong(directionOverlay, "source_file_size") !=
                    ReadLong(ReadObject(story, "direction_resource"), "file_size") ||
                !IsLowerHex(ReadString(directionOverlay, "source_salt_hex"), 16))
            {
                throw new InvalidOperationException(
                    $"The Event 1 silent direction overlay for episode {episodeId} is invalid.");
            }

            var verification = ReadObject(story, "direction_verification");
            var rowCount = ReadInt(verification, "row_count");
            var displayCount = ReadInt(verification, "display_message_command_count");
            var sourceNonEmptyCount =
                ReadInt(verification, "non_empty_voice_parameter_count_before");
            var clearedCount = ReadInt(verification, "cleared_voice_parameter_count");
            var remainingCount =
                ReadInt(verification, "non_empty_voice_parameter_count_after");
            var clearedParameters = ReadArray(verification, "cleared_voice_parameters");
            if (ReadInt(verification, "command_id") != 201 ||
                ReadString(verification, "voice_parameter_field") != "command_value8" ||
                ReadInt(verification, "voice_parameter_index") != 7 ||
                rowCount <= 0 ||
                displayCount <= 0 ||
                sourceNonEmptyCount < 0 ||
                sourceNonEmptyCount > displayCount ||
                clearedCount != sourceNonEmptyCount ||
                remainingCount != 0 ||
                clearedParameters.Count != clearedCount ||
                !IsLowerHex(ReadString(verification, "source_plaintext_sha256"), 64) ||
                !IsLowerHex(ReadString(verification, "output_plaintext_sha256"), 64))
            {
                throw new InvalidOperationException(
                    $"The Event 1 silent direction verification for episode {episodeId} is invalid.");
            }

            foreach (var clearedParameterNode in clearedParameters)
            {
                var clearedParameter = clearedParameterNode?.AsObject()
                    ?? throw new InvalidOperationException(
                        $"The Event 1 cleared voice parameter for episode {episodeId} is missing.");
                if (string.IsNullOrWhiteSpace(ReadString(clearedParameter, "direction_id")) ||
                    string.IsNullOrWhiteSpace(ReadString(clearedParameter, "turn")) ||
                    string.IsNullOrWhiteSpace(ReadString(clearedParameter, "voice_file_name")) ||
                    ReadString(clearedParameter, "after").Length != 0)
                {
                    throw new InvalidOperationException(
                        $"The Event 1 cleared voice parameter for episode {episodeId} is invalid.");
                }
            }

            directionRowCount += rowCount;
            displayMessageCommandCount += displayCount;
            sourceNonEmptyVoiceParameterCount += sourceNonEmptyCount;
            clearedVoiceParameterCount += clearedCount;
            remainingNonEmptyVoiceParameterCount += remainingCount;
            overlays.Add(new SilentDirectionOverlayPackageEvidence(
                episodeId,
                ReadString(directionOverlay, "file_name"),
                ReadString(directionOverlay, "package_version"),
                ReadString(directionOverlay, "file_path"),
                ReadString(directionOverlay, "file_hash"),
                ReadLong(directionOverlay, "file_size"),
                ReadString(directionOverlay, "package_type"),
                ReadString(directionOverlay, "package_id"),
                ReadString(directionOverlay, "remote_path"),
                ReadString(directionOverlay, "storage_path")));
        }

        if (ReadInt(counts, "direction_row_count") != directionRowCount ||
            ReadInt(counts, "display_message_command_count") != displayMessageCommandCount ||
            ReadInt(counts, "source_non_empty_voice_parameter_count") !=
                sourceNonEmptyVoiceParameterCount ||
            ReadInt(counts, "cleared_voice_parameter_count") != clearedVoiceParameterCount ||
            ReadInt(counts, "remaining_non_empty_voice_parameter_count") !=
                remainingNonEmptyVoiceParameterCount)
        {
            throw new InvalidOperationException(
                "The Event 1 direction verification totals are not self-consistent.");
        }

        var overlayManifest = ReadObject(root, "silent_direction_overlays");
        var sourceOverridePackageCount =
            ReadInt(overlayManifest, "source_override_package_count");
        var generatedOverridePackageCount =
            ReadInt(overlayManifest, "generated_override_package_count");
        var combinedOverridePackageCount =
            ReadInt(overlayManifest, "combined_override_package_count");
        var targetPackageVersion = ReadString(overlayManifest, "target_package_version");
        if (ReadString(overlayManifest, "revision_id") != SilentDirectionOverlayRevision ||
            ReadString(overlayManifest, "manifest_file_name") != "resource-overrides.json" ||
            ReadString(overlayManifest, "staging_delta_manifest_file_name") !=
                "resource-overrides.json" ||
            ReadString(overlayManifest, "staging_combined_manifest_file_name") !=
                "combined-resource-overrides.json" ||
            !IsLowerHex(ReadString(overlayManifest, "manifest_sha256"), 64) ||
            sourceOverridePackageCount < 0 ||
            generatedOverridePackageCount != overlays.Count ||
            combinedOverridePackageCount !=
                sourceOverridePackageCount + generatedOverridePackageCount ||
            overlays.Any(overlay => overlay.PackageVersion != targetPackageVersion))
        {
            throw new InvalidOperationException(
                "The Event 1 silent direction overlay manifest is invalid.");
        }

        return new SilentDirectionOverlayManifestEvidence(
            ReadString(overlayManifest, "revision_id"),
            ReadString(overlayManifest, "manifest_sha256"),
            sourceOverridePackageCount,
            generatedOverridePackageCount,
            combinedOverridePackageCount,
            targetPackageVersion,
            Freeze(overlays));
    }

    private static void ValidateDispatcherReference(JsonObject reference)
    {
        if (ReadString(reference, "artifact_file_name") != DispatcherFileName ||
            ReadString(reference, "artifact_sha256") != DispatcherSha256 ||
            ReadString(reference, "revision_id") != DispatcherRevision ||
            ReadString(reference, "schema_version") != DispatcherSchema)
        {
            throw new InvalidOperationException(
                "The Event 1 story command dispatcher reference is invalid.");
        }
    }

    private static void ValidateClientDispatcherEvidence(JsonObject root)
    {
        var conclusions = ReadObject(root, "conclusions");
        var publication = ReadObject(root, "publication");
        var dispatcher = ReadObject(root, "dispatcher");
        var jumpTable = ReadObject(dispatcher, "jump_table");
        var relocation = ReadObject(dispatcher, "typeinfo_relocation");
        var source = ReadObject(root, "source");
        var apk = ReadObject(source, "apk");
        var zipEntries = ReadObject(apk, "zip_entries");
        var il2Cpp = ReadObject(zipEntries, "lib/arm64-v8a/libil2cpp.so");
        var metadata = ReadObject(
            zipEntries,
            "assets/bin/Data/Managed/Metadata/global-metadata.dat");
        var dumper = ReadObject(source, "il2cpp_dumper");
        var typeInfo = ReadObject(dumper, "typeinfo_symbol");
        var voiceBranch = ReadObject(root, "voice_branch");
        var emptyCheck = ReadObject(voiceBranch, "parameter_and_empty_check");
        var voicePathCall = ReadObject(voiceBranch, "voice_path_call");
        var voicePlayCall = ReadObject(voiceBranch, "voice_play_call");
        if (ReadString(root, "schema_version") != DispatcherSchema ||
            ReadString(root, "revision_id") != DispatcherRevision ||
            ReadString(conclusions, "command_201_dispatches_to") !=
                "UTSStoryPlayer.CommandDisplayMessage" ||
            ReadString(conclusions, "empty_voice_parameter_behavior") !=
                "skip_voice_path_and_play_calls_then_continue_dialogue" ||
            ReadString(conclusions, "story_direction_voice_parameter_values") !=
                "unverified_encrypted_source_rows" ||
            ReadBoolean(publication, "authorizes_stage_publication") ||
            ReadInt(dispatcher, "command_id") != 201 ||
            ReadString(dispatcher, "command_id_field_offset") != "0x1c" ||
            ReadString(dispatcher, "create_story_command_rva") != "0x25170e0" ||
            ReadString(dispatcher, "dispatch_target_rva") != "0x25175d0" ||
            ReadString(jumpTable, "rva") != "0xd65392" ||
            ReadString(jumpTable, "bytes_hex") != "00714d68" ||
            ReadString(relocation, "cell_rva") != "0x4585328" ||
            ReadString(relocation, "type") != "R_AARCH64_RELATIVE" ||
            ReadString(relocation, "addend_rva") != "0x46a07a0" ||
            ReadString(relocation, "symbol") !=
                "UTSStoryPlayer.CommandDisplayMessage_TypeInfo" ||
            ReadString(apk, "sha256") !=
                "8f08e8f80167a946b1c34a8ef135ab3ab5c9cd1578ac2bd675374b1e453c24f6" ||
            ReadString(il2Cpp, "sha256") !=
                "cc2c4c9108d2c56e063e28384962555a49de08137dd862b011b5a23c4b07445d" ||
            ReadString(metadata, "sha256") !=
                "e6b9c266808f83dfd992424be2207e7cda01e59771bf5568f1e9997753c46c37" ||
            ReadInt(metadata, "metadata_version") != 31 ||
            ReadString(dumper, "dump_cs_sha256") !=
                "a737474073a08196cffd43d17ea5a70b4c953f31d0850e2a5dc09ea1bd88714e" ||
            ReadString(dumper, "script_json_sha256") !=
                "61c6d93354162568480e212db3074e8e3a41de70e596faa2e81c68a072e1b188" ||
            ReadString(typeInfo, "name") !=
                "UTSStoryPlayer.CommandDisplayMessage_TypeInfo" ||
            ReadString(voiceBranch, "command_display_message_run_rva") != "0x2514134" ||
            ReadInt(voiceBranch, "voice_parameter_index") != 7 ||
            ReadString(emptyCheck, "rva") != "0x25143b8" ||
            ReadString(voicePathCall, "rva") != "0x25143f0" ||
            ReadString(voicePlayCall, "rva") != "0x2514428" ||
            ReadString(voiceBranch, "empty_voice_branch_target_rva") != "0x251442c")
        {
            throw new InvalidOperationException(
                "The Event 1 client dispatcher evidence is invalid.");
        }
    }

    private static void ValidateSource(JsonObject source, bool includeStory)
    {
        if (ReadString(source, "event_master_ledger_artifact_sha256") != MasterLedgerSha256 ||
            ReadString(source, "event_master_ledger_revision_id") !=
                EventNativeCombatDependencyLedgerCatalog.RevisionId ||
            ReadString(source, "resource_snapshot_archive_sha256") != ResourceSnapshotSha256 ||
            ReadInt(source, "resource_snapshot_format_version") != 1 ||
            (includeStory &&
                (ReadString(source, "story_archive_artifact_sha256") != StoryArchiveSha256 ||
                 ReadString(source, "story_archive_schema_version") != StoryArchiveSchema)))
        {
            throw new InvalidOperationException("The Event 1 evidence source revision is invalid.");
        }
    }

    private static void ValidateScope(JsonObject scope, bool includeEpisodes)
    {
        if (ReadInt(scope, "event_group_id") != EventNativeCombatDependencyLedgerCatalog.EventGroupId ||
            ReadInt(scope, "root_event_id") != EventNativeCombatDependencyLedgerCatalog.RootEventId ||
            !ReadIntArray(scope, "pending_stage_ids").SequenceEqual(ExpectedPendingStageIds) ||
            (includeEpisodes &&
                !ReadIntArray(scope, "episode_ids").SequenceEqual(ExpectedEpisodeIds)))
        {
            throw new InvalidOperationException("The Event 1 evidence scope is invalid.");
        }
    }

    private static void ValidatePackages(JsonArray packages, int expectedCount)
    {
        if (packages.Count != expectedCount)
        {
            throw new InvalidOperationException("The Event 1 evidence package count is invalid.");
        }
        foreach (var package in packages)
        {
            ValidatePackage(package!.AsObject(), expectedName: null, expectedVersion: null);
        }
    }

    private static void ValidatePackage(
        JsonObject package,
        string? expectedName,
        string? expectedVersion)
    {
        var hash = ReadString(package, "file_hash_sha512");
        if ((expectedName is not null && ReadString(package, "file_name") != expectedName) ||
            (expectedVersion is not null && ReadString(package, "package_version") != expectedVersion) ||
            ReadLong(package, "file_size") <= 0 ||
            hash.Length != 128 || hash.Any(character =>
                character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')) ||
            string.IsNullOrWhiteSpace(ReadString(package, "remote_path")) ||
            string.IsNullOrWhiteSpace(ReadString(package, "storage_path")))
        {
            throw new InvalidOperationException("The Event 1 evidence package is invalid.");
        }
    }

    private static IReadOnlyList<RecoveredEnemySlot> ReadEnemySlots(JsonObject stage) =>
        Freeze(ReadArray(stage, "enemy_slots")
            .Select(node =>
            {
                var slot = node?.AsObject()
                    ?? throw new InvalidOperationException("The Event 1 enemy slot is missing.");
                return new RecoveredEnemySlot(
                    ReadInt(slot, "slot"),
                    ReadInt(slot, "enemy_id"));
            }));

    private static JsonObject ReadObject(JsonObject source, string property) =>
        source[property]?.AsObject()
        ?? throw new InvalidOperationException(
            $"The Event 1 evidence property '{property}' is missing.");

    private static JsonArray ReadArray(JsonObject source, string property) =>
        source[property]?.AsArray()
        ?? throw new InvalidOperationException(
            $"The Event 1 evidence property '{property}' is missing.");

    private static string ReadString(JsonObject source, string property) =>
        source[property]?.GetValue<string>()
        ?? throw new InvalidOperationException(
            $"The Event 1 evidence property '{property}' is missing.");

    private static int ReadInt(JsonObject source, string property) =>
        source[property]?.GetValue<int>()
        ?? throw new InvalidOperationException(
            $"The Event 1 evidence property '{property}' is missing.");

    private static long ReadLong(JsonObject source, string property) =>
        source[property]?.GetValue<long>()
        ?? throw new InvalidOperationException(
            $"The Event 1 evidence property '{property}' is missing.");

    private static bool ReadBoolean(JsonObject source, string property) =>
        source[property]?.GetValue<bool>()
        ?? throw new InvalidOperationException(
            $"The Event 1 evidence property '{property}' is missing.");

    private static bool IsLowerHex(string value, int expectedLength) =>
        value.Length == expectedLength && value.All(character =>
            character is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static IReadOnlyList<int> ReadIntArray(JsonObject source, string property) =>
        Freeze(ReadArray(source, property).Select(node =>
            node?.GetValue<int>()
            ?? throw new InvalidOperationException(
                $"The Event 1 evidence array '{property}' contains a null value.")));

    private static IReadOnlyList<string> ReadStringArray(JsonObject source, string property) =>
        Freeze(ReadArray(source, property).Select(node =>
            node?.GetValue<string>()
            ?? throw new InvalidOperationException(
                $"The Event 1 evidence array '{property}' contains a null value.")));

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    internal sealed record PhysicalPackageEvidence(
        string FileName,
        string PackageVersion,
        string FileHashSha512,
        long FileSize,
        string RemotePath,
        string StoragePath);

    internal sealed record SilentDirectionOverlayManifestEvidence(
        string RevisionId,
        string ManifestSha256,
        int SourceOverridePackageCount,
        int GeneratedOverridePackageCount,
        int CombinedOverridePackageCount,
        string TargetPackageVersion,
        IReadOnlyList<SilentDirectionOverlayPackageEvidence> Overlays);

    internal sealed record SilentDirectionOverlayPackageEvidence(
        int EpisodeId,
        string FileName,
        string PackageVersion,
        string FilePath,
        string FileHashSha512,
        long FileSize,
        string PackageType,
        string PackageId,
        string RemotePath,
        string StoragePath);
}
