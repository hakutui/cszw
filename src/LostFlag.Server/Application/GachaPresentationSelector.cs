using System.Security.Cryptography;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed class CryptographicGachaPresentationRandomSource : IGachaPresentationRandomSource
{
    public int GetInt32(int exclusiveUpperBound) => RandomNumberGenerator.GetInt32(exclusiveUpperBound);
}

/// <summary>
/// Selects presentation after settlement. It is intentionally unable to change
/// acquisition results and only observes first-acquired Unit records.
/// </summary>
public sealed class GachaPresentationSelector
{
    private readonly GachaPresentationCatalog catalog;
    private readonly IGachaPresentationRandomSource random;

    public GachaPresentationSelector(
        GachaPresentationCatalog catalog,
        IGachaPresentationRandomSource? random = null)
    {
        this.catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        this.random = random ?? new CryptographicGachaPresentationRandomSource();
    }

    public GachaPresentationSelection Select(NormalGachaAlphaSettlement settlement)
    {
        ArgumentNullException.ThrowIfNull(settlement);
        if (!catalog.TryGet(settlement.PoolId, settlement.PoolRevision, out var pool))
        {
            return CreateSelection(settlement, []);
        }

        var acquiredPickups = settlement.PrizeAcquisitions
            .Where(acquisition =>
                acquisition.Kind == NormalGachaAlphaAcquisitionKind.Unit &&
                acquisition.CharacterVariationId is > 0 &&
                pool.PickupCharacterVariationIds.Contains(acquisition.CharacterVariationId.Value))
            .OrderBy(acquisition => acquisition.DrawIndex)
            .GroupBy(acquisition => acquisition.CharacterVariationId!.Value)
            .Select(group => group.First())
            .ToArray();
        if (acquiredPickups.Length == 0)
        {
            return CreateSelection(settlement, []);
        }

        var unusedGenericMovieKeys = pool.GenericMovieKeys.ToList();
        var clips = new List<GachaPresentationClip>();
        foreach (var acquisition in acquiredPickups)
        {
            var characterVariationId = acquisition.CharacterVariationId!.Value;
            if (pool.CharacterPvs.TryGetValue(characterVariationId, out var specificMovieKey))
            {
                clips.Add(new GachaPresentationClip(
                    acquisition.DrawIndex,
                    characterVariationId,
                    specificMovieKey));
                continue;
            }

            if (unusedGenericMovieKeys.Count == 0)
            {
                continue;
            }

            var selectedIndex = random.GetInt32(unusedGenericMovieKeys.Count);
            if (selectedIndex < 0 || selectedIndex >= unusedGenericMovieKeys.Count)
            {
                throw new InvalidOperationException("The gacha presentation random source returned an out-of-range value.");
            }

            var movieKey = unusedGenericMovieKeys[selectedIndex];
            unusedGenericMovieKeys.RemoveAt(selectedIndex);
            clips.Add(new GachaPresentationClip(
                acquisition.DrawIndex,
                characterVariationId,
                movieKey));
        }

        return CreateSelection(settlement, clips);
    }

    // An explicit empty queue tells the upgraded client to skip stock random
    // PVs. An absent extension is reserved for legacy deployments/replays.
    private GachaPresentationSelection CreateSelection(
        NormalGachaAlphaSettlement settlement,
        IReadOnlyList<GachaPresentationClip> clips) => new(
            Guid.NewGuid(),
            settlement.PoolId,
            settlement.PoolRevision,
            catalog.Revision,
            clips);
}
