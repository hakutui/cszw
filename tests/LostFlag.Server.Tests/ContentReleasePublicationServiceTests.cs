using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ContentReleasePublicationServiceTests
{
    private static readonly DateTimeOffset ValidatedAtUtc = new(2026, 8, 27, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ShopReleaseRevisionBundleFormatsAndStrictlyParsesCanonicalValue()
    {
        var eventShopRevisionId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        var value = ShopReleaseRevisionBundle.Create(eventShopRevisionId);

        Assert.Equal(
            $"{ShopReleaseRevisionBundle.Schema};normal={NormalShopCatalog.Version};event={eventShopRevisionId:D}",
            value);
        Assert.True(ShopReleaseRevisionBundle.TryParse(value, out var bundle));
        Assert.NotNull(bundle);
        Assert.Equal(NormalShopCatalog.Version, bundle.NormalShopRevision);
        Assert.Equal(eventShopRevisionId, bundle.EventShopRevisionId);
    }

    [Theory]
    [InlineData("lostflag-shop-bundle/v2;normal=alpha-v1;event=11111111-1111-1111-1111-111111111111")]
    [InlineData("lostflag-shop-bundle/v1;normal=alpha-v2;event=11111111-1111-1111-1111-111111111111")]
    [InlineData("lostflag-shop-bundle/v1;normal=alpha-v1;event=11111111111111111111111111111111")]
    [InlineData("lostflag-shop-bundle/v1;normal=alpha-v1;event=00000000-0000-0000-0000-000000000000")]
    public void ShopReleaseRevisionBundleRejectsNonCanonicalValues(string value)
    {
        Assert.False(ShopReleaseRevisionBundle.TryParse(value, out var bundle));
        Assert.Null(bundle);
    }

    [Fact]
    public void ShopReleaseRevisionBundleRejectsEmptyEventShopRevision()
    {
        var emptyValue = $"{ShopReleaseRevisionBundle.Schema};normal={NormalShopCatalog.Version};event={Guid.Empty:D}";

        Assert.Throws<ArgumentException>(() => ShopReleaseRevisionBundle.Create(Guid.Empty));
        Assert.False(ShopReleaseRevisionBundle.TryParse(emptyValue, out var bundle));
        Assert.Null(bundle);
    }

    [Fact]
    public async Task PublishAsyncRejectsReferenceIssuesWithoutCallingStorePublish()
    {
        var revision = await CreateContentReleaseRevisionAsync();
        var issue = new ContentReleaseReferenceIssue(
            "clientRevision",
            "client_revision_mismatch",
            "client-a",
            "client-b");
        var store = new FakeContentReleaseStore(revision);
        var validator = new FakeReferenceValidator([issue]);
        var service = new ContentReleasePublicationService(store, validator);

        var exception = await Assert.ThrowsAsync<ContentReleaseReferenceValidationException>(
            () => service.PublishAsync(
                revision.RevisionId,
                "publisher",
                ValidatedAtUtc,
                CancellationToken.None));

        Assert.Equal([issue], exception.Issues);
        Assert.Equal(1, validator.CallCount);
        Assert.Equal(0, store.PublishCallCount);
    }

    [Fact]
    public async Task PublishAsyncCallsStoreWhenReferencesAreValid()
    {
        var revision = await CreateContentReleaseRevisionAsync();
        var store = new FakeContentReleaseStore(revision);
        var validator = new FakeReferenceValidator([]);
        var service = new ContentReleasePublicationService(store, validator);

        var transition = await service.PublishAsync(
            revision.RevisionId,
            "publisher",
            ValidatedAtUtc,
            CancellationToken.None);

        Assert.Same(revision, transition.Published);
        Assert.Null(transition.Retired);
        Assert.Equal(1, validator.CallCount);
        Assert.Equal(1, store.PublishCallCount);
        Assert.Equal("publisher", store.LastPublishedBy);
        Assert.Equal(ValidatedAtUtc, store.LastPublishedAtUtc);
    }

    [Fact]
    public async Task PublishAsyncThrowsNotFoundBeforeReferenceValidation()
    {
        var revisionId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var store = new FakeContentReleaseStore(null);
        var validator = new FakeReferenceValidator([]);
        var service = new ContentReleasePublicationService(store, validator);

        var exception = await Assert.ThrowsAsync<ContentReleaseNotFoundException>(
            () => service.PublishAsync(
                revisionId,
                "publisher",
                ValidatedAtUtc,
                CancellationToken.None));

        Assert.Equal(revisionId, exception.RevisionId);
        Assert.Equal(0, validator.CallCount);
        Assert.Equal(0, store.PublishCallCount);
    }

    [Fact]
    public async Task ReferenceValidatorAcceptsTheCompletePublishedContentChain()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(scope.Snapshot);

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Issues);
    }

    [Fact]
    public async Task ScheduledValidationRequiresOneExactActivityWindow()
    {
        using var scope = new ReferenceValidationScope();
        var exact = await scope.Validator.ValidateScheduleAsync(scope.Snapshot,
            ValidatedAtUtc.AddHours(-1), ValidatedAtUtc.AddHours(1), CancellationToken.None);
        Assert.True(exact.IsValid);
        var partial = await scope.Validator.ValidateScheduleAsync(scope.Snapshot,
            ValidatedAtUtc, ValidatedAtUtc.AddMinutes(30), CancellationToken.None);
        AssertInvalid(partial, "activityRevision", "activity_schedule_window_mismatch");
    }

    [Fact]
    public async Task ScheduledActivityCanRetainAKnownClosedNormalPoolWithoutEnablingIt()
    {
        using var scope = new ReferenceValidationScope(gachaPublished: false, clientClosureReady: false);
        var ordinary = await scope.ValidateAsync(scope.Snapshot);
        AssertInvalid(ordinary, "gachaRevision", "gacha_revision_not_published");
        var scheduled = await scope.Validator.ValidateScheduleAsync(scope.Snapshot,
            ValidatedAtUtc.AddHours(-1), ValidatedAtUtc.AddHours(1), CancellationToken.None);
        Assert.True(scheduled.IsValid);
        var activation = await scope.Validator.ValidateScheduledActivationAsync(scope.Snapshot,
            ValidatedAtUtc, CancellationToken.None);
        Assert.True(activation.IsValid);
        var unknown = await scope.Validator.ValidateScheduledActivationAsync(
            scope.CreateSnapshot(gachaRevision: "unknown"), ValidatedAtUtc, CancellationToken.None);
        AssertInvalid(unknown, "gachaRevision", "gacha_revision_unknown");
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenManifestFieldDrifts()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(scope.CreateSnapshot(clientRevision: "client-revision-drift"));

        AssertInvalid(validation, "clientRevision", "client_revision_mismatch");
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenMainlineRevisionIsUnpublished()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(mainlineRevision: MainlineReleaseCatalog.UnpublishedRevision));

        AssertInvalid(validation, "mainlineRevision", "mainline_revision_mismatch");
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenTrainingRevisionIsUnpublished()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(trainingRevision: TrainingReleaseCatalog.UnpublishedRevision));

        AssertInvalid(validation, "trainingRevision", "training_revision_mismatch");
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenPlayerGrowthRevisionIsUnpublished()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(
                playerGrowthRevision: ContentReleaseSnapshot.UnpublishedPlayerGrowthRevision));

        AssertInvalid(validation, "playerGrowthRevision", "player_growth_revision_mismatch");
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenGachaIsNotPublished()
    {
        using var scope = new ReferenceValidationScope(gachaPublished: false);

        var validation = await scope.ValidateAsync(scope.Snapshot);

        AssertInvalid(validation, "gachaRevision", "gacha_revision_not_published");
    }

    [Fact]
    public async Task ReferenceValidatorAcceptsAnyKnownImmutableGachaRevision()
    {
        using var scope = new ReferenceValidationScope();
        var historicalRevision = scope.GachaRevisions.List()[0].Id;

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(gachaRevision: historicalRevision));

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Issues);
    }

    [Fact]
    public async Task ReferenceValidatorRejectsUnknownGachaRevision()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(gachaRevision: "lostflag-normal-gacha-master-57201/unknown"));

        AssertInvalid(validation, "gachaRevision", "gacha_revision_unknown");
    }

    [Fact]
    public async Task ReferenceValidatorRejectsAClientClosureWithKnownBlockers()
    {
        using var scope = new ReferenceValidationScope(clientClosureReady: false);

        var validation = await scope.ValidateAsync(scope.Snapshot);

        AssertInvalid(
            validation,
            "gachaRevision",
            "gacha_client_translation_not_verified");
        AssertInvalid(
            validation,
            "gachaRevision",
            "gacha_client_runtime_acceptance_not_verified");
    }

    [Fact]
    public async Task ReferenceValidatorDowngradesClientClosureBlockersWhenRequireClientClosureIsOff()
    {
        using var scope = new ReferenceValidationScope(
            clientClosureReady: false,
            requireClientClosure: false);

        var validation = await scope.ValidateAsync(scope.Snapshot);

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Issues);
        Assert.DoesNotContain(
            validation.Issues,
            issue => issue.Code.StartsWith("gacha_client_", StringComparison.Ordinal));
        var warnings = scope.Logger.Entries
            .Where(entry => entry.Level == LogLevel.Warning)
            .Select(entry => entry.Message)
            .ToList();
        Assert.Contains(
            warnings,
            message => message.Contains("gacha_client_translation_not_verified", StringComparison.Ordinal) &&
                       message.Contains("Gacha:RequireClientClosure=false", StringComparison.Ordinal));
        Assert.Contains(
            warnings,
            message => message.Contains("gacha_client_runtime_acceptance_not_verified", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenActivityDoesNotMatchCurrentDeployment()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(activityRevision: "33333333-3333-3333-3333-333333333333"));

        AssertInvalid(validation, "activityRevision", "activity_revision_not_current");
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenActivityRevisionHasUnclosedEventStages()
    {
        using var scope = new ReferenceValidationScope(
            activityPublishedStageIds: [5001101, 5001102, 5001103, 5001104, 5001105, 5001106]);

        var validation = await scope.ValidateAsync(scope.Snapshot);

        AssertInvalid(
            validation,
            "activityRevision",
            "activity_revision_native_combat_closure_incomplete");
    }

    [Fact]
    public async Task ReferenceValidatorAcceptsAnEventOneStoryOnlyActivityRevisionWithoutPublishedStages()
    {
        using var scope = new ReferenceValidationScope(activityPublishedStageIds: []);

        var validation = await scope.ValidateAsync(scope.Snapshot);

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Issues);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    public async Task ReferenceValidatorAcceptsRecoveredNonEventOneActivityRevision(
        int activityEventGroupId)
    {
        using var scope = new ReferenceValidationScope(activityEventGroupId: activityEventGroupId);

        var validation = await scope.ValidateAsync(scope.Snapshot);

        Assert.True(validation.IsValid);
        Assert.Empty(validation.Issues);
    }

    [Fact]
    public async Task ReferenceValidatorFailsClosedWhenShopDoesNotMatchPublishedRevision()
    {
        using var scope = new ReferenceValidationScope();
        var unexpectedShopRevisionId = Guid.Parse("44444444-4444-4444-4444-444444444444");

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(shopRevision: ShopReleaseRevisionBundle.Create(unexpectedShopRevisionId)));

        AssertInvalid(validation, "shopRevision", "event_shop_revision_not_published");
    }

    [Fact]
    public async Task ScheduleRejectsProfileShopMismatchWhileOrdinaryPublicationRetainsLegacyCompatibility()
    {
        using var scope = new ReferenceValidationScope(shopConfigVersion: EventShopPolicy.PublicBetaV1);

        Assert.True((await scope.ValidateAsync(scope.Snapshot)).IsValid);
        var validation = await scope.Validator.ValidateScheduleAsync(scope.Snapshot,
            ValidatedAtUtc.AddHours(-1), ValidatedAtUtc.AddHours(1), CancellationToken.None);
        AssertInvalid(validation, "shopRevision", "event_shop_config_profile_mismatch");
        var activation = await scope.Validator.ValidateScheduledActivationAsync(
            scope.Snapshot, ValidatedAtUtc, CancellationToken.None);
        AssertInvalid(activation, "shopRevision", "event_shop_config_profile_mismatch");
    }

    [Theory]
    [InlineData("mission", "missionRevision", "mission_revision_mismatch")]
    [InlineData("reward", "rewardRevision", "reward_revision_mismatch")]
    public async Task ReferenceValidatorFailsClosedWhenStaticPolicyUsesPlaceholder(
        string policy,
        string expectedField,
        string expectedCode)
    {
        using var scope = new ReferenceValidationScope();
        var snapshot = policy == "mission"
            ? scope.CreateSnapshot(missionRevision: "TODO")
            : scope.CreateSnapshot(rewardRevision: "TODO");

        var validation = await scope.ValidateAsync(snapshot);

        AssertInvalid(validation, expectedField, expectedCode);
    }

    [Fact]
    public async Task ReferenceValidatorRejectsLegacyTutorialOnlyRewardRevision()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(
            scope.CreateSnapshot(rewardRevision: "lostflag-rewards-p9d-core/v2"));

        AssertInvalid(validation, "rewardRevision", "reward_revision_mismatch");
        Assert.Contains(
            validation.Issues,
            issue => issue.Field == "rewardRevision" &&
                     issue.Expected == RewardReleaseCatalog.Revision &&
                     issue.Actual == "lostflag-rewards-p9d-core/v2");
    }

    [Fact]
    public async Task ReferenceValidatorRejectsV36ForNewPublicationAfterNativeCombatBinding()
    {
        using var scope = new ReferenceValidationScope();

        var validation = await scope.ValidateAsync(scope.CreateSnapshot(
            mainlineRevision: MainlineReleaseCatalog.Q19ThroughQ21PartialBatchRevision));

        AssertInvalid(validation, "mainlineRevision", "mainline_revision_mismatch");
    }

    private static void AssertInvalid(
        ContentReleaseReferenceValidation validation,
        string expectedField,
        string expectedCode)
    {
        Assert.False(validation.IsValid);
        Assert.Contains(validation.Issues, issue =>
            issue.Field == expectedField && issue.Code == expectedCode);
    }

    private static async Task<ContentReleaseRevision> CreateContentReleaseRevisionAsync()
    {
        var store = new InMemoryContentReleaseStore();
        return await store.CreateDraftAsync(
            new ContentReleaseSnapshot(
                "publication-service-test",
                "client-revision-test",
                "master-revision-test",
                "resource-revision-test",
                "translation-revision-test",
                MainlineReleaseCatalog.Revision,
                "11111111-1111-1111-1111-111111111111",
                GachaOptions.AlphaRevision,
                ShopReleaseRevisionBundle.Create(Guid.Parse("55555555-5555-5555-5555-555555555555")),
                MissionReleaseCatalog.Revision,
                RewardReleaseCatalog.Revision,
                TrainingReleaseCatalog.Revision),
            "tester",
            ValidatedAtUtc,
            CancellationToken.None);
    }

    private sealed class ReferenceValidationScope : IDisposable
    {
        private const string ManifestFileName = "release-manifest.json";
        private const string ClientRevision = "client-revision-test";
        private const string MasterRevision = "master-revision-test";
        private const string ResourceRevision = "resource-revision-test";
        private const string TranslationRevision = "translation-revision-test";

        private readonly string manifestDirectory;

        public ReferenceValidationScope(
            bool gachaPublished = true,
            bool clientClosureReady = true,
            bool requireClientClosure = true,
            int activityEventGroupId = EventNativeCombatDependencyLedgerCatalog.EventGroupId,
            IReadOnlyList<int>? activityPublishedStageIds = null,
            string? shopConfigVersion = null)
        {
            manifestDirectory = Path.Combine(
                Path.GetTempPath(),
                $"lostflag-content-release-publication-tests-{Guid.NewGuid():N}");
            Directory.CreateDirectory(manifestDirectory);
            File.WriteAllText(Path.Combine(manifestDirectory, ManifestFileName), """
                {
                  "release_id": "content-release-reference-test",
                  "server_contract": "7.4.0",
                  "client_version": "7.4.0",
                  "resource_version": "1",
                  "localization_version": "translation-revision-test",
                  "resource_override_package_count": 1,
                  "activities_version": "activities-test",
                  "generated_at": "2026-08-27T00:00:00+00:00",
                  "product_version": "1.0.0",
                  "client_revision": "client-revision-test",
                  "master_revision": "master-revision-test",
                  "resource_revision": "resource-revision-test",
                  "translation_revision": "translation-revision-test"
                }
                """);

            var publicBetaOptions = new PublicBetaOptions
            {
                Enabled = true,
                ReleaseManifestPath = ManifestFileName,
                ProductVersion = "1.0.0",
                ClientVersion = "7.4.0",
                ResourceVersion = "1",
                TranslationRevision = TranslationRevision,
                EventShopEnabled = true
            };
            var releaseManifest = new ReleaseManifestService(
                new TestHostEnvironment(manifestDirectory),
                Options.Create(publicBetaOptions));
            Catalog = RecoveredEventCatalog.Load(FindCatalogPath());
            var eventNativeCombatDependencies = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                Catalog);
            var group = Catalog.Groups.Single(item => item.EventGroupId == activityEventGroupId);
            var defaultActivityPublishedStageIds = activityEventGroupId ==
                    EventNativeCombatDependencyLedgerCatalog.EventGroupId
                ? eventNativeCombatDependencies.RuntimePublishedStageIds.ToArray()
                : group.Stages
                    .OrderBy(stage => stage.StageNo)
                    .ThenBy(stage => stage.StageId)
                    .Select(stage => stage.StageId)
                    .ToArray();
            ActivityRevisionId = Guid.Parse("66666666-6666-6666-6666-666666666666");
            ShopRevisionId = Guid.Parse("77777777-7777-7777-7777-777777777777");
            var activityRevision = new EventReleaseRevision(
                ActivityRevisionId,
                group.EventGroupId,
                group.EventTopGroupId,
                group.RootEvent.EventId,
                group.RootEvent.ChapterEntry.ChapterId,
                EventContentState.Published,
                EventUnlockPolicy.Prerequisites,
                activityPublishedStageIds ?? defaultActivityPublishedStageIds,
                [],
                [],
                ValidatedAtUtc.AddMinutes(-2),
                new EventReleaseEvidence(
                    $"event-group-{group.EventGroupId}/resources",
                    ValidatedAtUtc.AddMinutes(-2)),
                new EventReleaseEvidence(
                    $"event-group-{group.EventGroupId}/protocol",
                    ValidatedAtUtc.AddMinutes(-1)));
            var deployment = new EventReleaseDeployment(
                Guid.Parse("88888888-8888-8888-8888-888888888888"),
                ActivityRevisionId,
                group.EventGroupId,
                ValidatedAtUtc.AddHours(-1),
                ValidatedAtUtc.AddHours(1),
                ValidatedAtUtc.AddMinutes(-1),
                null,
                null);
            var eventShop = new EventShopRevision(
                ShopRevisionId,
                group.EventGroupId,
                shopConfigVersion ?? EventActivityProfileCatalog.Default
                    .GetRequired(group.EventGroupId).ShopConfigVersion,
                EventShopRevisionState.Published,
                ValidatedAtUtc.AddMinutes(-2),
                ValidatedAtUtc.AddMinutes(-1));
            EventReleases = new FakeEventReleaseStore(activityRevision, deployment);
            EventShops = new FakeEventShopStore(eventShop);
            var prizeCatalog = NormalGachaPrizeCatalog.LoadFromContentRoot(FindServerContentRoot());
            GachaRevisions = new NormalGachaPoolRevisionCatalog(prizeCatalog);
            var clientClosure = clientClosureReady
                ? CreateVerifiedClientClosure(prizeCatalog)
                : NormalGachaClientClosureCatalog.LoadFromContentRoot(
                    FindServerContentRoot(),
                    prizeCatalog);
            Snapshot = CreateSnapshot();
            Validator = new ContentReleaseReferenceValidator(
                releaseManifest,
                Options.Create(
                    new GachaOptions
                    {
                        EnablePublishedNormalGacha = gachaPublished,
                        PublishedAlphaRevision = gachaPublished ? GachaOptions.AlphaRevision : string.Empty,
                        RequireClientClosure = requireClientClosure
                    }),
                GachaRevisions,
                clientClosure,
                Options.Create(publicBetaOptions),
                EventReleases,
                EventShops,
                Catalog,
                eventNativeCombatDependencies,
                launchStages: LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(FindServerContentRoot(), "Content")),
                logger: Logger);
        }

        public CapturingLogger<ContentReleaseReferenceValidator> Logger { get; } = new();

        private NormalGachaClientClosureCatalog CreateVerifiedClientClosure(
            NormalGachaPrizeCatalog prizeCatalog)
        {
            var sourcePath = Path.Combine(
                FindServerContentRoot(),
                "Content",
                NormalGachaClientClosureCatalog.FileName);
            var document = JsonNode.Parse(File.ReadAllText(sourcePath))!.AsObject();
            var binding = document["release_binding"]!.AsObject();
            binding["client_revision"] = ClientRevision;
            binding["master_revision"] = MasterRevision;
            binding["resource_revision"] = ResourceRevision;
            binding["translation_revision"] = TranslationRevision;
            var counts = document["counts"]!.AsObject();
            var characterIds = prizeCatalog.Prizes
                .Where(prize => prize.AnyType == 2102)
                .Select(prize => (JsonNode?)JsonValue.Create(prize.AnyId))
                .ToArray();
            counts["character_story_mapped_variations"] = characterIds.Length;
            counts["character_story_translated_variations"] = characterIds.Length;
            var coverage = document["coverage"]!.AsObject();
            coverage["character_story_mapped_variation_ids"] = new JsonArray(characterIds);
            coverage["character_story_translated_variation_ids"] =
                new JsonArray(characterIds.Select(node => node!.DeepClone()).ToArray());
            foreach (var component in document["components"]!.AsArray())
            {
                var item = component!.AsObject();
                item["state"] = "verified";
                item["blocking_reasons"] = new JsonArray();
            }

            var path = Path.Combine(
                manifestDirectory,
                NormalGachaClientClosureCatalog.FileName);
            File.WriteAllText(path, document.ToJsonString());
            var evidenceSourcePath = Path.Combine(
                FindServerContentRoot(),
                "Content",
                NormalGachaCharacterStoryEvidenceCatalog.FileName);
            var evidence = JsonNode.Parse(File.ReadAllText(evidenceSourcePath))!.AsObject();
            foreach (var story in evidence["stories"]!.AsArray())
            {
                var item = story!.AsObject();
                var translation = item["translation"]!.AsObject();
                var sourcePackage = item["message_resource"]!.AsObject();
                translation["state"] = "verified";
                translation["catalog_target_count"] = translation["required_target_count"]!.GetValue<int>();
                translation["missing_target_count"] = 0;
                translation["localized_package"] = new JsonObject
                {
                    ["logical_resource"] = sourcePackage["logical_resource"]!.GetValue<string>(),
                    ["package_version"] = sourcePackage["package_version"]!.GetValue<int>() + 1,
                    ["file_size"] = sourcePackage["file_size"]!.GetValue<int>(),
                    ["file_hash"] = new string('a', 128),
                    ["storage_path"] = $"fixture/{item["episode"]!["id"]!.GetValue<long>()}.pack"
                };
            }
            evidence["counts"]!["translated_variations"] = characterIds.Length;
            evidence["counts"]!["missing_translation_targets"] = 0;
            File.WriteAllText(
                Path.Combine(manifestDirectory, NormalGachaCharacterStoryEvidenceCatalog.FileName),
                evidence.ToJsonString());
            return NormalGachaClientClosureCatalog.Load(path, prizeCatalog);
        }

        public RecoveredEventCatalog Catalog { get; }

        public Guid ActivityRevisionId { get; }

        public Guid ShopRevisionId { get; }

        public FakeEventReleaseStore EventReleases { get; }

        public FakeEventShopStore EventShops { get; }

        public NormalGachaPoolRevisionCatalog GachaRevisions { get; }

        public ContentReleaseSnapshot Snapshot { get; }

        public ContentReleaseReferenceValidator Validator { get; }

        public ContentReleaseSnapshot CreateSnapshot(
            string? clientRevision = null,
            string? mainlineRevision = null,
            string? activityRevision = null,
            string? gachaRevision = null,
            string? shopRevision = null,
            string? missionRevision = null,
            string? rewardRevision = null,
            string? trainingRevision = null,
            string? playerGrowthRevision = null) =>
            new(
                "content-release-reference-test",
                clientRevision ?? ClientRevision,
                MasterRevision,
                ResourceRevision,
                TranslationRevision,
                mainlineRevision ?? MainlineReleaseCatalog.Revision,
                activityRevision ?? ActivityRevisionId.ToString("D"),
                gachaRevision ?? GachaOptions.AlphaRevision,
                shopRevision ?? ShopReleaseRevisionBundle.Create(ShopRevisionId),
                missionRevision ?? MissionReleaseCatalog.Revision,
                rewardRevision ?? RewardReleaseCatalog.Revision,
                trainingRevision ?? TrainingReleaseCatalog.Revision,
                playerGrowthRevision ?? BattleGrowthCatalog.RevisionId);

        public Task<ContentReleaseReferenceValidation> ValidateAsync(ContentReleaseSnapshot snapshot) =>
            Validator.ValidateAsync(snapshot, ValidatedAtUtc, CancellationToken.None);

        public void Dispose()
        {
            if (Directory.Exists(manifestDirectory))
            {
                Directory.Delete(manifestDirectory, recursive: true);
            }
        }
    }

    private sealed class FakeContentReleaseStore(ContentReleaseRevision? revision) : IContentReleaseStore
    {
        public string ProviderName => "Fake";

        public int PublishCallCount { get; private set; }

        public string? LastPublishedBy { get; private set; }

        public DateTimeOffset? LastPublishedAtUtc { get; private set; }

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<ContentReleaseRevision> CreateDraftAsync(
            ContentReleaseSnapshot snapshot,
            string createdBy,
            DateTimeOffset createdAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ContentReleaseRevision?> GetAsync(Guid revisionId, CancellationToken cancellationToken) =>
            Task.FromResult(revision?.RevisionId == revisionId ? revision : null);

        public Task<IReadOnlyList<ContentReleaseRevision>> ListAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ContentReleaseRevision> AdvanceAsync(
            Guid revisionId,
            ContentReleaseState targetState,
            string changedBy,
            DateTimeOffset changedAtUtc,
            ContentReleaseEvidence? resourceEvidence,
            ContentReleaseEvidence? protocolEvidence,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ContentReleaseRevision> PublishAsync(
            Guid revisionId,
            string publishedBy,
            DateTimeOffset publishedAtUtc,
            CancellationToken cancellationToken)
        {
            PublishCallCount++;
            LastPublishedBy = publishedBy;
            LastPublishedAtUtc = publishedAtUtc;
            return Task.FromResult(revision ?? throw new ContentReleaseNotFoundException(revisionId));
        }

        public async Task<ContentReleasePublicationTransition> PublishValidatedAsync(
            Guid revisionId,
            string publishedBy,
            DateTimeOffset publishedAtUtc,
            Func<CancellationToken, Task> validatePrecommitAsync,
            CancellationToken cancellationToken)
        {
            await validatePrecommitAsync(cancellationToken);
            var published = await PublishAsync(
                revisionId,
                publishedBy,
                publishedAtUtc,
                cancellationToken);
            return new ContentReleasePublicationTransition(published, null);
        }

        public Task<ContentReleaseRevision> RetireAsync(
            Guid revisionId,
            string retiredBy,
            DateTimeOffset retiredAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ContentReleaseRevision> CreateRollbackDraftAsync(
            Guid sourceRevisionId,
            string newReleaseId,
            string createdBy,
            DateTimeOffset createdAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ContentReleaseRevision?> GetPublishedAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeReferenceValidator(
        IReadOnlyList<ContentReleaseReferenceIssue> issues) : IContentReleaseReferenceValidator
    {
        public int CallCount { get; private set; }

        public Task<ContentReleaseReferenceValidation> ValidateAsync(
            ContentReleaseSnapshot snapshot,
            DateTimeOffset validatedAtUtc,
            CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new ContentReleaseReferenceValidation(validatedAtUtc, issues));
        }
    }

    private sealed class FakeEventReleaseStore(
        EventReleaseRevision revision,
        EventReleaseDeployment deployment) : IEventReleaseStore
    {
        public string ProviderName => "Fake";

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<EventReleaseRevision> CreateDraftRevisionAsync(
            int eventGroupId,
            DateTimeOffset createdAtUtc,
            CancellationToken cancellationToken,
            EventUnlockPolicy unlockPolicy = EventUnlockPolicy.Prerequisites,
            IReadOnlyCollection<int>? publishedStageIds = null,
            IReadOnlyCollection<int>? publishedExhibitionStageIds = null,
            IReadOnlyCollection<int>? publishedEpisodeIds = null) =>
            throw new NotSupportedException();

        public Task<EventReleaseRevision?> GetRevisionAsync(
            Guid revisionId,
            CancellationToken cancellationToken) =>
            Task.FromResult(revision.RevisionId == revisionId ? revision : null);

        public Task<EventReleaseRevision> AdvanceRevisionAsync(
            Guid revisionId,
            EventContentState targetState,
            CancellationToken cancellationToken,
            EventReleaseEvidence? resourceEvidence = null,
            EventReleaseEvidence? protocolEvidence = null) =>
            throw new NotSupportedException();

        public Task<EventReleaseDeployment> PublishAsync(
            Guid revisionId,
            DateTimeOffset startsAtUtc,
            DateTimeOffset endsAtUtc,
            DateTimeOffset publishedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventReleaseDeployment> RetireAsync(
            Guid deploymentId,
            DateTimeOffset retiredAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventReleaseDeployment> RetireAndRecordPreparationRecoveryAsync(
            string releaseId,
            Guid deploymentId,
            DateTimeOffset retiredAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventReleaseDeployment?> RecoverPreparationDeploymentAsync(
            string releaseId,
            Guid revisionId,
            DateTimeOffset configuredStartsAtUtc,
            DateTimeOffset configuredEndsAtUtc,
            DateTimeOffset recoveredAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventReleaseDeployment> RollbackAsync(
            Guid revisionId,
            DateTimeOffset startsAtUtc,
            DateTimeOffset endsAtUtc,
            DateTimeOffset publishedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventReleaseDeployment?> GetCurrentAsync(
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult(deployment.IsCurrentAt(nowUtc) ? deployment : null);

        public Task<IReadOnlyList<EventReleaseRevision>> ListRevisionsAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<EventReleaseDeployment>> ListDeploymentHistoryAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class FakeEventShopStore(EventShopRevision published) : IEventShopStore
    {
        public string ProviderName => "Fake";

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<EventShopRevision> CreateDraftAsync(
            int eventGroupId,
            string configVersion,
            DateTimeOffset createdAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventShopRevision?> SetStateAsync(
            Guid revisionId,
            EventShopRevisionState state,
            DateTimeOffset updatedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventShopPublicationCheckpoint?> PublishWithCheckpointAsync(
            Guid revisionId,
            DateTimeOffset publishedAtUtc,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task RestorePublicationCheckpointAsync(
            EventShopPublicationCheckpoint checkpoint,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<EventShopRevision>> ListRevisionsAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventShopRevision?> GetPublishedAsync(
            int eventGroupId,
            CancellationToken cancellationToken) =>
            Task.FromResult<EventShopRevision?>(
                published.EventGroupId == eventGroupId ? published : null);

        public Task<EventShopPlayerState> GetPlayerStateAsync(
            long userId,
            EventShopRevision revision,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<EventShopPurchaseResult> PurchaseAsync(
            EventShopPurchaseCommand command,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    public sealed record CapturedLogEntry(LogLevel Level, string Message);

    public sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<CapturedLogEntry> entries = [];

        public IReadOnlyList<CapturedLogEntry> Entries => entries;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            entries.Add(new CapturedLogEntry(logLevel, formatter(state, exception)));
        }
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public string ContentRootPath { get; set; } = contentRootPath;

        public IFileProvider ContentRootFileProvider { get; set; } =
            new PhysicalFileProvider(contentRootPath);
    }

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var sourcePath = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventCatalog.FileName}.");
    }

    private static string FindServerContentRoot() =>
        Directory.GetParent(Path.GetDirectoryName(FindCatalogPath())!)!.FullName;
}
