using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

public sealed record GachaPresentationCatalogDocument(
    int Version,
    string? Revision,
    string? FallbackSelection,
    IReadOnlyList<GachaPresentationPoolDocument>? Pools);

public sealed record GachaPresentationPoolDocument(
    int PoolId,
    string? PoolRevision,
    IReadOnlyList<int>? PickupCharacterVariationIds,
    IReadOnlyDictionary<int, string>? CharacterPvs,
    IReadOnlyList<string>? GenericMovieKeys);

public sealed record GachaPresentationPool(
    int PoolId,
    string PoolRevision,
    IReadOnlySet<int> PickupCharacterVariationIds,
    IReadOnlyDictionary<int, string> CharacterPvs,
    IReadOnlyList<string> GenericMovieKeys);

public interface IGachaPresentationRandomSource
{
    int GetInt32(int exclusiveUpperBound);
}

public sealed record GachaPresentationClip(
    int DrawIndex,
    int CharacterVariationId,
    string MovieKey);

public sealed record GachaPresentationSelection(
    Guid PresentationId,
    int PoolId,
    string PoolRevision,
    string PresentationRevision,
    IReadOnlyList<GachaPresentationClip> Clips)
{
    public JsonObject ToJsonObject()
    {
        var clips = new JsonArray();
        foreach (var clip in Clips)
        {
            clips.Add(new JsonObject
            {
                ["draw_index"] = clip.DrawIndex,
                ["character_variation_id"] = clip.CharacterVariationId,
                ["movie_key"] = clip.MovieKey
            });
        }

        return new JsonObject
        {
            ["version"] = 1,
            ["presentation_id"] = PresentationId.ToString("D"),
            ["pool_id"] = PoolId,
            ["pool_revision"] = PoolRevision,
            ["presentation_revision"] = PresentationRevision,
            ["clips"] = clips
        };
    }
}
