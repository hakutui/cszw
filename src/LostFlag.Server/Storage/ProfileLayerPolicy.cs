using LostFlag.Server.Application;
using LostFlag.Server.Endpoints;

namespace LostFlag.Server.Storage;

/// <summary>Profile-only art eligibility and versioned layer limits; grants no units.</summary>
internal static class ProfileLayerPolicy
{
    public const int TenLayerClientVersion = 203;
    public const int MaximumLayers = 10;
    private static readonly Lazy<AlphaPlayableUnitCatalog> Catalog = new(() =>
        AlphaPlayableUnitCatalog.LoadFromContentRoot(AppContext.BaseDirectory));

    public static int ReadViewerVersion(IHttpContextAccessor? accessor) =>
        accessor?.HttpContext is { } context ? ClientVersionFilter.ReadVersion(context.Request) : 0;

    public static int LayerLimit(int clientVersion) =>
        clientVersion >= TenLayerClientVersion ? MaximumLayers : 3;

    public static bool CanSave(PlayerProfileSettingRecord profile, int clientVersion) =>
        profile.HasValidShape && profile.Characters.Count <= LayerLimit(clientVersion) &&
        profile.Characters.All(character => character.LayerType < LayerLimit(clientVersion));

    public static bool IsPlayableArt(AlphaPlayableUnit unit) =>
        unit.SourceIsNotPlayable == 0 && unit.CharacterTextureId > 0 &&
        unit.ResourceClosure.CharacterTexturePresent &&
        !string.IsNullOrWhiteSpace(unit.ResourcePaths.CharacterTexture);

    public static bool IsPlayableArt(int unitId) =>
        Catalog.Value.TryGetUnit(unitId, out var unit) && unit is not null && IsPlayableArt(unit);
}
