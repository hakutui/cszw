using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaPresentationSelectorTests
{
    [Fact]
    public void SelectUsesOnlyFirstUnitAcquisitionsAndSpecificMappings()
    {
        var selector = new GachaPresentationSelector(
            Catalog(
                """
                "character_pvs": { "901": "character_901_pv" }
                """),
            new SequenceRandomSource());
        var selection = selector.Select(Settlement(
            Acquisition(8, 901, NormalGachaAlphaAcquisitionKind.DuplicateSegment),
            Acquisition(4, 901, NormalGachaAlphaAcquisitionKind.Equipment),
            Acquisition(3, 901, NormalGachaAlphaAcquisitionKind.Unit),
            Acquisition(1, 901, NormalGachaAlphaAcquisitionKind.Unit)));

        var clip = Assert.Single(selection!.Clips);
        Assert.Equal(1, clip.DrawIndex);
        Assert.Equal(901, clip.CharacterVariationId);
        Assert.Equal("character_901_pv", clip.MovieKey);
    }

    [Fact]
    public void SelectUsesTwoGenericMoviesWithoutReplacementAndKeepsAwardOrder()
    {
        var selector = new GachaPresentationSelector(
            Catalog("\"character_pvs\": {}"),
            new SequenceRandomSource(0, 0));
        var selection = selector.Select(Settlement(
            Acquisition(7, 901, NormalGachaAlphaAcquisitionKind.Unit),
            Acquisition(5, 1401, NormalGachaAlphaAcquisitionKind.Unit),
            Acquisition(3, 4801, NormalGachaAlphaAcquisitionKind.Unit)));

        Assert.Equal(
            new[] { "3:gacha_movie_001", "5:gacha_movie_002" },
            selection!.Clips.Select(clip => $"{clip.DrawIndex}:{clip.MovieKey}"));

        var laterOrder = selector.Select(Settlement(
            Acquisition(0, 901, NormalGachaAlphaAcquisitionKind.Unit)));
        Assert.Equal("gacha_movie_001", Assert.Single(laterOrder!.Clips).MovieKey);
    }

    [Fact]
    public void SelectRequiresExactPoolRevisionAndDoesNotMakeEveryRareUnitUp()
    {
        var selector = new GachaPresentationSelector(
            Catalog("\"character_pvs\": {}"),
            new SequenceRandomSource(0));

        Assert.Empty(selector.Select(Settlement(
            Acquisition(0, 7777, NormalGachaAlphaAcquisitionKind.Unit))).Clips);
        Assert.Empty(selector.Select(Settlement(
            Acquisition(0, 901, NormalGachaAlphaAcquisitionKind.Unit),
            poolRevision: "master-57201/pool-30003")).Clips);
    }

    [Fact]
    public void SpecificPvDoesNotConsumeGenericBudgetAndEmptyQueuesRemainExplicit()
    {
        var selector = new GachaPresentationSelector(
            Catalog("\"character_pvs\": {\"1401\": \"character_1401_pv\"}"),
            new SequenceRandomSource(1, 0));
        var selection = selector.Select(Settlement(
            Acquisition(0, 901, NormalGachaAlphaAcquisitionKind.Unit),
            Acquisition(1, 1401, NormalGachaAlphaAcquisitionKind.Unit),
            Acquisition(2, 4801, NormalGachaAlphaAcquisitionKind.Unit)));
        Assert.Equal(new[] { "gacha_movie_002", "character_1401_pv", "gacha_movie_001" },
            selection.Clips.Select(clip => clip.MovieKey));
        var empty = selector.Select(Settlement(
            Acquisition(0, 901, NormalGachaAlphaAcquisitionKind.DuplicateSegment),
            Acquisition(1, 4801, NormalGachaAlphaAcquisitionKind.Equipment)));
        Assert.Empty(empty.Clips);
        Assert.NotEqual(Guid.Empty, empty.PresentationId);
        Assert.NotNull(empty.ToJsonObject()["clips"]);
    }

    private static GachaPresentationCatalog Catalog(string presentationProperties) =>
        GachaPresentationCatalog.Parse(
            """
            {
              "version": 1,
              "revision": "test-revision",
              "fallback_selection": "random_without_replacement",
              "pools": [
                {
                  "pool_id": 30002,
                  "pool_revision": "master-57201/pool-30002",
                  "pickup_character_variation_ids": [901, 1401, 4801],
            """ + presentationProperties +
            """
            ,
                  "generic_movie_keys": ["gacha_movie_001", "gacha_movie_002"]
                }
              ]
            }
            """);

    private static NormalGachaAlphaSettlement Settlement(
        params NormalGachaAlphaPrizeAcquisition[] acquisitions) =>
        Settlement(acquisitions, "master-57201/pool-30002");

    private static NormalGachaAlphaSettlement Settlement(
        NormalGachaAlphaPrizeAcquisition acquisition,
        string poolRevision) =>
        Settlement(new[] { acquisition }, poolRevision);

    private static NormalGachaAlphaSettlement Settlement(
        IReadOnlyList<NormalGachaAlphaPrizeAcquisition> acquisitions,
        string poolRevision) =>
        new(
            1,
            30002,
            poolRevision,
            3000202,
            3000,
            DateTimeOffset.UnixEpoch,
            PlayerAssetBalances.Empty,
            PlayerAssetBalances.Empty,
            acquisitions);

    private static NormalGachaAlphaPrizeAcquisition Acquisition(
        int drawIndex,
        int characterVariationId,
        NormalGachaAlphaAcquisitionKind kind) =>
        new(
            drawIndex,
            drawIndex + 1,
            3,
            1,
            characterVariationId,
            null,
            null,
            kind,
            2102,
            characterVariationId,
            1,
            null);

    private sealed class SequenceRandomSource(params int[] values) : IGachaPresentationRandomSource
    {
        private readonly Queue<int> values = new(values);

        public int GetInt32(int exclusiveUpperBound) => values.Count == 0 ? 0 : values.Dequeue();
    }
}
