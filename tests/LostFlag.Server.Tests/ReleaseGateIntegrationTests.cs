using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ReleaseGateIntegrationTests : IClassFixture<LostFlagFactory>
{
    private readonly LostFlagFactory factory;

    public ReleaseGateIntegrationTests(LostFlagFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public void FormalTierRejectsAnInjectedQuestPublicationOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Quest must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsAnInjectedUnitCaptureOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Unit:EnableDecryptedRequestCapture", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Unit must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsAnInjectedProfileCaptureOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Profile:EnableDecryptedRequestCapture", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Profile must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsAnInjectedUnitSkillLevelUpOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Unit:EnableSkillLevelUp", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Unit must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsAnInjectedUnitExpItemUseOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Unit:EnableExpItemUse", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Unit must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsAnInjectedPermanentExpeditionProjection()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting(
                    "Expedition:EnablePermanentBeforeExpeditionProjection",
                    "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);

        Assert.Contains(
            "Expedition must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void EventStageBattlesRequirePublishedEventsAndQuestBattleGates()
    {
        using var invalidFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Events:EnableEventStageBattles", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);
        Assert.Contains(
            "Events:EnableEventStageBattles requires Events:EnablePublishedEvents",
            FlattenMessages(exception));
    }

    [Fact]
    public void EventStageBattlesRejectPublishedStagesFromAnotherRecoveredEventGroup()
    {
        using var invalidFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
                builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
                builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-10T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-08T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:PublishedStageIds:0", "5002101");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);
        Assert.Contains(
            "Events:Definitions published stage and episode IDs must belong to the configured event_group_id",
            FlattenMessages(exception));
    }

    [Fact]
    public void EventsRejectPublishedEpisodesFromAnotherRecoveredEventGroup()
    {
        using var invalidFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
                builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
                builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-10T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-08T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:PublishedEpisodeIds:0", "30030001");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);
        Assert.Contains(
            "Events:Definitions published stage and episode IDs must belong to the configured event_group_id",
            FlattenMessages(exception));
    }
    [Fact]
    public void FormalTierRejectsAnInjectedUnitPromotionOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Unit:EnablePromotion", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Unit must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void EventStageBattlesRejectUnclosedStagesFromTheSameRecoveredEventGroup()
    {
        using var invalidFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
                builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
                builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-10T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-08T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:PublishedStageIds:0", "5001106");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);
        Assert.Contains(
            "Events:Definitions published stage IDs must be closed by the event native-combat dependency ledger",
            FlattenMessages(exception));
    }

    [Fact]
    public void EventDefinitionsAllowAnEventOneStoryOnlyConfigurationWithoutPublishedStages()
    {
        using var configuredFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
                builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
                builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-10T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-08T00:00:00+08:00");
            });

        using var client = configuredFactory.CreateClient();

        Assert.NotNull(client);
    }

    [Theory]
    [InlineData(2, 201, "red-white-dedication", "StageAndConquest", true)]
    [InlineData(3, 303, "fallen-royal-twins", "StoryEvent", true)]
    [InlineData(4, 401, "archived-duplicate", "StoryEvent", false)]
    [InlineData(5, 501, "bell-guiding-light", "StoryEvent", true)]
    public void EventDefinitionsAllowRecoveredNonEventOneStageSets(
        int eventGroupId,
        int eventTopGroupId,
        string key,
        string template,
        bool enabled)
    {
        using var configuredFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", eventTopGroupId.ToString());
                builder.UseSetting("Events:Definitions:0:EventGroupId", eventGroupId.ToString());
                builder.UseSetting("Events:Definitions:0:Key", key);
                builder.UseSetting("Events:Definitions:0:Template", template);
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-10T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-08T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:Enabled", enabled ? "true" : "false");
                builder.UseSetting("Events:RecoveredCatalogFileName", LaunchEventStageCatalog.CandidateCatalogFileName);
                builder.UseSetting("Events:LaunchStageClosureFileName", LaunchEventStageCatalog.FileName);
                builder.ConfigureServices(services => services.AddOptions<EventOptions>()
                    .Configure<LaunchEventStageCatalog>((options, closure) =>
                    {
                        var definition = options.Definitions[0];
                        definition.PublishedStageIds.Clear();
                        definition.PublishedStageIds.AddRange(closure.Groups
                            .Single(group => group.EventGroupId == eventGroupId)
                            .Stages.Select(stage => stage.StageId));
                    }));
            });

        using var client = configuredFactory.CreateClient();

        Assert.NotNull(client);
    }

    [Fact]
    public void FormalTierRejectsAnInjectedUnitRankUpOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Unit:EnableRankUp", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Unit must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsAnInjectedUnitRankUpCaptureOverride()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Unit:EnableRankUpCapture", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Unit must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsANoncanonicalUnitSkillResponseProbe()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Unit:SkillLevelUpResponseProbe", "empty");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains(
            "Unit must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Theory]
    [InlineData("Diagnostic", "Restoration")]
    [InlineData("ReleaseCandidate", "ReleaseCandidate")]
    public async Task RecoveryTiersAllowQuestConfigurationAndReportEffectiveFlags(
        string runtimeTier,
        string environmentName)
    {
        using var diagnosticFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment(environmentName);
                builder.UseSetting("Runtime:Tier", runtimeTier);
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
                builder.UseSetting(
                    "Quest:EnableStarterSkillCompatibilityProjection",
                    "true");
                builder.UseSetting("Quest:EnableDecryptedRequestCapture", "true");
                builder.UseSetting("Unit:EnableDecryptedRequestCapture", "false");
                builder.UseSetting("Unit:EnableSkillLevelUp", "true");
            });
        using var client = diagnosticFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        var quest = body["quest"]!.AsObject();

        Assert.Equal(runtimeTier, body["runtime_tier"]!.GetValue<string>());
        Assert.Equal(environmentName, body["runtime_environment"]!.GetValue<string>());
        Assert.True(quest["publication_enabled"]!.GetValue<bool>());
        Assert.True(quest["battle_start_bridge_enabled"]!.GetValue<bool>());
        Assert.True(quest["battle_finish_bridge_enabled"]!.GetValue<bool>());
        Assert.True(quest["battle_settlement_enabled"]!.GetValue<bool>());
        Assert.True(quest["same_session_battle_repeat_enabled"]!.GetValue<bool>());
        Assert.True(
            quest["starter_skill_compatibility_projection_enabled"]!.GetValue<bool>());
        Assert.True(quest["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.True(body["unit"]!["skill_level_up_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["exp_item_use_enabled"]!.GetValue<bool>());
        Assert.False(
            body["profile"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.Equal(64, body["profile"]!["max_capture_artifacts"]!.GetValue<int>());
        Assert.Equal(
            [QuestOptions.FirstNormalStageId],
            quest["published_stage_ids"]!.AsArray().Select(node => node!.GetValue<int>()));
    }

    [Fact]
    public async Task ProductionAcceptsAnExplicitEmptyPublishedStageEnvironmentValue()
    {
        using var productionFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Quest:PublishedStageIds", string.Empty);
            });
        using var client = productionFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        Assert.Equal("Formal", body["runtime_tier"]!.GetValue<string>());
        Assert.Equal("Production", body["runtime_environment"]!.GetValue<string>());
        Assert.Empty(body["quest"]!["published_stage_ids"]!.AsArray());
        Assert.False(
            body["profile"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.Equal(64, body["profile"]!["max_capture_artifacts"]!.GetValue<int>());
    }

    [Fact]
    public void ProductionRejectsANonFormalRuntimeTier()
    {
        using var productionFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("Runtime:Tier", "Diagnostic");
            });

        var exception = Assert.ThrowsAny<Exception>(productionFactory.CreateClient);
        Assert.Contains(
            "Production requires Runtime:Tier=Formal",
            FlattenMessages(exception));
    }

    [Fact]
    public void ProductionRejectsANonFormalRuntimeTierBeforeStoreInitialization()
    {
        var playerStore = new TrackingPlayerStore();
        using var productionFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("Runtime:Tier", "Diagnostic");
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<IPlayerStore>();
                        services.AddSingleton<IPlayerStore>(playerStore);
                    });
            });

        var exception = Assert.ThrowsAny<Exception>(productionFactory.CreateClient);

        Assert.Contains(
            "Production requires Runtime:Tier=Formal",
            FlattenMessages(exception));
        Assert.Equal(0, playerStore.InitializeCalls);
    }

    [Fact]
    public void FormalQuestConfigurationFailsBeforeStoreInitialization()
    {
        var playerStore = new TrackingPlayerStore();
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<IPlayerStore>();
                        services.AddSingleton<IPlayerStore>(playerStore);
                    });
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);

        Assert.Contains(
            "Quest must remain fully fail-closed",
            FlattenMessages(exception));
        Assert.Equal(0, playerStore.InitializeCalls);
    }

    [Fact]
    public void FormalRuntimeRejectsInjectedSecondNormalPracticeBeforeStoreInitialization()
    {
        var playerStore = new TrackingPlayerStore();
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableSecondNormalPractice", "true");
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<IPlayerStore>();
                        services.AddSingleton<IPlayerStore>(playerStore);
                    });
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);

        Assert.Contains(
            "EnableSecondNormalPractice is allowed only",
            FlattenMessages(exception));
        Assert.Equal(0, playerStore.InitializeCalls);
    }

    [Theory]
    [InlineData("Diagnostic", "Restoration")]
    [InlineData("Formal", "Development")]
    public void SecondNormalSettlementIsAllowedOnlyForReleaseCandidate(
        string runtimeTier,
        string environmentName)
    {
        var playerStore = new TrackingPlayerStore();
        using var factoryWithSecondNormalSettlement = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment(environmentName);
                builder.UseSetting("Runtime:Tier", runtimeTier);
                ConfigureSecondNormalSettlementDependencies(builder);
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<IPlayerStore>();
                        services.AddSingleton<IPlayerStore>(playerStore);
                    });
            });

        var exception = Assert.ThrowsAny<Exception>(factoryWithSecondNormalSettlement.CreateClient);

        Assert.Contains(
            "EnableSecondNormalSettlement is allowed only",
            FlattenMessages(exception));
        Assert.Equal(0, playerStore.InitializeCalls);
    }

    [Theory]
    [InlineData("practice")]
    [InlineData("settlement")]
    [InlineData("repeat")]
    public void ReleaseCandidateSecondNormalSettlementRequiresEveryDependency(string omittedDependency)
    {
        using var invalidFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("ReleaseCandidate");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                if (omittedDependency != "practice")
                {
                    builder.UseSetting("Quest:EnableSecondNormalPractice", "true");
                }

                if (omittedDependency != "settlement")
                {
                    builder.UseSetting("Quest:EnableBattleSettlement", "true");
                }

                if (omittedDependency != "repeat")
                {
                    builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
                }

                builder.UseSetting("Quest:EnableSecondNormalSettlement", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);
        Assert.Contains("EnableSecondNormalSettlement requires", FlattenMessages(exception));
    }

    [Fact]
    public async Task ReleaseCandidateAllowsSecondNormalSettlementAndReportsItsEffectiveFlag()
    {
        using var releaseCandidateFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("ReleaseCandidate");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                ConfigureSecondNormalSettlementDependencies(builder);
            });
        using var client = releaseCandidateFactory.CreateClient();

        var health = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        var quest = health["quest"]!.AsObject();

        Assert.Equal("ReleaseCandidate", health["runtime_tier"]!.GetValue<string>());
        Assert.True(quest["second_normal_practice_enabled"]!.GetValue<bool>());
        Assert.True(quest["battle_settlement_enabled"]!.GetValue<bool>());
        Assert.True(quest["same_session_battle_repeat_enabled"]!.GetValue<bool>());
        Assert.True(quest["second_normal_settlement_enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void FormalProfileConfigurationFailsBeforeStoreInitialization()
    {
        var playerStore = new TrackingPlayerStore();
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Profile:EnableDecryptedRequestCapture", "true");
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<IPlayerStore>();
                        services.AddSingleton<IPlayerStore>(playerStore);
                    });
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);

        Assert.Contains(
            "Profile must remain fully fail-closed",
            FlattenMessages(exception));
        Assert.Equal(0, playerStore.InitializeCalls);
    }

    [Fact]
    public void FormalFailClosedPredicateCoversEveryQuestCapability()
    {
        Assert.True(new QuestOptions().IsFormalFailClosed());

        var enabledProperties = new Func<QuestOptions>[]
        {
            () => new QuestOptions { EnablePublishedStages = true },
            () => new QuestOptions { PublishedStageIds = [QuestOptions.FirstNormalStageId] },
            () => new QuestOptions { EnableBattleStartBridge = true },
            () => new QuestOptions { EnableBattleFinishBridge = true },
            () => new QuestOptions { EnableSecondNormalPractice = true },
            () => new QuestOptions { EnableSecondNormalSettlement = true },
            () => new QuestOptions { EnableBattleSettlement = true },
            () => new QuestOptions { EnableSameSessionBattleRepeat = true },
            () => new QuestOptions
            {
                EnableStarterSkillCompatibilityProjection = true
            },
            () => new QuestOptions { EnableDecryptedRequestCapture = true }
        };

        foreach (var createOptions in enabledProperties)
        {
            Assert.False(createOptions().IsFormalFailClosed());
        }

        Assert.True(new UnitOptions().IsFormalFailClosed());
        Assert.False(
            new UnitOptions().IsFormalFailClosed(
                CompatibilityPlayerRankPolicy.ExpCaptureProjectionRank));
        Assert.False(new UnitOptions { EnableDecryptedRequestCapture = true }.IsFormalFailClosed());
        Assert.False(new UnitOptions { EnableSkillLevelUp = true }.IsFormalFailClosed());
        Assert.False(new UnitOptions { EnableExpItemUse = true }.IsFormalFailClosed());
        Assert.False(new UnitOptions { EnableRankUp = true }.IsFormalFailClosed());
        Assert.False(new UnitOptions { EnableRankUpCapture = true }.IsFormalFailClosed());
        Assert.False(new UnitOptions { EnablePromotionCapture = true }.IsFormalFailClosed());
        Assert.False(new UnitOptions { EnablePromotion = true }.IsFormalFailClosed());
        Assert.False(
            new UnitOptions { EnableRankUpCaptureUiProjection = true }.IsFormalFailClosed());
        Assert.False(
            new UnitOptions { SkillLevelUpResponseProbe = "status_only" }.IsFormalFailClosed());
        Assert.True(new ProfileOptions().IsFormalFailClosed());
        Assert.False(
            new ProfileOptions
            {
                EnableDecryptedRequestCapture = true
            }.IsFormalFailClosed());
        Assert.False(
            new ProfileOptions
            {
                EnableProfileSettingPersistence = true
            }.IsFormalFailClosed());
    }

    [Fact]
    public async Task ProfileCaptureIsReportedOnlyByAReleaseCandidateRuntime()
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Profile:EnableDecryptedRequestCapture", "true");
                builder.UseSetting("Profile:ContinueAfterProfileSettingCapture", "true");
                builder.UseSetting("Profile:EnableCommentPersistence", "true");
                builder.UseSetting("Profile:MaxCommentTextElements", "8");
                builder.UseSetting("Profile:MaxCaptureArtifacts", "8");
            });
        using var client = recoveryFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        Assert.Equal("ReleaseCandidate", body["runtime_tier"]!.GetValue<string>());
        Assert.True(
            body["profile"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.True(
            body["profile"]!["continue_after_profile_setting_capture_enabled"]!
                .GetValue<bool>());
        Assert.True(
            body["profile"]!["comment_persistence_enabled"]!.GetValue<bool>());
        Assert.False(
            body["profile"]!["profile_setting_persistence_enabled"]!.GetValue<bool>());
        Assert.Equal(8, body["profile"]!["max_comment_text_elements"]!.GetValue<int>());
        Assert.Equal(
            0,
            body["profile"]!["max_profile_speaker_text_elements"]!.GetValue<int>());
        Assert.Equal(
            0,
            body["profile"]!["max_profile_comment_text_elements"]!.GetValue<int>());
        Assert.Equal(8, body["profile"]!["max_capture_artifacts"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("ReleaseCandidate")]
    [InlineData("PublicBeta")]
    public async Task ProfileSettingPersistenceIsReportedBySupportedRuntime(string tier)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", tier);
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("Profile:EnableProfileSettingPersistence", "true");
                builder.UseSetting("Profile:MaxProfileSpeakerTextElements", "27");
                builder.UseSetting("Profile:MaxProfileCommentTextElements", "81");
            });
        using var client = recoveryFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        Assert.True(
            body["profile"]!["profile_setting_persistence_enabled"]!.GetValue<bool>());
        Assert.Equal(
            27,
            body["profile"]!["max_profile_speaker_text_elements"]!.GetValue<int>());
        Assert.Equal(
            81,
            body["profile"]!["max_profile_comment_text_elements"]!.GetValue<int>());
        Assert.False(
            body["profile"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.False(body["profile"]!["comment_persistence_enabled"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("Formal")]
    [InlineData("Diagnostic")]
    public void ProfileSettingPersistenceIsRejectedOutsideReleaseCandidate(string tier)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", tier);
                builder.UseSetting("Profile:EnableProfileSettingPersistence", "true");
                builder.UseSetting("Profile:MaxProfileSpeakerTextElements", "27");
                builder.UseSetting("Profile:MaxProfileCommentTextElements", "81");
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains(
            "Profile:EnableProfileSettingPersistence is allowed only when Runtime:Tier=ReleaseCandidate or PublicBeta",
            FlattenMessages(exception));
    }

    [Theory]
    [InlineData(0, 81)]
    [InlineData(65, 81)]
    [InlineData(27, 0)]
    [InlineData(27, 257)]
    public void ProfileSettingPersistenceRejectsUnsafeTextLimits(
        int speakerLimit,
        int commentLimit)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Profile:EnableProfileSettingPersistence", "true");
                builder.UseSetting(
                    "Profile:MaxProfileSpeakerTextElements",
                    speakerLimit.ToString());
                builder.UseSetting(
                    "Profile:MaxProfileCommentTextElements",
                    commentLimit.ToString());
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains("MaxProfile", FlattenMessages(exception));
    }

    [Fact]
    public void ProfileSettingPersistenceRejectsConcurrentCaptureMode()
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Profile:EnableProfileSettingPersistence", "true");
                builder.UseSetting("Profile:MaxProfileSpeakerTextElements", "27");
                builder.UseSetting("Profile:MaxProfileCommentTextElements", "81");
                builder.UseSetting("Profile:EnableDecryptedRequestCapture", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains(
            "Profile-setting persistence must be isolated",
            FlattenMessages(exception));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(257)]
    public void ProfileCaptureRejectsAnUnsafeArtifactQuota(int maxArtifacts)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Profile:MaxCaptureArtifacts", maxArtifacts.ToString());
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains("MaxCaptureArtifacts", FlattenMessages(exception));
    }

    [Theory]
    [InlineData("Diagnostic", false, false, false)]
    [InlineData("ReleaseCandidate", true, false, false)]
    [InlineData("ReleaseCandidate", false, true, false)]
    [InlineData("ReleaseCandidate", false, false, true)]
    public void RankUpCaptureRequiresAnIsolatedReleaseCandidateRuntime(
        string runtimeTier,
        bool enableCapture,
        bool enableSkillLevelUp,
        bool enableExpItemUse)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", runtimeTier);
                builder.UseSetting("Unit:EnableRankUpCapture", "true");
                builder.UseSetting(
                    "Unit:EnableDecryptedRequestCapture",
                    enableCapture.ToString());
                builder.UseSetting(
                    "Unit:EnableSkillLevelUp",
                    enableSkillLevelUp.ToString());
                builder.UseSetting(
                    "Unit:EnableExpItemUse",
                    enableExpItemUse.ToString());
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains("EnableRankUpCapture", FlattenMessages(exception));
    }

    [Fact]
    public async Task RankUpCaptureIsReportedOnlyByAnIsolatedReleaseCandidateRuntime()
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Unit:EnableRankUpCapture", "true");
                builder.UseSetting("Unit:EnableRankUpCaptureUiProjection", "true");
                builder.UseSetting("Unit:EnableDecryptedRequestCapture", "false");
                builder.UseSetting("Unit:EnableSkillLevelUp", "false");
                builder.UseSetting("Unit:EnableExpItemUse", "false");
            });
        using var client = recoveryFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        Assert.Equal("ReleaseCandidate", body["runtime_tier"]!.GetValue<string>());
        Assert.True(body["unit"]!["rank_up_capture_enabled"]!.GetValue<bool>());
        Assert.True(
            body["unit"]!["rank_up_capture_ui_projection_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["skill_level_up_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["exp_item_use_enabled"]!.GetValue<bool>());
    }

    [Theory]
    [InlineData("Diagnostic", false, false, false)]
    [InlineData("ReleaseCandidate", true, false, false)]
    [InlineData("ReleaseCandidate", false, true, false)]
    [InlineData("ReleaseCandidate", false, false, true)]
    public void PromotionRejectsUnsupportedTierOrCaptureGates(
        string runtimeTier,
        bool enableCapture,
        bool enableRankUpCapture,
        bool enablePromotionCapture)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", runtimeTier);
                builder.UseSetting("Unit:EnablePromotion", "true");
                builder.UseSetting(
                    "Unit:EnableDecryptedRequestCapture",
                    enableCapture.ToString());
                builder.UseSetting(
                    "Unit:EnableSkillLevelUp",
                    "true");
                builder.UseSetting(
                    "Unit:EnableExpItemUse",
                    "true");
                builder.UseSetting("Unit:EnableRankUp", "true");
                builder.UseSetting(
                    "Unit:EnableRankUpCapture",
                    enableRankUpCapture.ToString());
                builder.UseSetting(
                    "Unit:EnablePromotionCapture",
                    enablePromotionCapture.ToString());
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains("Unit:EnablePromotion", FlattenMessages(exception));
    }

    [Fact]
    public async Task UnitMutationFlowsCanCoexistWithoutCaptureInReleaseCandidate()
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Unit:EnableSkillLevelUp", "true");
                builder.UseSetting("Unit:EnableExpItemUse", "true");
                builder.UseSetting("Unit:EnableRankUp", "true");
                builder.UseSetting("Unit:EnablePromotion", "true");
                builder.UseSetting("Unit:EnableDecryptedRequestCapture", "false");
                builder.UseSetting("Unit:EnableRankUpCapture", "false");
                builder.UseSetting("Unit:EnableRankUpCaptureUiProjection", "false");
                builder.UseSetting("Unit:EnablePromotionCapture", "false");
            });
        using var client = recoveryFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        Assert.Equal("ReleaseCandidate", body["runtime_tier"]!.GetValue<string>());
        Assert.True(body["unit"]!["skill_level_up_enabled"]!.GetValue<bool>());
        Assert.True(body["unit"]!["exp_item_use_enabled"]!.GetValue<bool>());
        Assert.True(body["unit"]!["rank_up_enabled"]!.GetValue<bool>());
        Assert.True(body["unit"]!["promotion_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["promotion_capture_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.False(body["unit"]!["rank_up_capture_enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void RankUpCaptureUiProjectionRequiresTheCaptureOnlyGate()
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Unit:EnableRankUpCapture", "false");
                builder.UseSetting("Unit:EnableRankUpCaptureUiProjection", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains(
            "EnableRankUpCaptureUiProjection",
            FlattenMessages(exception));
    }

    [Theory]
    [InlineData("Diagnostic", false, "EnableExpItemUse")]
    [InlineData("ReleaseCandidate", true, "EnableDecryptedRequestCapture")]
    public void ExpItemUseRejectsUnsupportedTierOrCaptureMode(
        string runtimeTier,
        bool enableCapture,
        string expectedError)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", runtimeTier);
                builder.UseSetting("Unit:EnableExpItemUse", "true");
                builder.UseSetting(
                    "Unit:EnableDecryptedRequestCapture",
                    enableCapture.ToString());
                builder.UseSetting(
                    "Unit:EnableSkillLevelUp",
                    "true");
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains(expectedError, FlattenMessages(exception));
    }

    [Theory]
    [InlineData("Diagnostic", true, false, false)]
    [InlineData("ReleaseCandidate", false, false, false)]
    [InlineData("ReleaseCandidate", true, true, false)]
    [InlineData("ReleaseCandidate", true, false, true)]
    public void RankTwoProjectionRequiresReleaseCandidateAndExactlyOneCaptureOrExpUseGate(
        string runtimeTier,
        bool enableCapture,
        bool enableSkillLevelUp,
        bool enableExpItemUse)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", runtimeTier);
                builder.UseSetting(
                    "LostFlag:CompatibilityPlayerRank",
                    CompatibilityPlayerRankPolicy.ExpCaptureProjectionRank.ToString());
                builder.UseSetting(
                    "Unit:EnableDecryptedRequestCapture",
                    enableCapture.ToString());
                builder.UseSetting(
                    "Unit:EnableSkillLevelUp",
                    enableSkillLevelUp.ToString());
                builder.UseSetting(
                    "Unit:EnableExpItemUse",
                    enableExpItemUse.ToString());
            });

        var exception = Assert.ThrowsAny<Exception>(recoveryFactory.CreateClient);
        Assert.Contains("CompatibilityPlayerRank=2", FlattenMessages(exception));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RankTwoProjectionIsAcceptedOnlyForReleaseCandidateWithExactlyOneCaptureOrExpUseGate(
        bool enableCapture,
        bool enableExpItemUse)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting(
                    "LostFlag:CompatibilityPlayerRank",
                    CompatibilityPlayerRankPolicy.ExpCaptureProjectionRank.ToString());
                builder.UseSetting("Unit:EnableDecryptedRequestCapture", enableCapture.ToString());
                builder.UseSetting("Unit:EnableSkillLevelUp", "false");
                builder.UseSetting("Unit:EnableExpItemUse", enableExpItemUse.ToString());
            });
        using var client = recoveryFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        Assert.Equal(
            CompatibilityPlayerRankPolicy.ExpCaptureProjectionRank,
            body["compatibility_player_rank"]!.GetValue<int>());
        Assert.Equal(
            enableCapture,
            body["unit"]!["decrypted_request_capture_enabled"]!.GetValue<bool>());
        Assert.Equal(
            enableExpItemUse,
            body["unit"]!["exp_item_use_enabled"]!.GetValue<bool>());
    }

    [Fact]
    public void FormalRuntimeRejectsDiagnosticCompatibilityPlayerRank()
    {
        using var formalFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("LostFlag:CompatibilityPlayerRank", "2");
            });

        var exception = Assert.ThrowsAny<Exception>(formalFactory.CreateClient);
        Assert.Contains("CompatibilityPlayerRank", FlattenMessages(exception));
    }

    private static void ConfigureSecondNormalSettlementDependencies(IWebHostBuilder builder)
    {
        builder.UseSetting("Quest:EnablePublishedStages", "true");
        builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
        builder.UseSetting("Quest:EnableBattleStartBridge", "true");
        builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
        builder.UseSetting("Quest:EnableSecondNormalPractice", "true");
        builder.UseSetting("Quest:EnableBattleSettlement", "true");
        builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
        builder.UseSetting("Quest:EnableSecondNormalSettlement", "true");
    }

    private static string FlattenMessages(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join("\n", messages);
    }

    private sealed class TrackingPlayerStore : IPlayerStore
    {
        public int InitializeCalls { get; private set; }

        public string ProviderName => "Tracking";

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            InitializeCalls++;
            return Task.CompletedTask;
        }

        public Task<PlayerRecord> GetOrCreatePendingAsync(
            string deviceUuid,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> GetByDeviceUuidAsync(
            string deviceUuid,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> GetByUserIdAsync(
            long userId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string?> GetUserNameAsync(
            long userId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> GetAuthorizedAsync(
            long userId,
            string accessToken,
            string sessionId,
            bool requireSessionId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> MarkCreatedAsync(
            long userId,
            string accessToken,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord> LoginAsync(
            long userId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> RevokeGameSessionAsync(
            long userId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> AdvanceIntroductionCheckpointAsync(
            long userId,
            string accessToken,
            int checkpoint,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> SetUserNameAsync(
            long userId,
            string accessToken,
            string sessionId,
            string userName,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> SetUserCommentAsync(
            long userId,
            string accessToken,
            string sessionId,
            string userComment,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> SetProfileSettingAsync(
            long userId,
            string accessToken,
            string sessionId,
            PlayerProfileSettingRecord profileSetting,
            CancellationToken cancellationToken,
            int clientVersion = 0) =>
            throw new NotSupportedException();

        public Task<TutorialGachaCompletion> CompleteTutorialGachaAsync(
            long userId,
            string accessToken,
            string sessionId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> ReplaceCheckedFunctionIdsAsync(
            long userId,
            string accessToken,
            string sessionId,
            IReadOnlyCollection<int> functionIds,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> SetFavoriteUnitAsync(
            long userId,
            string accessToken,
            string sessionId,
            int unitId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> SetUnitViewPromotionAsync(
            long userId,
            string accessToken,
            string sessionId,
            int unitId,
            bool isViewPromotion,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> SetHomeBackgroundAsync(
            long userId,
            string accessToken,
            string sessionId,
            int itemId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> SetHomeBgmAsync(
            long userId,
            string accessToken,
            string sessionId,
            int itemId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<PlayerRecord?> ReplaceNormalDecksAsync(
            long userId,
            string accessToken,
            string sessionId,
            IReadOnlyList<PlayerDeckRecord> decks,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
