using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LostFlag.Server.Resources;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable closure of the 7.4.0 Master rows consumed by the native Unity
/// battle runtime. This catalog validates inputs; it does not execute skills.
/// </summary>
public sealed class NativeCombatDependencyLedgerCatalog
{
    public const string FileName = "native-combat-dependency-ledger-740-v1.json";
    public const string SchemaVersion = "lostflag-native-combat-dependency-ledger/v1";
    public const string RevisionId = "native-combat-dependency-ledger-740-v1";
    public const string CatalogState = "immutable_static_content_only";
    public const string MasterExecutionStatus = "complete";
    public const string NativeRuntimeStatus = "master_complete_device_pending";
    public const string PresentationResourceStatus = "client_binder_device_pending";
    public const int ExpectedCompleteStageCount = 423;
    public const int ExpectedBlockedStageCount = 0;

    private const string ExpectedCatalogFileSha256 =
        "44891cbbd96088cd1614623d4e8e645de4301dd195bc92efaed47f7fa4e20779";
    private const string ExpectedResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string ExpectedScopeKind =
        "complete_persistent_map_native_combat_candidates";
    private const string ExpectedExecutionOwner = "unity-7.4.0-client";
    private const string ExpectedEffectDispatch =
        "client_owned_no_server_relation_required";
    private const string ExpectedBuffRelation =
        "whole_table_presentation_catalog_no_proven_execution_foreign_key";
    private const string ExpectedActiveSkillImageRelation =
        "whole_table_presentation_catalog_no_proven_enemy_variant_binding";
    private const string ExpectedUnitSkillRelation =
        "recorded_separately_enemy_runtime_uses_enemy_skill_groups";

    private static readonly IReadOnlyDictionary<string, ExpectedPackage> ExpectedPackages =
        new ReadOnlyDictionary<string, ExpectedPackage>(
            new Dictionary<string, ExpectedPackage>(StringComparer.Ordinal)
            {
                ["stages"] = new("Master/stages_57601.pack", "57601"),
                ["enemy_decks"] = new("Master/enemy_decks_57201.pack", "57201"),
                ["enemies"] = new("Master/enemies_57201.pack", "57201"),
                ["stage_missions"] = new("Master/stage_missions_57601.pack", "57601"),
                ["units"] = new("Master/units_57201.pack", "57201"),
                ["enemy_skills"] = new("Master/enemy_skills_57201.pack", "57201"),
                ["skills"] = new("Master/skills_57701.pack", "57701"),
                ["skill_levels"] = new("Master/skill_levels_12100.pack", "12100"),
                ["active_skills"] = new("Master/active_skills_57402.pack", "57402"),
                ["active_skill_images"] =
                    new("Master/active_skill_images_57002.pack", "57002"),
                ["passive_skills"] = new("Master/passive_skills_57701.pack", "57701"),
                ["passive_skill_additions"] =
                    new("Master/passive_skill_additions_57402.pack", "57402"),
                ["skill_steps"] = new("Master/skill_steps_57402.pack", "57402"),
                ["skill_step_additions"] =
                    new("Master/skill_step_additions_57402.pack", "57402"),
                ["skill_effects"] = new("Master/skill_effects_57402.pack", "57402"),
                ["skill_conditions"] =
                    new("Master/skill_conditions_57402.pack", "57402"),
                ["skill_areas"] = new("Master/skill_areas_48302.pack", "48302"),
                ["skill_growth_parameters"] =
                    new("Master/skill_growth_parameters_57201.pack", "57201"),
                ["buff_informations"] =
                    new("Master/buff_informations_57201.pack", "57201")
            });

    // These immutable overlays were compared row-by-row with the 7.4.0
    // source packages. Only the listed presentation fields changed; all
    // native battle inputs, row identities, schemas and placeholders match.
    private static readonly IReadOnlyDictionary<string, ApprovedLocalizedPackage>
        ApprovedLocalizedPackages =
            new ReadOnlyDictionary<string, ApprovedLocalizedPackage>(
                new Dictionary<string, ApprovedLocalizedPackage>(StringComparer.Ordinal)
                {
                    // Exact original bytes republished to fill omissions in the offline pack.
                    ["skill_areas"] = new(
                        "Master/skill_areas_2026100501.pack",
                        "2026100501",
                        "99c885db9824d0c157d58bf215a44c8eb6ad60bcee7d21f8f3dcd671309bb50911bcf6639dced5fd6df6c9412f0517c77a64959e5599ea62d3cf61d1f0ab2418",
                        4110),
                    ["enemy_decks"] = new(
                        "Master/enemy_decks_2026093004.pack",
                        "2026093004",
                        "d478bb5a166ec03dfe4795a4b7bc6afd6ad62a6d655dc38db829f5e336d20dc0fefd3d0de374a835fdf1b1bfac23f520d16632784565f62c6f32274ce233c1ff",
                        93198),
                    ["enemy_skills"] = new(
                        "Master/enemy_skills_2026093004.pack",
                        "2026093004",
                        "b5c9b9cd265cc8150bf59180398b00ecc83e702bd1208e03b541cdd3ba02b7cc7fee56f828d7355fbd3ea1b544b8a59cda7d458a2c4ebb041874a0a30f5012bb",
                        329998),
                    ["active_skills"] = new(
                        "Master/active_skills_2026092801.pack",
                        "2026092801",
                        "b1ed68072593755dfa4df759e4d2f22abf9325045f791d3f570a762a6df01080755412dc6f821cf6c49b6b5ec81ed72bf5692c12b02b11b04e155f57f0bde3b2",
                        21262),
                    ["skill_growth_parameters"] = new(
                        "Master/skill_growth_parameters_2026092801.pack",
                        "2026092801",
                        "777390127d2dae8aa6f9e7c69f87cabb06452c1eff8147fa6d8a8aa8138e7f251ee4d66640850984f1f44016a593e410f04c01fc4f19b3ae516cbda36c088fce",
                        64526),
                                                            ["enemies"] = new(
                        "Master/enemies_57207.pack",
                        "57207",
                        "619bea1c7ee3ebeb4f96ad079ee1e61f604837e0ff1a4c4db4b596f0c132791b7516e83f801fab0501f323ca07c646b9f8c7001964ec12cb7a94aa8a30205355",
                        273678),
                    ["passive_skill_additions"] = new(
                        "Master/passive_skill_additions_2026092800.pack",
                        "2026092800",
                        "d3d0d8727247dc57bac911f75ec2dae4cd9c437aa0421b0eb8bf28072d5761e4969a42ca1eab66823dc686a1faaf3806fe5e0b4df49eba2b8326dee5627e2367",
                        877582),
                    ["passive_skills"] = new(
                        "Master/passive_skills_2026092900.pack",
                        "2026092900",
                        "9f821e0cad654cac9775e88048ad23b191c2f6963063d87923656743ca3f19c5ce9004e6655c75e542227df0e684231a8dbe01e40cc4c67055828be3a2bf2d5b",
                        1924366),
                    ["skill_conditions"] = new(
                        "Master/skill_conditions_2026092700.pack",
                        "2026092700",
                        "964e04c0feaaed6bc53eead339f83c618af68b1c7d6bb2f78748e8c7d61eea61646ea788d4780093da8b6702938136eac5f887eb836da181c641cee5511ce7f4",
                        5646),
                    ["skill_effects"] = new(
                        "Master/skill_effects_2026092801.pack",
                        "2026092801",
                        "4310bf60b3599db6e359b58bcf2888f934e71ea567dcf0f18473e4aed8098b4c633b02df0ea315102b358e98c1a6154bffcc6b6eea36665503bcd7654773360b",
                        2424078),
                    ["skill_levels"] = new(
                        "Master/skill_levels_2026092700.pack",
                        "2026092700",
                        "6c6c3f299ea0d37b310983e8917a5df2077f304cc30932931057836855d9fad5948c1c94b84cfdc239792f4a125e5bd37de924fdfe66df645ef4ec57b627c31b",
                        23566),
                    ["skill_step_additions"] = new(
                        "Master/skill_step_additions_2026092800.pack",
                        "2026092800",
                        "2833b1acaaf01197df557b889a3c8f127ddf89cb00e50597e3a02e741d146b9b99a51520e46979c1479a01f06cf61fd44b2ff0a2c239a6b4d15e2f51cc106652",
                        67086),
                    ["skill_steps"] = new(
                        "Master/skill_steps_57409.pack",
                        "57409",
                        "51b9e3620779b5cf18098f20123ba5aa4f0ad4f86172471495aae2aaf6bb00465e2baef3b9dfdcfc071121dec2eaa633e244f671efb69ccd2de350904be0754d",
                        963086),
                    ["skills"] = new(
                        "Master/skills_57707.pack",
                        "57707",
                        "a304010eb6b50a63b918093dfabaab4941faa615735a347aecb9fd1b5d36e0f311e729332d0038e9582a27dc41eea90d0837a3041ccf4d259cc8a7139cf73c5c",
                        386830),
                    ["stage_missions"] = new(
                        "Master/stage_missions_57607.pack",
                        "57607",
                        "f5eb989f479bcb642f4d9695ab6ddde2bef7dbf44436f9efdc3147f842f493b8f3a0da0fe76a38664c1c6b8e527efd5fe9bbb5abf1289c4ad2cfaa41f7b5fbe0",
                        2318),
                    ["stages"] = new(
                        "Master/stages_57607.pack",
                        "57607",
                        "12db4e3eee9a8255bc468caf35aad4664610a8a4398e981f0043287978081d9a7045132c3c891c16edd1c32bdb2222aa628219790f8bd503309ed58ddd1871e3",
                        421390),
                    ["units"] = new(
                        "Master/units_57207.pack",
                        "57207",
                        "7569c7857c9991bdf075f9a98df90983d952c838503a33e469acc488ccca4d1cc225cf894550a03a348d4bb570ba906c3103728c6bb7f25ab67a68ae64df0b19",
                        657422),
                });

    // Only playable units' start dates differ; NPCs, stats and skills are intact.
    private static readonly ApprovedLocalizedPackage ApprovedPlayableUnitDates = new(
        "Master/units_2026101301.pack", "2026101301",
        "89e9a45f0221001bc27558ac8db08928a6d93b9c06bcca772ab91af62a29f40df7716a9c18f6feb41bead1e7ea515e87e028419486e2b15ec5f35ef380d4934a",
        657422);

    // Only published mainline start dates differ from the localized stages package.
    private static readonly ApprovedLocalizedPackage ApprovedMainlineDateStages = new(
        "Master/stages_2026100101.pack",
        "2026100101",
        "a5f52c67fd36f46b2efc550f7f24618719fdd6b400e469cf8c1188db0710abf6f7186a3f2b01ab1bfa38636cfb02d3891d7aed3d5aeb6d60b2783a9c7006e20c",
        421390);

    // Some delivered clients advertise skill_effects 2026092802 without its cached
    // payload. Reissue the exact approved table above that version so native Master
    // loading replaces the stale index and can resolve artifact effect parameters.
    private static readonly ApprovedLocalizedPackage ApprovedSkillEffectsRefresh = new(
        "Master/skill_effects_2026100803.pack", "2026100803",
        ApprovedLocalizedPackages["skill_effects"].PackageSha512,
        ApprovedLocalizedPackages["skill_effects"].FileSize);

    private static readonly IReadOnlyDictionary<string, int> ExpectedTableCounts =
        new ReadOnlyDictionary<string, int>(
            new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["stages"] = 423,
                ["enemy_decks"] = 423,
                ["enemies"] = 1553,
                ["stage_missions"] = 3,
                ["units"] = 556,
                ["enemy_skills"] = 2984,
                ["skills"] = 1179,
                ["skill_levels"] = 1015,
                ["active_skills"] = 141,
                ["active_skill_images"] = 509,
                ["passive_skills"] = 1038,
                ["passive_skill_additions"] = 147,
                ["skill_steps"] = 423,
                ["skill_step_additions"] = 0,
                ["skill_effects"] = 2558,
                ["skill_conditions"] = 55,
                ["skill_areas"] = 44,
                ["skill_growth_parameters"] = 517,
                ["buff_informations"] = 61
            });

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, NativeCombatStageClosure> stagesById;

    private NativeCombatDependencyLedgerCatalog(CatalogDocument document)
    {
        SourceRevision = new NativeCombatDependencySourceRevision(
            document.SourceRevision!.ResourceSnapshotArchiveSha256,
            document.SourceRevision.MainlineStageLedgerRevision,
            Freeze(document.SourceRevision.MasterPackages!
                .Select(package => new NativeCombatDependencySourcePackage(
                    package.Key,
                    package.RemotePath,
                    package.PackageVersion,
                    package.PackageSha512,
                    package.FileSize))));
        Counts = document.Counts!;
        Stages = Freeze(document.Stages!
            .Select(stage => new NativeCombatStageClosure(
                stage.StageId,
                stage.EnemyDeckId,
                Freeze(stage.EnemyIds!),
                Freeze(stage.StageMissionIds!),
                Freeze(stage.UnitIds!),
                Freeze(stage.EnemySkillGroupIds!),
                Freeze(stage.EnemySkillRowIds!),
                Freeze(stage.SkillIds!),
                Freeze(stage.UnitDeclaredSkillIds!),
                Freeze(stage.ActiveSkillIds!),
                Freeze(stage.PassiveSkillIds!),
                Freeze(stage.ActiveSkillImageIds!),
                Freeze(stage.SkillAttackGroupIds!),
                Freeze(stage.SkillStepIds!),
                Freeze(stage.PassiveSkillAdditionIds!),
                Freeze(stage.SkillStepAdditionIds!),
                Freeze(stage.SkillEffectIds!),
                Freeze(stage.SkillConditionIds!),
                Freeze(stage.SkillAreaIds!),
                Freeze(stage.SkillGrowthGroupIds!),
                Freeze(stage.SkillGrowthParameterIds!),
                Freeze(stage.SkillLevelGroupIds!),
                Freeze(stage.SkillLevelIds!))));
        stagesById = new ReadOnlyDictionary<int, NativeCombatStageClosure>(
            Stages.ToDictionary(stage => stage.StageId));
    }

    public NativeCombatDependencySourceRevision SourceRevision { get; }

    public NativeCombatDependencyCounts Counts { get; }

    public IReadOnlyList<NativeCombatStageClosure> Stages { get; }

    public static NativeCombatDependencyLedgerCatalog LoadFromContentRoot(
        string contentRoot,
        MainlineStageLedgerCatalog stageLedger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName), stageLedger);
    }

    public static NativeCombatDependencyLedgerCatalog Load(
        string path,
        MainlineStageLedgerCatalog stageLedger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(stageLedger);
        var bytes = File.ReadAllBytes(path);
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, ExpectedCatalogFileSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The native-combat dependency ledger does not match the approved artifact.");
        }

        var utf8 = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(bytes),
            JsonOptions) ?? throw new InvalidOperationException(
            "The native-combat dependency ledger is empty.");
        Validate(document, stageLedger);
        return new NativeCombatDependencyLedgerCatalog(document);
    }

    public bool TryGetCompleteStage(
        int stageId,
        out NativeCombatStageClosure? stage) =>
        stagesById.TryGetValue(stageId, out stage);

    public void ValidatePublishedStages(IEnumerable<int> stageIds)
    {
        ArgumentNullException.ThrowIfNull(stageIds);
        foreach (var stageId in stageIds)
        {
            if (!stagesById.ContainsKey(stageId))
            {
                throw new InvalidOperationException(
                    $"Published mainline stage {stageId} has no native-combat Master closure.");
            }
        }
    }

    public void ValidateResourceCatalog(ResourceCatalog resources)
    {
        ArgumentNullException.ThrowIfNull(resources);
        if (!resources.SnapshotLoaded ||
            !string.Equals(
                resources.ArchiveSha256,
                SourceRevision.ResourceSnapshotArchiveSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The resource catalog does not use the native-combat source archive.");
        }

        var available = resources.GetDownloadPackages(overridesOnly: false);
        foreach (var source in SourceRevision.MasterPackages)
        {
            var matches = available
                .Where(package => string.Equals(
                    package.FileName,
                    source.Key,
                    StringComparison.Ordinal))
                .ToArray();
            var approvedHash = string.Empty;
            if (matches.Length == 1 && !TryGetApprovedPackageHash(source, matches[0], out approvedHash) &&
                resources.TryGetCalendarSource(matches[0], out var calendarSource) &&
                TryGetApprovedPackageHash(source, calendarSource, out _))
                approvedHash = matches[0].FileHash;
            if (matches.Length != 1 || string.IsNullOrEmpty(approvedHash) ||
                !resources.TryGetStaticFile(matches[0].RemotePath, out var resource))
            {
                throw new InvalidOperationException(
                    $"The resource catalog does not expose an approved native-combat " +
                    $"Master package for Master/{source.Key}.");
            }

            using var stream = File.OpenRead(resource.AbsolutePath);
            var actualHash = Convert.ToHexString(SHA512.HashData(stream)).ToLowerInvariant();
            if (!string.Equals(
                    actualHash,
                    approvedHash,
                    StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"The native-combat Master package {matches[0].RemotePath} does not " +
                    "match the approved bytes.");
            }
        }
    }

    internal static bool TryGetApprovedPackageHash(
        NativeCombatDependencySourcePackage source,
        ResourcePackage available,
        out string approvedHash)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(available);
        if (!string.Equals(available.FileName, source.Key, StringComparison.Ordinal))
        {
            approvedHash = string.Empty;
            return false;
        }

        if (string.Equals(available.PackageVersion, source.PackageVersion, StringComparison.Ordinal) &&
            string.Equals(available.RemotePath, source.RemotePath, StringComparison.Ordinal) &&
            string.Equals(available.FileHash, source.PackageSha512, StringComparison.Ordinal) &&
            available.FileSize == source.FileSize)
        {
            approvedHash = source.PackageSha512;
            return true;
        }

        if (ApprovedLocalizedPackages.TryGetValue(source.Key, out var localized) &&
            string.Equals(
                available.PackageVersion,
                localized.PackageVersion,
                StringComparison.Ordinal) &&
            string.Equals(available.RemotePath, localized.RemotePath, StringComparison.Ordinal) &&
            string.Equals(available.FileHash, localized.PackageSha512, StringComparison.Ordinal) &&
            available.FileSize == localized.FileSize)
        {
            approvedHash = localized.PackageSha512;
            return true;
        }

        if (string.Equals(source.Key, "units", StringComparison.Ordinal) &&
            string.Equals(available.PackageVersion, ApprovedPlayableUnitDates.PackageVersion, StringComparison.Ordinal) &&
            string.Equals(available.RemotePath, ApprovedPlayableUnitDates.RemotePath, StringComparison.Ordinal) &&
            string.Equals(available.FileHash, ApprovedPlayableUnitDates.PackageSha512, StringComparison.Ordinal) &&
            available.FileSize == ApprovedPlayableUnitDates.FileSize)
        {
            approvedHash = ApprovedPlayableUnitDates.PackageSha512;
            return true;
        }

        if (string.Equals(source.Key, "stages", StringComparison.Ordinal) &&
            string.Equals(available.PackageVersion, ApprovedMainlineDateStages.PackageVersion, StringComparison.Ordinal) &&
            string.Equals(available.RemotePath, ApprovedMainlineDateStages.RemotePath, StringComparison.Ordinal) &&
            string.Equals(available.FileHash, ApprovedMainlineDateStages.PackageSha512, StringComparison.Ordinal) &&
            available.FileSize == ApprovedMainlineDateStages.FileSize)
        {
            approvedHash = ApprovedMainlineDateStages.PackageSha512;
            return true;
        }

        // Exact cumulative group-13 and group-15 compatibility VH2-5; existing rows unchanged.
        if (source.Key == "stages" && available.PackageVersion == "202611304430" &&
            available.RemotePath == "Master/stages_202611304430.pack" && available.FileSize == 424718 &&
            available.FileHash == "18f7636993d08a9d86374970f495fa95551107704d656d6713149313e0930884d8f25f6ffe02c6fa0f816a0dcbe299814eda10a08108c26693b64f7cca987ef1")
        {
            approvedHash = available.FileHash;
            return true;
        }

        // Exact cumulative group-13 compatibility VH2-5; existing rows unchanged.
        if (source.Key == "stages" && available.PackageVersion == "202611302261" &&
            available.RemotePath == "Master/stages_202611302261.pack" && available.FileSize == 423182 &&
            available.FileHash == "d45e34853c7f199025bbaf0642de811877adab64192a031736b87013482945d0d1b7309188c98a7af74d6e9f002f91ba19de59dff86798e71360871ccc2856de")
        {
            approvedHash = available.FileHash;
            return true;
        }

        // Exact all-event very-hard timing overlay; combat/rewards/prerequisites are unchanged.
        if (source.Key == "stages" && available.PackageVersion == "202611292884" &&
            available.RemotePath == "Master/stages_202611292884.pack" && available.FileSize == 421646 &&
            available.FileHash == "7b26ceeb5f2f8bde1b6df4bb5c8cfe4901d41c4a2a512a90e13c35f955b0a959c4f24bb2842767c1fa38295ade69152a93b06d160694fc2d8fe5ee9299d032d3")
        {
            approvedHash = available.FileHash;
            return true;
        }

        // Exact cumulative table; group-9 VH2-4 dates and restored rerun VH5 only.
        var utahimeStages = new ApprovedLocalizedPackage(
            "Master/stages_2026102302.pack", "2026102302",
            "0a26e183492d169c8c1e74a33a941633bc73d3ab2cd40c7d779dd09a4e29028b5a306e0bd1b6208c080a54cbd4c2ef6eb191543142ad897c490e84c32e85a798",
            421646);
        if (string.Equals(source.Key, "stages", StringComparison.Ordinal) &&
            string.Equals(available.PackageVersion, utahimeStages.PackageVersion, StringComparison.Ordinal) &&
            string.Equals(available.RemotePath, utahimeStages.RemotePath, StringComparison.Ordinal) &&
            string.Equals(available.FileHash, utahimeStages.PackageSha512, StringComparison.Ordinal) &&
            available.FileSize == utahimeStages.FileSize)
        {
            approvedHash = utahimeStages.PackageSha512;
            return true;
        }

        if (string.Equals(source.Key, "skill_effects", StringComparison.Ordinal) &&
            string.Equals(available.PackageVersion, ApprovedSkillEffectsRefresh.PackageVersion, StringComparison.Ordinal) &&
            string.Equals(available.RemotePath, ApprovedSkillEffectsRefresh.RemotePath, StringComparison.Ordinal) &&
            string.Equals(available.FileHash, ApprovedSkillEffectsRefresh.PackageSha512, StringComparison.Ordinal) &&
            available.FileSize == ApprovedSkillEffectsRefresh.FileSize)
        {
            approvedHash = ApprovedSkillEffectsRefresh.PackageSha512;
            return true;
        }

        approvedHash = string.Empty;
        return false;
    }

    public NativeCombatAggregateCounts Aggregate(IEnumerable<int> stageIds)
    {
        ArgumentNullException.ThrowIfNull(stageIds);
        var selected = stageIds
            .Select(stageId => stagesById.TryGetValue(stageId, out var stage)
                ? stage
                : throw new InvalidOperationException(
                    $"Stage {stageId} has no native-combat closure."))
            .ToArray();
        return new NativeCombatAggregateCounts(
            selected.Length,
            UnionCount(selected, stage => stage.EnemyIds),
            UnionCount(selected, stage => stage.UnitIds),
            UnionCount(selected, stage => stage.EnemySkillGroupIds),
            UnionCount(selected, stage => stage.EnemySkillRowIds),
            UnionCount(selected, stage => stage.SkillIds),
            UnionCount(selected, stage => stage.ActiveSkillIds),
            UnionCount(selected, stage => stage.PassiveSkillIds),
            UnionCount(selected, stage => stage.SkillStepIds),
            UnionCount(selected, stage => stage.SkillEffectIds),
            UnionCount(selected, stage => stage.SkillConditionIds),
            UnionCount(selected, stage => stage.SkillAreaIds));
    }

    public string GetMasterPackageVersion(string key) =>
        SourceRevision.MasterPackages.Single(package =>
            string.Equals(package.Key, key, StringComparison.Ordinal)).PackageVersion;

    private static void Validate(
        CatalogDocument document,
        MainlineStageLedgerCatalog stageLedger)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            document.SourceRevision is null ||
            document.Scope is null ||
            document.ExecutionBoundary is null ||
            document.Integrity is null ||
            document.Counts is null ||
            document.Stages is null ||
            document.Tables is null)
        {
            throw new InvalidOperationException(
                "The native-combat dependency ledger metadata is incomplete.");
        }

        ValidateSources(document.SourceRevision);
        ValidateBoundary(document.ExecutionBoundary, document.Integrity);
        ValidateCounts(document.Counts);

        var expectedCompleteStageIds = stageLedger.Stages
            .Where(stage => string.Equals(
                stage.Integrity.Status,
                MainlineStageLedgerCatalog.CompleteStatus,
                StringComparison.Ordinal))
            .Select(stage => stage.StageId)
            .Order()
            .ToArray();
        var expectedBlockedStageIds = stageLedger.Stages
            .Where(stage => !string.Equals(
                stage.Integrity.Status,
                MainlineStageLedgerCatalog.CompleteStatus,
                StringComparison.Ordinal))
            .Select(stage => stage.StageId)
            .Order()
            .ToArray();
        if (!string.Equals(document.Scope.Kind, ExpectedScopeKind, StringComparison.Ordinal) ||
            document.Scope.CompleteStageIds is null ||
            document.Scope.BlockedStageIds is null ||
            !document.Scope.CompleteStageIds.SequenceEqual(expectedCompleteStageIds) ||
            !document.Scope.BlockedStageIds.SequenceEqual(expectedBlockedStageIds) ||
            expectedCompleteStageIds.Length != ExpectedCompleteStageCount ||
            expectedBlockedStageIds.Length != ExpectedBlockedStageCount)
        {
            throw new InvalidOperationException(
                "The native-combat stage scope does not match the immutable stage ledger.");
        }

        var tableIds = ValidateTables(document.Tables);
        ValidateStages(document.Stages, expectedCompleteStageIds, tableIds);
    }

    private static void ValidateSources(SourceRevisionDocument source)
    {
        if (!string.Equals(
                source.ResourceSnapshotArchiveSha256,
                ExpectedResourceSnapshotArchiveSha256,
                StringComparison.Ordinal) ||
            !string.Equals(
                source.MainlineStageLedgerRevision,
                MainlineStageLedgerCatalog.RevisionId,
                StringComparison.Ordinal) ||
            source.MasterPackages is null ||
            source.MasterPackages.Count != ExpectedPackages.Count)
        {
            throw new InvalidOperationException(
                "The native-combat source revision is not the approved 7.4.0 snapshot.");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var package in source.MasterPackages)
        {
            if (!seen.Add(package.Key) ||
                !ExpectedPackages.TryGetValue(package.Key, out var expected) ||
                !string.Equals(package.RemotePath, expected.RemotePath, StringComparison.Ordinal) ||
                !string.Equals(
                    package.PackageVersion,
                    expected.PackageVersion,
                    StringComparison.Ordinal) ||
                !IsLowerHex(package.PackageSha512, 128) ||
                package.FileSize <= 0)
            {
                throw new InvalidOperationException(
                    $"Native-combat Master package '{package.Key}' is invalid.");
            }
        }

        if (!seen.SetEquals(ExpectedPackages.Keys))
        {
            throw new InvalidOperationException(
                "The native-combat Master package set is incomplete.");
        }
    }

    private static void ValidateBoundary(
        ExecutionBoundaryDocument boundary,
        IntegrityDocument integrity)
    {
        if (!string.Equals(boundary.Owner, ExpectedExecutionOwner, StringComparison.Ordinal) ||
            !string.Equals(
                boundary.EffectDetailDispatch,
                ExpectedEffectDispatch,
                StringComparison.Ordinal) ||
            !string.Equals(
                boundary.BuffInformationRelation,
                ExpectedBuffRelation,
                StringComparison.Ordinal) ||
            !string.Equals(
                boundary.ActiveSkillImageRelation,
                ExpectedActiveSkillImageRelation,
                StringComparison.Ordinal) ||
            !string.Equals(
                boundary.UnitDeclaredSkillRelation,
                ExpectedUnitSkillRelation,
                StringComparison.Ordinal) ||
            boundary.ServerDoesNotRecompute is not { Count: 8 } ||
            !string.Equals(
                integrity.MasterExecutionStatus,
                MasterExecutionStatus,
                StringComparison.Ordinal) ||
            !string.Equals(
                integrity.NativeRuntimeStatus,
                NativeRuntimeStatus,
                StringComparison.Ordinal) ||
            !string.Equals(
                integrity.PresentationResourceStatus,
                PresentationResourceStatus,
                StringComparison.Ordinal) ||
            integrity.MissingRequiredKeys is not { Count: 0 })
        {
            throw new InvalidOperationException(
                "The native-combat execution boundary is invalid.");
        }
    }

    private static void ValidateCounts(NativeCombatDependencyCounts counts)
    {
        if (counts.StageLedgerEntries != 423 ||
            counts.StageSourceExactMatches != 423 ||
            counts.CompleteStages != ExpectedCompleteStageCount ||
            counts.BlockedStages != ExpectedBlockedStageCount ||
            counts.EnemySkillGroups != 1243 ||
            counts.SkillAttackGroups != 141 ||
            counts.SkillGrowthGroups != 406 ||
            counts.SkillLevelGroups != 2 ||
            counts.UnitDeclaredSkills != 33 ||
            counts.UnitDeclaredSkillsOutsideEnemyRuntimeGroups != 10 ||
            counts.MissingRequiredKeys != 0)
        {
            throw new InvalidOperationException(
                "The native-combat dependency counts are invalid.");
        }

        foreach (var (table, expected) in ExpectedTableCounts)
        {
            if (counts.GetTableCount(table) != expected)
            {
                throw new InvalidOperationException(
                    $"Native-combat table '{table}' has an unexpected count.");
            }
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlySet<int>> ValidateTables(
        Dictionary<string, JsonElement> tables)
    {
        if (!tables.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(ExpectedTableCounts.Keys))
        {
            throw new InvalidOperationException(
                "The native-combat dependency table set is invalid.");
        }

        var result = new Dictionary<string, IReadOnlySet<int>>(StringComparer.Ordinal);
        foreach (var (table, expectedCount) in ExpectedTableCounts)
        {
            var element = tables[table];
            if (element.ValueKind != JsonValueKind.Array ||
                element.GetArrayLength() != expectedCount)
            {
                throw new InvalidOperationException(
                    $"Native-combat table '{table}' has an invalid row array.");
            }

            var ids = new HashSet<int>();
            foreach (var row in element.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object ||
                    !row.TryGetProperty("id", out var idNode) ||
                    idNode.ValueKind != JsonValueKind.String ||
                    !int.TryParse(
                        idNode.GetString(),
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out var id) ||
                    (id <= 0 && !(table == "skill_areas" && id == 0)) ||
                    !ids.Add(id))
                {
                    throw new InvalidOperationException(
                        $"Native-combat table '{table}' has an invalid or duplicate ID.");
                }
            }

            result.Add(table, ids);
        }

        return new ReadOnlyDictionary<string, IReadOnlySet<int>>(result);
    }

    private static void ValidateStages(
        List<StageDocument> stages,
        IReadOnlyList<int> expectedStageIds,
        IReadOnlyDictionary<string, IReadOnlySet<int>> tableIds)
    {
        if (stages.Count != ExpectedCompleteStageCount ||
            !stages.Select(stage => stage.StageId).SequenceEqual(expectedStageIds))
        {
            throw new InvalidOperationException(
                "The native-combat stage closures are incomplete or unsorted.");
        }

        foreach (var stage in stages)
        {
            if (stage.Integrity is null ||
                !string.Equals(
                    stage.Integrity.MasterExecutionStatus,
                    MasterExecutionStatus,
                    StringComparison.Ordinal) ||
                stage.Integrity.MissingRequiredKeys is not { Count: 0 } ||
                !IsSortedDistinctPositive(stage.EnemyIds) ||
                !IsSortedDistinctPositive(stage.StageMissionIds) ||
                !IsSortedDistinctPositive(stage.UnitIds) ||
                !IsSortedDistinctPositive(stage.EnemySkillGroupIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.EnemySkillRowIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.SkillIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.UnitDeclaredSkillIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.ActiveSkillIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.PassiveSkillIds, allowEmpty: true) ||
                stage.ActiveSkillImageIds is not { Count: 0 } ||
                !IsSortedDistinctPositive(stage.SkillAttackGroupIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.SkillStepIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.PassiveSkillAdditionIds, allowEmpty: true) ||
                stage.SkillStepAdditionIds is not { Count: 0 } ||
                !IsSortedDistinctPositive(stage.SkillEffectIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.SkillConditionIds, allowEmpty: true) ||
                !IsSortedDistinctNonNegative(stage.SkillAreaIds) ||
                !IsSortedDistinctPositive(stage.SkillGrowthGroupIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.SkillGrowthParameterIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.SkillLevelGroupIds, allowEmpty: true) ||
                !IsSortedDistinctPositive(stage.SkillLevelIds, allowEmpty: true))
            {
                throw new InvalidOperationException(
                    $"Native-combat stage {stage.StageId} has an invalid dependency list.");
            }
        }

        ValidateUnion(stages.Select(stage => stage.StageId), tableIds["stages"], "stages");
        ValidateUnion(stages.Select(stage => stage.EnemyDeckId), tableIds["enemy_decks"], "enemy_decks");
        ValidateUnion(stages.SelectMany(stage => stage.EnemyIds!), tableIds["enemies"], "enemies");
        ValidateUnion(
            stages.SelectMany(stage => stage.StageMissionIds!),
            tableIds["stage_missions"],
            "stage_missions");
        ValidateUnion(stages.SelectMany(stage => stage.UnitIds!), tableIds["units"], "units");
        ValidateUnion(
            stages.SelectMany(stage => stage.EnemySkillRowIds!),
            tableIds["enemy_skills"],
            "enemy_skills");
        ValidateUnion(stages.SelectMany(stage => stage.SkillIds!), tableIds["skills"], "skills");
        ValidateUnion(
            stages.SelectMany(stage => stage.SkillLevelIds!),
            tableIds["skill_levels"],
            "skill_levels");
        ValidateUnion(
            stages.SelectMany(stage => stage.ActiveSkillIds!),
            tableIds["active_skills"],
            "active_skills");
        ValidateUnion(
            stages.SelectMany(stage => stage.PassiveSkillIds!),
            tableIds["passive_skills"],
            "passive_skills");
        ValidateUnion(
            stages.SelectMany(stage => stage.PassiveSkillAdditionIds!),
            tableIds["passive_skill_additions"],
            "passive_skill_additions");
        ValidateUnion(
            stages.SelectMany(stage => stage.SkillStepIds!),
            tableIds["skill_steps"],
            "skill_steps");
        ValidateUnion(
            stages.SelectMany(stage => stage.SkillEffectIds!),
            tableIds["skill_effects"],
            "skill_effects");
        ValidateUnion(
            stages.SelectMany(stage => stage.SkillConditionIds!),
            tableIds["skill_conditions"],
            "skill_conditions");
        ValidateUnion(
            stages.SelectMany(stage => stage.SkillAreaIds!),
            tableIds["skill_areas"],
            "skill_areas");
        ValidateUnion(
            stages.SelectMany(stage => stage.SkillGrowthParameterIds!),
            tableIds["skill_growth_parameters"],
            "skill_growth_parameters");
    }

    private static void ValidateUnion(
        IEnumerable<int> values,
        IReadOnlySet<int> expected,
        string table)
    {
        if (!values.ToHashSet().SetEquals(expected))
        {
            throw new InvalidOperationException(
                $"Native-combat stage closures do not exactly cover table '{table}'.");
        }
    }

    private static bool IsSortedDistinctPositive(
        IReadOnlyList<int>? values,
        bool allowEmpty = false) =>
        values is not null &&
        (allowEmpty || values.Count > 0) &&
        values.All(value => value > 0) &&
        values.SequenceEqual(values.Distinct().Order());

    private static bool IsSortedDistinctNonNegative(IReadOnlyList<int>? values) =>
        values is { Count: > 0 } &&
        values.All(value => value >= 0) &&
        values.SequenceEqual(values.Distinct().Order());

    private static int UnionCount(
        IEnumerable<NativeCombatStageClosure> stages,
        Func<NativeCombatStageClosure, IReadOnlyList<int>> selector) =>
        stages.SelectMany(selector).Distinct().Count();

    private static bool IsLowerHex(string? value, int expectedLength) =>
        value is not null &&
        value.Length == expectedLength &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static IReadOnlyList<T> Freeze<T>(IEnumerable<T> values) =>
        Array.AsReadOnly(values.ToArray());

    private sealed record ExpectedPackage(string RemotePath, string PackageVersion);

    private sealed record ApprovedLocalizedPackage(
        string RemotePath,
        string PackageVersion,
        string PackageSha512,
        long FileSize);

    private sealed class CatalogDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;

        public string RevisionId { get; init; } = string.Empty;

        public string CatalogState { get; init; } = string.Empty;

        public SourceRevisionDocument? SourceRevision { get; init; }

        public ScopeDocument? Scope { get; init; }

        public ExecutionBoundaryDocument? ExecutionBoundary { get; init; }

        public IntegrityDocument? Integrity { get; init; }

        public NativeCombatDependencyCounts? Counts { get; init; }

        public List<StageDocument>? Stages { get; init; }

        public Dictionary<string, JsonElement>? Tables { get; init; }
    }

    private sealed class SourceRevisionDocument
    {
        public string ResourceSnapshotArchiveSha256 { get; init; } = string.Empty;

        public string MainlineStageLedgerRevision { get; init; } = string.Empty;

        public List<SourcePackageDocument>? MasterPackages { get; init; }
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
        public string Kind { get; init; } = string.Empty;

        public List<int>? CompleteStageIds { get; init; }

        public List<int>? BlockedStageIds { get; init; }
    }

    private sealed class ExecutionBoundaryDocument
    {
        public string Owner { get; init; } = string.Empty;

        public List<string>? ServerDoesNotRecompute { get; init; }

        public string EffectDetailDispatch { get; init; } = string.Empty;

        public string BuffInformationRelation { get; init; } = string.Empty;

        public string ActiveSkillImageRelation { get; init; } = string.Empty;

        public string UnitDeclaredSkillRelation { get; init; } = string.Empty;
    }

    private sealed class IntegrityDocument
    {
        public string MasterExecutionStatus { get; init; } = string.Empty;

        public string NativeRuntimeStatus { get; init; } = string.Empty;

        public string PresentationResourceStatus { get; init; } = string.Empty;

        public List<string>? MissingRequiredKeys { get; init; }
    }

    private sealed class StageDocument
    {
        public int StageId { get; init; }

        public int EnemyDeckId { get; init; }

        public List<int>? EnemyIds { get; init; }

        public List<int>? StageMissionIds { get; init; }

        public List<int>? UnitIds { get; init; }

        public List<int>? EnemySkillGroupIds { get; init; }

        public List<int>? EnemySkillRowIds { get; init; }

        public List<int>? SkillIds { get; init; }

        public List<int>? UnitDeclaredSkillIds { get; init; }

        public List<int>? ActiveSkillIds { get; init; }

        public List<int>? PassiveSkillIds { get; init; }

        public List<int>? ActiveSkillImageIds { get; init; }

        public List<int>? SkillAttackGroupIds { get; init; }

        public List<int>? SkillStepIds { get; init; }

        public List<int>? PassiveSkillAdditionIds { get; init; }

        public List<int>? SkillStepAdditionIds { get; init; }

        public List<int>? SkillEffectIds { get; init; }

        public List<int>? SkillConditionIds { get; init; }

        public List<int>? SkillAreaIds { get; init; }

        public List<int>? SkillGrowthGroupIds { get; init; }

        public List<int>? SkillGrowthParameterIds { get; init; }

        public List<int>? SkillLevelGroupIds { get; init; }

        public List<int>? SkillLevelIds { get; init; }

        public StageIntegrityDocument? Integrity { get; init; }
    }

    private sealed class StageIntegrityDocument
    {
        public string MasterExecutionStatus { get; init; } = string.Empty;

        public List<string>? MissingRequiredKeys { get; init; }
    }
}

public sealed record NativeCombatDependencySourceRevision(
    string ResourceSnapshotArchiveSha256,
    string MainlineStageLedgerRevision,
    IReadOnlyList<NativeCombatDependencySourcePackage> MasterPackages);

public sealed record NativeCombatDependencySourcePackage(
    string Key,
    string RemotePath,
    string PackageVersion,
    string PackageSha512,
    long FileSize);

public sealed record NativeCombatStageClosure(
    int StageId,
    int EnemyDeckId,
    IReadOnlyList<int> EnemyIds,
    IReadOnlyList<int> StageMissionIds,
    IReadOnlyList<int> UnitIds,
    IReadOnlyList<int> EnemySkillGroupIds,
    IReadOnlyList<int> EnemySkillRowIds,
    IReadOnlyList<int> SkillIds,
    IReadOnlyList<int> UnitDeclaredSkillIds,
    IReadOnlyList<int> ActiveSkillIds,
    IReadOnlyList<int> PassiveSkillIds,
    IReadOnlyList<int> ActiveSkillImageIds,
    IReadOnlyList<int> SkillAttackGroupIds,
    IReadOnlyList<int> SkillStepIds,
    IReadOnlyList<int> PassiveSkillAdditionIds,
    IReadOnlyList<int> SkillStepAdditionIds,
    IReadOnlyList<int> SkillEffectIds,
    IReadOnlyList<int> SkillConditionIds,
    IReadOnlyList<int> SkillAreaIds,
    IReadOnlyList<int> SkillGrowthGroupIds,
    IReadOnlyList<int> SkillGrowthParameterIds,
    IReadOnlyList<int> SkillLevelGroupIds,
    IReadOnlyList<int> SkillLevelIds);

public sealed record NativeCombatAggregateCounts(
    int Stages,
    int Enemies,
    int Units,
    int EnemySkillGroups,
    int EnemySkillRows,
    int Skills,
    int ActiveSkills,
    int PassiveSkills,
    int SkillSteps,
    int SkillEffects,
    int SkillConditions,
    int SkillAreas);

public sealed class NativeCombatDependencyCounts
{
    public int StageLedgerEntries { get; init; }

    public int StageSourceExactMatches { get; init; }

    public int CompleteStages { get; init; }

    public int BlockedStages { get; init; }

    public int EnemySkillGroups { get; init; }

    public int SkillAttackGroups { get; init; }

    public int SkillGrowthGroups { get; init; }

    public int SkillLevelGroups { get; init; }

    public int UnitDeclaredSkills { get; init; }

    public int UnitDeclaredSkillsOutsideEnemyRuntimeGroups { get; init; }

    public int MissingRequiredKeys { get; init; }

    public int Stages { get; init; }

    public int EnemyDecks { get; init; }

    public int Enemies { get; init; }

    public int StageMissions { get; init; }

    public int Units { get; init; }

    public int EnemySkills { get; init; }

    public int Skills { get; init; }

    public int SkillLevels { get; init; }

    public int ActiveSkills { get; init; }

    public int ActiveSkillImages { get; init; }

    public int PassiveSkills { get; init; }

    public int PassiveSkillAdditions { get; init; }

    public int SkillSteps { get; init; }

    public int SkillStepAdditions { get; init; }

    public int SkillEffects { get; init; }

    public int SkillConditions { get; init; }

    public int SkillAreas { get; init; }

    public int SkillGrowthParameters { get; init; }

    public int BuffInformations { get; init; }

    public int GetTableCount(string table) => table switch
    {
        "stages" => Stages,
        "enemy_decks" => EnemyDecks,
        "enemies" => Enemies,
        "stage_missions" => StageMissions,
        "units" => Units,
        "enemy_skills" => EnemySkills,
        "skills" => Skills,
        "skill_levels" => SkillLevels,
        "active_skills" => ActiveSkills,
        "active_skill_images" => ActiveSkillImages,
        "passive_skills" => PassiveSkills,
        "passive_skill_additions" => PassiveSkillAdditions,
        "skill_steps" => SkillSteps,
        "skill_step_additions" => SkillStepAdditions,
        "skill_effects" => SkillEffects,
        "skill_conditions" => SkillConditions,
        "skill_areas" => SkillAreas,
        "skill_growth_parameters" => SkillGrowthParameters,
        "buff_informations" => BuffInformations,
        _ => throw new ArgumentOutOfRangeException(nameof(table), table, null)
    };
}
