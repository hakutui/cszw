namespace LostFlag.Server.Application;

public sealed record MainlineUnitResourceIdentity(
    int EnemyVariationId,
    int CharacterVariationId,
    int ModelId);

public sealed record MainlineResourcePackageEvidence(
    string PackageName,
    int PackageVersion,
    long CacheByteLength);

public static class MainlineQ502ResourceEvidenceCatalog
{
    public const string RevisionId = "mainline-q502-resource-identity-47200/v1";
    public const int PackageVersion = 47200;
    public const long TotalCacheBytes = 18_891_313;

    public static IReadOnlyList<MainlineUnitResourceIdentity> UnitIdentities { get; } =
        Array.AsReadOnly<MainlineUnitResourceIdentity>(
        [
            new(17010127, 170101, 70101),
            new(17030127, 170301, 70301),
            new(7170127, 71701, 71701),
            new(7180127, 71801, 71801)
        ]);

    public static IReadOnlyList<MainlineResourcePackageEvidence> Packages { get; } =
        Array.AsReadOnly<MainlineResourcePackageEvidence>(
        [
            new("Stage_st0130000", PackageVersion, 8_972_599),
            new("Sound_Bgm_05001", PackageVersion, 2_503_696),
            new("Sound_SEME_320013", PackageVersion, 12_082),
            new("CharacterTex_0071701", PackageVersion, 641_614),
            new("UnitParts_CharacterMaterial_ch71701", PackageVersion, 159_812),
            new("UnitParts_CharacterModel_ch71701", PackageVersion, 587_973),
            new("Effect_Character_ch71701", PackageVersion, 223_100),
            new("CharacterTex_0071801", PackageVersion, 260_441),
            new("UnitParts_CharacterMaterial_ch71801", PackageVersion, 159_570),
            new("UnitParts_CharacterModel_ch71801", PackageVersion, 551_508),
            new("Effect_Character_ch71801", PackageVersion, 331_311),
            new("CharacterTex_0170101", PackageVersion, 165_797),
            new("UnitParts_CharacterMaterial_ch70101", PackageVersion, 615_148),
            new("UnitParts_CharacterModel_ch70101", PackageVersion, 637_765),
            new("Effect_Character_ch70101", PackageVersion, 296_833),
            new("CharacterTex_0170301", PackageVersion, 459_732),
            new("UnitParts_CharacterMaterial_ch70301", PackageVersion, 568_058),
            new("UnitParts_CharacterModel_ch70301", PackageVersion, 955_064),
            new("Effect_Character_ch70301", PackageVersion, 789_210)
        ]);

    public static void Validate(IReadOnlyCollection<int> stageEnemyVariationIds)
    {
        var expectedEnemyVariationIds = UnitIdentities
            .Select(identity => identity.EnemyVariationId)
            .OrderBy(id => id)
            .ToArray();
        var actualEnemyVariationIds = stageEnemyVariationIds
            .Distinct()
            .OrderBy(id => id)
            .ToArray();
        if (!actualEnemyVariationIds.SequenceEqual(expectedEnemyVariationIds))
        {
            throw new InvalidOperationException(
                "Q502 enemy variations do not match the frozen resource identity catalog.");
        }

        var expectedPackageNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "Stage_st0130000",
            "Sound_Bgm_05001",
            "Sound_SEME_320013"
        };
        foreach (var identity in UnitIdentities)
        {
            expectedPackageNames.Add($"CharacterTex_{identity.CharacterVariationId:D7}");
            expectedPackageNames.Add(
                $"UnitParts_CharacterMaterial_ch{identity.ModelId:D5}");
            expectedPackageNames.Add($"UnitParts_CharacterModel_ch{identity.ModelId:D5}");
            expectedPackageNames.Add($"Effect_Character_ch{identity.ModelId:D5}");
        }

        var actualPackageNames = Packages
            .Select(package => package.PackageName)
            .ToHashSet(StringComparer.Ordinal);
        if (Packages.Count != 19 ||
            actualPackageNames.Count != Packages.Count ||
            !actualPackageNames.SetEquals(expectedPackageNames) ||
            Packages.Any(package => package.PackageVersion != PackageVersion) ||
            Packages.Any(package => package.CacheByteLength <= 0) ||
            Packages.Sum(package => package.CacheByteLength) != TotalCacheBytes)
        {
            throw new InvalidOperationException(
                "Q502 package identities or immutable cache-byte evidence have drifted.");
        }
    }
}
