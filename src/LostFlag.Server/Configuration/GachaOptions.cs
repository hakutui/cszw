namespace LostFlag.Server.Configuration;

public sealed class GachaOptions
{
    public const string SectionName = "Gacha";
    public const string AlphaRevision = "lostflag-normal-gacha-master-57201/v1";

    internal const bool NormalGachaProtocolImplementationReady = true;

    public bool EnablePublishedNormalGacha { get; init; }

    // Live configuration switch. Disabled draws preserve, but do not advance, counters.
    public bool EnablePickupPity { get; init; }

    // Native Unity timelines and OBB movies are the default. Enable only for
    // explicitly validated custom PV delivery; an empty queue also overrides native.
    public bool EnableCustomPresentation { get; init; }

    // Optional native-presentation override while custom delivery is enabled.
    // Only new responses change; persisted draw replays retain their frozen JSON.
    public long? LegacyPresentationUserId { get; init; }

    // Fail-closed by default: an unverified client closure (mismatched release
    // binding or an unverified RequiredComponent) blocks content publication.
    // Set to false only to knowingly downgrade the gate; suppressed blockers
    // are then logged as explicit warnings instead of silently passing.
    public bool RequireClientClosure { get; init; } = true;

    public string PublishedAlphaRevision { get; init; } = string.Empty;

    public NormalGachaFixtureDefinition? PublishedFixture { get; init; }

    public bool CanEnablePublishedNormalGacha() =>
        !EnablePublishedNormalGacha ||
        NormalGachaProtocolImplementationReady &&
        !string.IsNullOrWhiteSpace(PublishedAlphaRevision) &&
        PublishedAlphaRevision.Length <= 120 &&
        PublishedAlphaRevision.All(character => character <= 0x7f);

    public bool IsAlphaPublicationEnabled =>
        EnablePublishedNormalGacha && CanEnablePublishedNormalGacha();
}

public sealed class NormalGachaFixtureDefinition
{
    public string Revision { get; init; } = string.Empty;

    public int GachaId { get; init; }

    public int GachaButtonId { get; init; }

    public int CostAnyType { get; init; }

    public int CostAnyId { get; init; }

    public int CostAmount { get; init; }

    public string CapturedTopResponseFixture { get; init; } = string.Empty;

    public string CapturedPlayRequestFixture { get; init; } = string.Empty;

    public string CapturedPlayResponseFixture { get; init; } = string.Empty;

    public List<string> ResourcePackagePaths { get; init; } = [];

    public bool HasCompleteEvidenceTuple() =>
        !string.IsNullOrWhiteSpace(Revision) &&
        GachaId > 0 &&
        GachaId != 40001 &&
        GachaButtonId > 0 &&
        GachaButtonId != 4000101 &&
        CostAnyType > 0 &&
        CostAnyId > 0 &&
        CostAmount > 0 &&
        !string.IsNullOrWhiteSpace(CapturedTopResponseFixture) &&
        !string.IsNullOrWhiteSpace(CapturedPlayRequestFixture) &&
        !string.IsNullOrWhiteSpace(CapturedPlayResponseFixture) &&
        ResourcePackagePaths.Count > 0 &&
        ResourcePackagePaths.All(path => !string.IsNullOrWhiteSpace(path)) &&
        ResourcePackagePaths.Distinct(StringComparer.Ordinal).Count() ==
        ResourcePackagePaths.Count;
}
