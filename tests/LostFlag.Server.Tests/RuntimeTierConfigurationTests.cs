using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuntimeTierConfigurationTests
{
    [Fact]
    public void CustomLfP9Event1TenStageProfileOverridesPublicBetaTierDefaults()
    {
        var configuration = CreateConfiguration("LfP9Event1TenStage");

        configuration.AddRuntimeTierDefaults("LfP9Event1TenStage");

        var definition = Assert.Single(BindEventOptions(configuration).Definitions);
        Assert.Equal(RuntimeTier.PublicBeta.ToString(), configuration["Runtime:Tier"]);
        Assert.Equal(
            EventNativeCombatDependencyLedgerCatalog.TenStageFileName,
            configuration["Events:NativeCombatLedgerFileName"]);
        Assert.Equal(Enumerable.Range(5001101, 10), definition.PublishedStageIds);
        Assert.Equal([300001, 300002, 300003], definition.PublishedExhibitionStageIds);
        Assert.Equal(Enumerable.Range(30010001, 14), definition.PublishedEpisodeIds);
        Assert.Equal(
            "Content/resource-overrides-event1-ten-stage.json",
            configuration["Resources:OverrideSnapshotPath"]);

        using var manifest = LoadReleaseManifest(configuration);
        Assert.Equal(
            "lf-p9e-zh-Hans-v1-r9-v32-event1-stage10-release",
            manifest.RootElement.GetProperty("release_id").GetString());
        Assert.Equal(
            706,
            manifest.RootElement.GetProperty("resource_override_package_count").GetInt32());
    }

    [Fact]
    public void PublicBetaKeepsTheLegacyV1FiveStageAnd701ManifestDefaults()
    {
        var configuration = CreateConfiguration("PublicBeta");

        configuration.AddRuntimeTierDefaults("PublicBeta");

        var definition = Assert.Single(BindEventOptions(configuration).Definitions);
        Assert.Equal(RuntimeTier.PublicBeta.ToString(), configuration["Runtime:Tier"]);
        Assert.Null(configuration["Events:NativeCombatLedgerFileName"]);
        Assert.Equal(
            "event-native-combat-dependency-ledger-740-v1.json",
            EventNativeCombatDependencyLedgerCatalog.FileName);
        Assert.Equal(Enumerable.Range(5001101, 5), definition.PublishedStageIds);

        using var manifest = LoadReleaseManifest(configuration);
        Assert.Equal(
            "lf-p9e-zh-Hans-v1-r9-v31-event1-stage5-release",
            manifest.RootElement.GetProperty("release_id").GetString());
        Assert.Equal(
            701,
            manifest.RootElement.GetProperty("resource_override_package_count").GetInt32());
    }

    [Fact]
    public void LaunchCandidateResolvesFullUnlocksAndVersionChainWithServerPublicationGates()
    {
        var configuration = CreateConfiguration("LaunchCandidate");
        configuration.AddRuntimeTierDefaults("LaunchCandidate");

        Assert.Equal(RuntimeTier.PublicBeta.ToString(), configuration["Runtime:Tier"]);
        Assert.Equal("Postgres", configuration["Storage:Provider"]);
        var beta = configuration.GetSection(PublicBetaOptions.SectionName).Get<PublicBetaOptions>()!;
        Assert.True(beta.Enabled && beta.EventShopEnabled && beta.RequirePublishedContentRelease && beta.RequireResourceSnapshot);
        using var manifest = LoadReleaseManifest(configuration);
        Assert.Equal(manifest.RootElement.GetProperty("product_version").GetString(), beta.ProductVersion);
        Assert.Equal(configuration["LostFlag:AppVersion"], beta.ClientVersion);
        Assert.Equal(configuration["LostFlag:ResourceVersion"], beta.ResourceVersion);
        Assert.Equal(configuration["Localization:Revision"], beta.TranslationRevision);
        Assert.True(configuration.GetValue<bool>("Gacha:EnablePublishedNormalGacha"));

        var events = BindEventOptions(configuration);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, events.Definitions.Select(e => e.EventGroupId));
        Assert.Equal(63, events.Definitions.Sum(e => e.PublishedStageIds.Count));
        Assert.True(events.EnableEventStageBattles);
        Assert.False(events.EnableStaticDefinitionFallback);
        Assert.Equal(LaunchEventStageCatalog.FileName, configuration["Events:LaunchStageClosureFileName"]);
        Assert.Empty(configuration.GetSection("LaunchGacha:Pools").GetChildren());

        var story = configuration.GetSection(StoryOptions.SectionName).Get<StoryOptions>()!;
        Assert.True(story.EnablePublishedEpisodes);
        Assert.Contains(10010001, story.PublishedEpisodeIds);
        Assert.True(story.EnableAllCharacterStoryViewing && story.EnableEventStoryArchive &&
            story.EnableAllEventStoryArchiveViewing && story.EnableDirectEventStoryArchiveViewing &&
            story.EnableEventStoryArchiveBattles);
        var profile = configuration.GetSection(ProfileOptions.SectionName).Get<ProfileOptions>()!;
        Assert.True(profile.EnableProfileSettingPersistence && profile.EnableAllProfileAvatarViewing);
        Assert.Equal(117, configuration.GetSection("HomeCustomization:LocalCompatibilityInitialBackgroundItemIds").GetChildren().Count());
        Assert.Equal(119, configuration.GetSection("HomeCustomization:LocalCompatibilityInitialBgmItemIds").GetChildren().Count());
    }

    [Fact]
    public void DevelopmentKeepsItsExistingTierOrderingAndSettings()
    {
        var configuration = CreateConfiguration("Development");
        configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Runtime:Tier"] = RuntimeTier.PublicBeta.ToString()
            });

        configuration.AddRuntimeTierDefaults("Development");

        Assert.Equal(RuntimeTier.PublicBeta.ToString(), configuration["Runtime:Tier"]);
        Assert.True(configuration.GetValue<bool>("LostFlag:AllowPlaintext"));
        Assert.Equal(
            ["appsettings.json", "appsettings.Development.json", "appsettings.PublicBeta.json"],
            configuration.Sources.OfType<JsonConfigurationSource>().Select(source => source.Path));
    }

    [Fact]
    public void ExplicitOverridesRemainHigherPriorityThanTierDefaults()
    {
        var configuration = CreateConfiguration("LfP9Event1TenStage");
        configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Events:NativeCombatLedgerFileName"] = "explicit-ledger.json",
                ["PublicBeta:ReleaseManifestPath"] = "Content/explicit-release-manifest.json"
            });
        configuration.AddCommandLine(
            ["--PublicBeta:ReleaseManifestPath=Content/command-line-release-manifest.json"]);

        configuration.AddRuntimeTierDefaults("LfP9Event1TenStage");

        Assert.Equal("explicit-ledger.json", configuration["Events:NativeCombatLedgerFileName"]);
        Assert.Equal(
            "Content/command-line-release-manifest.json",
            configuration["PublicBeta:ReleaseManifestPath"]);
    }

    private static EventOptions BindEventOptions(IConfiguration configuration) =>
        configuration.GetRequiredSection(EventOptions.SectionName).Get<EventOptions>()
        ?? throw new InvalidOperationException("Could not bind the event configuration.");

    private static ConfigurationManager CreateConfiguration(string environmentName)
    {
        var configuration = new ConfigurationManager();
        configuration.SetBasePath(FindServerSourceDirectory());
        configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        configuration.AddJsonFile(
            $"appsettings.{environmentName}.json",
            optional: false,
            reloadOnChange: false);
        return configuration;
    }

    private static JsonDocument LoadReleaseManifest(IConfiguration configuration)
    {
        var relativePath = configuration["PublicBeta:ReleaseManifestPath"]
            ?? throw new InvalidOperationException("The PublicBeta release manifest path is required.");
        return JsonDocument.Parse(File.ReadAllText(Path.Combine(FindServerSourceDirectory(), relativePath)));
    }

    private static string FindServerSourceDirectory()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(candidate, "appsettings.json")))
                {
                    return candidate;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the LostFlag.Server source directory.");
    }
}
