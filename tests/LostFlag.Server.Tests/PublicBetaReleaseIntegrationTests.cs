using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PublicBetaReleaseIntegrationTests : IDisposable
{
    private const string EventStage5ReleaseId =
        "lf-p9e-zh-Hans-v1-r9-v31-event1-stage5-release";

    private readonly string root = Path.Combine(
        Path.GetTempPath(),
        "lost-flag-public-beta-tests",
        Guid.NewGuid().ToString("N"));

    [Fact]
    public void PublicBetaProfileRequiresPostgresStorage()
    {
        var projectRoot = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(
            projectRoot,
            "src",
            "LostFlag.Server",
            "appsettings.PublicBeta.json")))!.AsObject();

        Assert.Equal("Postgres", settings["Storage"]!["Provider"]!.GetValue<string>());
        Assert.True(settings["PublicBeta"]!["EventShopEnabled"]!.GetValue<bool>());
        Assert.False(settings["Events"]!["EnableStaticDefinitionFallback"]!.GetValue<bool>());
        Assert.True(settings["Gacha"]!["EnablePublishedNormalGacha"]!.GetValue<bool>());
        Assert.Equal(
            GachaOptions.AlphaRevision,
            settings["Gacha"]!["PublishedAlphaRevision"]!.GetValue<string>());
        Assert.True(settings["Unit"]!["EnableSkillLevelUp"]!.GetValue<bool>());
        Assert.True(settings["Unit"]!["EnableExpItemUse"]!.GetValue<bool>());
        Assert.True(settings["Unit"]!["EnableRankUp"]!.GetValue<bool>());
        Assert.True(settings["Unit"]!["EnablePromotion"]!.GetValue<bool>());

        var resources = settings["Resources"]!.AsObject();
        Assert.True(resources["RequireNativeCombatClosure"]!.GetValue<bool>());
        Assert.Equal(
            "Content/localized-resources/zh-Hans/lf-p9e-zh-Hans-v1",
            resources["OverrideContentRoot"]!.GetValue<string>());
        Assert.Equal(
            "Content/localized-resources/zh-Hans/lf-p9e-zh-Hans-v1/resource-overrides.json",
            resources["OverrideSnapshotPath"]!.GetValue<string>());

        var contentRoot = Path.Combine(projectRoot, "src", "LostFlag.Server", "Content");
        var release = JsonNode.Parse(File.ReadAllText(Path.Combine(
            contentRoot,
            "release-manifest.json")))!.AsObject();
        var overrides = JsonNode.Parse(File.ReadAllText(Path.Combine(
            contentRoot,
            "localized-resources",
            "zh-Hans",
            "lf-p9e-zh-Hans-v1",
            "resource-overrides.json")))!.AsObject();
        Assert.Equal(701, release["resource_override_package_count"]!.GetValue<int>());
        Assert.Equal(701, overrides["packages"]!.AsArray().Count);
        Assert.DoesNotContain(
            overrides["packages"]!.AsArray(),
            package => package!["file_name"]!.GetValue<string>() is
                "StoryData/30010010/direction" or
                "StoryData/30010011/direction" or
                "StoryData/30010012/direction" or
                "StoryData/30010013/direction" or
                "StoryData/30010014/direction");

        var eventEvidence = JsonNode.Parse(File.ReadAllText(Path.Combine(
            contentRoot,
            Event1StageSixToTenEvidenceCatalog.PhysicalFileName)))!.AsObject();
        var eventPackageNames = eventEvidence["shared_packages"]!.AsArray()
            .Concat(eventEvidence["direct_packages"]!.AsArray())
            .Select(package => package!["file_name"]!.GetValue<string>())
            .ToHashSet(StringComparer.Ordinal);
        var localizedEventPackages = overrides["packages"]!.AsArray()
            .Select(package => package!["file_name"]!.GetValue<string>())
            .Where(eventPackageNames.Contains)
            .Order(StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(
            [
                "enemies",
                "prologue_performances",
                "skill_steps",
                "skills",
                "stage_missions",
                "stages",
                "units"
            ],
            localizedEventPackages);
    }

    [Fact]
    public void ActivityPreviewProfileKeepsEveryRecoveredEventStoryOnlyUntilPublished()
    {
        var projectRoot = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(
            projectRoot,
            "src",
            "LostFlag.Server",
            "appsettings.LfP6ActivitiesPreview.json")))!.AsObject();

        var definitions = settings["Events"]!["Definitions"]!.AsArray()
            .Select(definition => definition!.AsObject())
            .ToArray();
        var eventOne = definitions.Single(definition =>
            definition["EventGroupId"]!.GetValue<int>() == 1);

        Assert.Empty(eventOne["PublishedStageIds"]!.AsArray());
        Assert.Empty(eventOne["PublishedEpisodeIds"]!.AsArray());
        Assert.All(
            definitions,
            definition => Assert.Empty(definition["PublishedStageIds"]!.AsArray()));
    }

    [Fact]
    public void PublicBetaProfileSelectsOnlyTheFirstFiveEventStages()
    {
        var projectRoot = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var settings = JsonNode.Parse(File.ReadAllText(Path.Combine(
            projectRoot,
            "src",
            "LostFlag.Server",
            "appsettings.PublicBeta.json")))!.AsObject();

        var events = settings["Events"]!.AsObject();
        var definition = Assert.Single(events["Definitions"]!.AsArray())!.AsObject();
        Assert.Equal(101, definition["EventTopGroupId"]!.GetValue<int>());
        Assert.Equal(1, definition["EventGroupId"]!.GetValue<int>());
        Assert.Equal("sword-slave-light", definition["Key"]!.GetValue<string>());
        Assert.Equal(
            [5001101, 5001102, 5001103, 5001104, 5001105],
            definition["PublishedStageIds"]!.AsArray()
                .Select(value => value!.GetValue<int>()));
        var recoveredEvents = RecoveredEventCatalog.LoadFromContentRoot(Path.Combine(
            projectRoot,
            "src",
            "LostFlag.Server",
            "Content"));
        var nativeCombatDependencies = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            Path.Combine(projectRoot, "src", "LostFlag.Server"),
            recoveredEvents);
        Assert.Equal(
            nativeCombatDependencies.RuntimePublishedStageIds.Order(),
            definition["PublishedStageIds"]!.AsArray()
                .Select(value => value!.GetValue<int>())
                .Order());
        Assert.Equal(
            [300001, 300002, 300003],
            definition["PublishedExhibitionStageIds"]!.AsArray()
                .Select(value => value!.GetValue<int>()));
        Assert.Equal(
            Enumerable.Range(30010001, 9),
            definition["PublishedEpisodeIds"]!.AsArray()
                .Select(value => value!.GetValue<int>()));

        var manifest = JsonNode.Parse(File.ReadAllText(Path.Combine(
            projectRoot,
            "src",
            "LostFlag.Server",
            "Content",
            "release-manifest.json")))!.AsObject();
        Assert.Equal(
            EventStage5ReleaseId,
            manifest["release_id"]!.GetValue<string>());

        Assert.False(events["EnableStaticDefinitionFallback"]!.GetValue<bool>());
        Assert.True(settings["PublicBeta"]!["RequirePublishedContentRelease"]!.GetValue<bool>());

    }

    [Fact]
    public void PublicBetaRuntimeTierLoadsArchiveSettingsWithoutOpeningFormalDefaults()
    {
        const string testConnectionString = "Host=test;Database=lostflag";
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("Runtime:Tier", "PublicBeta");
                builder.UseSetting("Storage:Provider", "InMemory");
                builder.UseSetting("ConnectionStrings:LostFlag", testConnectionString);
                builder.UseSetting("Gacha:EnablePublishedNormalGacha", "false");
                builder.UseSetting("Localization:Enabled", "false");
                builder.UseSetting("Resources:OverrideContentRoot", "");
                builder.UseSetting("Resources:OverrideSnapshotPath", "");
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
            });

        var runtimeOptions = publicBetaFactory.Services
            .GetRequiredService<IOptions<RuntimeOptions>>()
            .Value;
        var storyOptions = publicBetaFactory.Services
            .GetRequiredService<IOptions<StoryOptions>>()
            .Value;
        var expeditionOptions = publicBetaFactory.Services
            .GetRequiredService<IOptions<ExpeditionOptions>>()
            .Value;
        var configuration = publicBetaFactory.Services
            .GetRequiredService<IConfiguration>();

        Assert.Equal(RuntimeTier.PublicBeta, runtimeOptions.Tier);
        Assert.Equal(testConnectionString, configuration.GetConnectionString("LostFlag"));
        Assert.True(storyOptions.EnableEventStoryArchive);
        Assert.True(storyOptions.EnableDirectEventStoryArchiveViewing);
        Assert.True(storyOptions.EnableAllEventStoryArchiveViewing);
        Assert.Equal(44, storyOptions.PublishedEventArchiveChapterIds.Count);
        Assert.True(expeditionOptions.EnablePermanentBeforeExpeditionProjection);
        Assert.True(expeditionOptions.EnablePermanentExpeditionLifecycle);

        using var formalFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Production");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Storage:Provider", "InMemory");
            });
        var formalStoryOptions = formalFactory.Services
            .GetRequiredService<IOptions<StoryOptions>>()
            .Value;
        var formalExpeditionOptions = formalFactory.Services
            .GetRequiredService<IOptions<ExpeditionOptions>>()
            .Value;

        Assert.False(formalStoryOptions.EnableEventStoryArchive);
        Assert.False(formalStoryOptions.EnableDirectEventStoryArchiveViewing);
        Assert.False(formalStoryOptions.EnableAllEventStoryArchiveViewing);
        Assert.Empty(formalStoryOptions.PublishedEventArchiveChapterIds);
        Assert.False(formalExpeditionOptions.EnablePermanentBeforeExpeditionProjection);
        Assert.False(formalExpeditionOptions.EnablePermanentExpeditionLifecycle);
    }

    [Fact]
    public async Task ProductionPublicBetaManifestControlPlaneStartsWhenResourceClosureIsDisabled()
    {
        var manifestPath = WriteManifest();
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder => ConfigurePublicBeta(builder, manifestPath));
        using var client = publicBetaFactory.CreateClient();

        using var response = await client.GetAsync("/readiness");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ready", body["status"]!.GetValue<string>());
        Assert.Equal("lf-p9-test", body["release_id"]!.GetValue<string>());
        Assert.True(body["manifest_loaded"]!.GetValue<bool>());
        Assert.True(body["release_registry_initialized"]!.GetValue<bool>());

        var health = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        var release = health["release"]!.AsObject();
        Assert.Equal("1.0.0", release["product_version"]!.GetValue<string>());
        Assert.Equal("7.4.0", release["client_version"]!.GetValue<string>());
        Assert.Equal("test-client-v1", release["client_revision"]!.GetValue<string>());
        Assert.Equal("test-master-v1", release["master_revision"]!.GetValue<string>());
        Assert.Equal("1", release["resource_version"]!.GetValue<string>());
        Assert.Equal(
            "test-resources-v1",
            release["resource_revision"]!.GetValue<string>());
        Assert.Equal("lf-p9e-zh-Hans-v1", release["translation_revision"]!.GetValue<string>());
    }

    [Fact]
    public async Task ProductionPublicBetaReportsPartialLocalizationWithoutClaimingCompletion()
    {
        const string revision = "lf-p9e-zh-Hans-20260816-r2";
        var manifestPath = WriteManifest(revision);
        var projectRoot = Path.GetFullPath(
            Path.Combine(AppContext.BaseDirectory, "../../../../.."));
        var localizationRoot = Path.Combine(
            projectRoot,
            "src",
            "LostFlag.Server",
            "Content",
            "translations");
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                ConfigurePublicBeta(builder, manifestPath, revision);
                builder.UseSetting("Localization:Enabled", "true");
                builder.UseSetting("Localization:Locale", "zh-Hans");
                builder.UseSetting("Localization:Revision", revision);
                builder.UseSetting("Localization:ContentRoot", localizationRoot);
            });
        using var client = publicBetaFactory.CreateClient();

        var body = JsonNode.Parse(await client.GetStringAsync("/health"))!.AsObject();
        var localization = body["localization"]!.AsObject();

        Assert.True(localization["loaded"]!.GetValue<bool>());
        Assert.Equal(revision, localization["revision"]!.GetValue<string>());
        Assert.Equal(47050, localization["stored_entries"]!.GetValue<int>());
        Assert.Equal(45771, localization["client_applied_entries"]!.GetValue<int>());
        Assert.Equal(
            "partially_client_applied",
            localization["application_state"]!.GetValue<string>());
        Assert.Equal(43051, localization["by_source_type"]!["Master"]!.GetValue<int>());
        Assert.Equal(2279, localization["by_source_type"]!["StoryData"]!.GetValue<int>());
        Assert.Equal(1720, localization["by_source_type"]!["客户端字面量"]!.GetValue<int>());

        using var readiness = await client.GetAsync("/readiness");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readiness.StatusCode);
    }

    [Fact]
    public async Task PublicBetaReadinessFailsWhenManifestIsMissing()
    {
        Directory.CreateDirectory(root);
        var missingPath = Path.Combine(root, "missing-release-manifest.json");
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder => ConfigurePublicBeta(builder, missingPath));
        using var client = publicBetaFactory.CreateClient();

        using var response = await client.GetAsync("/readiness");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("not_ready", body["status"]!.GetValue<string>());
        Assert.False(body["manifest_loaded"]!.GetValue<bool>());
        Assert.Contains(
            "was not found",
            body["manifest_error"]!.GetValue<string>(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublicBetaReadinessFailsWhenManifestVersionChainDrifts()
    {
        var manifestPath = WriteManifest();
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["resource_version"] = "9005";
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder => ConfigurePublicBeta(builder, manifestPath));
        using var client = publicBetaFactory.CreateClient();

        using var response = await client.GetAsync("/readiness");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(body["manifest_loaded"]!.GetValue<bool>());
        Assert.Contains(
            "version chain",
            body["manifest_error"]!.GetValue<string>(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublicBetaReadinessFailsWithoutSemanticContentRevisions()
    {
        var manifestPath = WriteManifest();
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest.Remove("master_revision");
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder => ConfigurePublicBeta(builder, manifestPath));
        using var client = publicBetaFactory.CreateClient();

        using var response = await client.GetAsync("/readiness");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(body["manifest_loaded"]!.GetValue<bool>());
        Assert.Contains(
            "required version fields",
            body["manifest_error"]!.GetValue<string>(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublicBetaReadinessFailsWhenClientRevisionAliasesConflict()
    {
        var manifestPath = WriteManifest();
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["client_patch_revision"] = "different-client-revision";
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder => ConfigurePublicBeta(builder, manifestPath));
        using var client = publicBetaFactory.CreateClient();

        using var response = await client.GetAsync("/readiness");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(body["manifest_loaded"]!.GetValue<bool>());
        Assert.Contains(
            "required version fields",
            body["manifest_error"]!.GetValue<string>(),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PublicBetaReadinessAcceptsLegacyClientPatchRevisionAlias()
    {
        var manifestPath = WriteManifest();
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["client_patch_revision"] = manifest["client_revision"]!.GetValue<string>();
        manifest.Remove("client_revision");
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        using var baseFactory = new LostFlagFactory();
        using var publicBetaFactory = baseFactory.WithWebHostBuilder(
            builder => ConfigurePublicBeta(builder, manifestPath));
        using var client = publicBetaFactory.CreateClient();

        using var response = await client.GetAsync("/readiness");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(body["manifest_loaded"]!.GetValue<bool>());
        Assert.Equal(
            "test-client-v1",
            body["client_revision"]!.GetValue<string>());
    }

    [Fact]
    public void PublicBetaRejectsProtocolClientVersionDrift()
    {
        var manifestPath = WriteManifest();
        using var baseFactory = new LostFlagFactory();
        using var invalidFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                ConfigurePublicBeta(builder, manifestPath);
                builder.UseSetting("LostFlag:AppVersion", "7.4.1");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);

        Assert.Contains(
            "PublicBeta client/resource versions must match LostFlag protocol versions",
            FlattenMessages(exception));
    }

    [Fact]
    public void PublicBetaRejectsProtocolResourceVersionDrift()
    {
        var manifestPath = WriteManifest();
        using var baseFactory = new LostFlagFactory();
        using var invalidFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                ConfigurePublicBeta(builder, manifestPath);
                builder.UseSetting("LostFlag:ResourceVersion", "9005");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);

        Assert.Contains(
            "PublicBeta client/resource versions must match LostFlag protocol versions",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsPublicBetaFeaturesBeforeStartup()
    {
        using var baseFactory = new LostFlagFactory();
        using var invalidFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("PublicBeta:Enabled", "true");
                builder.UseSetting("PublicBeta:ReleaseManifestPath", WriteManifest());
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);

        Assert.Contains(
            "PublicBeta options are allowed only when Runtime:Tier=PublicBeta",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsLocalizationOverlay()
    {
        using var baseFactory = new LostFlagFactory();
        using var invalidFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Localization:Enabled", "true");
                builder.UseSetting("Localization:Locale", "zh-Hans");
                builder.UseSetting("Localization:Revision", "test-revision");
                builder.UseSetting("Localization:ContentRoot", root);
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);

        Assert.Contains(
            "Localization overlays are allowed only when Runtime:Tier=PublicBeta",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsResourceOverrides()
    {
        using var baseFactory = new LostFlagFactory();
        using var invalidFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Resources:OverrideContentRoot", root);
                builder.UseSetting("Resources:OverrideSnapshotPath", Path.Combine(root, "override.json"));
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);

        Assert.Contains(
            "Resource overrides are allowed only when Runtime:Tier=PublicBeta",
            FlattenMessages(exception));
    }

    [Fact]
    public void FormalTierRejectsPublishedEventOverrides()
    {
        using var baseFactory = new LostFlagFactory();
        using var invalidFactory = baseFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("Runtime:Tier", "Formal");
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
            });

        var exception = Assert.ThrowsAny<Exception>(invalidFactory.CreateClient);

        Assert.Contains(
            "Events must remain fully fail-closed",
            FlattenMessages(exception));
    }

    [Fact]
    public async Task PostgresRegistryCreatesOneIdempotentReleaseRecord()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_release_test_{Guid.NewGuid():N}";
        await using var setupConnection = new NpgsqlConnection(schemaConnectionString);
        try
        {
            await setupConnection.OpenAsync();
            await using (var create = new NpgsqlCommand(
                             $"CREATE SCHEMA \"{schemaName}\";",
                             setupConnection))
            {
                await create.ExecuteNonQueryAsync();
            }

            var scopedConnectionString = new NpgsqlConnectionStringBuilder(
                schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(
                    new Dictionary<string, string?>
                    {
                        ["Storage:Provider"] = "Postgres",
                        ["ConnectionStrings:LostFlag"] = scopedConnectionString
                    })
                .Build();
            await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            var options = Options.Create(
                new PublicBetaOptions
                {
                    Enabled = true,
                    ReleaseManifestPath = WriteManifest(
                        localizationVersion: "legacy-localization",
                        translationRevision: "canonical-translation"),
                    TranslationRevision = "canonical-translation",
                    RequireResourceSnapshot = false
                });
            var manifest = new ReleaseManifestService(
                new TestHostEnvironment(root),
                options);
            var registry = new ReleaseVersionRegistry(configuration, manifest);

            await registry.InitializeAsync(CancellationToken.None);
            await registry.InitializeAsync(CancellationToken.None);

            await using var verifyConnection = new NpgsqlConnection(scopedConnectionString);
            await verifyConnection.OpenAsync();
            await using var verify = new NpgsqlCommand(
                """
                SELECT COUNT(*), MIN(product_version), MIN(server_contract),
                       MIN(localization_version), MIN(translation_revision)
                FROM release_versions
                WHERE release_id = 'lf-p9-test';
                """,
                verifyConnection);
            await using var reader = await verify.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(1, reader.GetInt64(0));
            Assert.Equal("1.0.0", reader.GetString(1));
            Assert.Equal("lf-compat-test", reader.GetString(2));
            Assert.Equal("canonical-translation", reader.GetString(3));
            Assert.Equal("canonical-translation", reader.GetString(4));
            Assert.True(registry.Initialized);
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            if (setupConnection.State == System.Data.ConnectionState.Open)
            {
                await using var drop = new NpgsqlCommand(
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                    setupConnection);
                await drop.ExecuteNonQueryAsync();
            }
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private string WriteManifest(
        string localizationVersion = "lf-p9e-zh-Hans-v1",
        string? translationRevision = null)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "release-manifest.json");
        translationRevision ??= localizationVersion;
        File.WriteAllText(
            path,
            """
            {
              "release_id": "lf-p9-test",
              "product_version": "1.0.0",
              "server_contract": "lf-compat-test",
              "client_version": "7.4.0",
              "client_revision": "test-client-v1",
              "master_revision": "test-master-v1",
              "resource_version": "1",
              "resource_revision": "test-resources-v1",
              "translation_revision": "__TRANSLATION_REVISION__",
              "localization_version": "__LOCALIZATION_VERSION__",
              "resource_override_package_count": 124,
              "activities_version": "p9-archive-44-events-1-2-3-5",
              "generated_at": "2026-08-13T00:00:00Z"
            }
            """
                .Replace("__LOCALIZATION_VERSION__", localizationVersion, StringComparison.Ordinal)
                .Replace("__TRANSLATION_REVISION__", translationRevision, StringComparison.Ordinal));
        return path;
    }

    private static void ConfigurePublicBeta(
        IWebHostBuilder builder,
        string manifestPath,
        string translationRevision = "lf-p9e-zh-Hans-v1")
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("Runtime:Tier", "PublicBeta");
        builder.UseSetting("PublicBeta:Enabled", "true");
        builder.UseSetting("PublicBeta:ReleaseManifestPath", manifestPath);
        builder.UseSetting("PublicBeta:ProductVersion", "1.0.0");
        builder.UseSetting("PublicBeta:ClientVersion", "7.4.0");
        builder.UseSetting("PublicBeta:ResourceVersion", "1");
        builder.UseSetting("PublicBeta:TranslationRevision", translationRevision);
        builder.UseSetting("LostFlag:AppVersion", "7.4.0");
        builder.UseSetting("LostFlag:ResourceVersion", "1");
        builder.UseSetting("PublicBeta:RequireResourceSnapshot", "false");
        builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
    }

    private static string FlattenMessages(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(Environment.NewLine, messages);
    }

    private sealed class TestHostEnvironment(string contentRootPath) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";

        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public string ContentRootPath { get; set; } = contentRootPath;

        public IFileProvider ContentRootFileProvider { get; set; } =
            new PhysicalFileProvider(contentRootPath);
    }
}
