using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaPickupPityTests
{
    private static readonly string Root = FindRoot();
    private static readonly LaunchGachaPool Pool = LaunchGachaCatalog.LoadFromContentRoot(Root).Find(30003)!;
    private static readonly AlphaPlayableUnitCatalog Units = AlphaPlayableUnitCatalog.LoadFromContentRoot(Root);
    private static readonly NormalGachaPoolRevision Revision = Pool.ToRevision();
    private static readonly NormalGachaAlphaPrizeRoll Miss = Prize(NormalGachaPrizeTier.EquipmentOneStar, false);
    private static readonly NormalGachaAlphaPrizeRoll UpMirror = Prize(NormalGachaPrizeTier.EquipmentThreeStar, true);
    private static readonly NormalGachaAlphaPrizeRoll UpCharacter = Prize(NormalGachaPrizeTier.CharacterThreeStar, true);

    [Fact]
    public void HistoricalReceiptWithoutPityFieldStillDeserializes()
    {
        var receipt = new NormalGachaAlphaSettlement(1, 30003, Revision.Id, 3000301, 300,
            DateTimeOffset.UtcNow, PlayerAssetBalances.Empty, PlayerAssetBalances.Empty, []);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = JsonSerializer.SerializeToNode(receipt, options)!.AsObject();
        old.Remove("pity");
        Assert.Null(old.Deserialize<NormalGachaAlphaSettlement>(options)!.Pity);
    }

    [Fact]
    public void TenPullCrossingOnlyMirrorLimitGuaranteesItsLastDraw()
    {
        var result = Apply(new(115, 115), Enumerable.Repeat(Miss, 10).ToArray());
        Assert.Equal(new[] { 10 }, result.Snapshot.GuaranteedDrawIndexes);
        Assert.Equal(UpMirror, result.Prizes[9]);
        Assert.Equal(new GachaPityState(0, 125), result.Snapshot.After);
    }

    [Fact]
    public void TwoHundredFiftyMissesGuarantee125Then249Then250AndTenPullIsSequential()
    {
        var all = Apply(new(), Enumerable.Repeat(Miss, 250).ToArray());
        Assert.Equal("pickup-mirror125-character250/v3", all.Snapshot.Policy);
        Assert.Equal(new[] { 125, 249, 250 }, all.Snapshot.GuaranteedDrawIndexes);
        Assert.Equal(new GachaPityState(1, 0), all.Snapshot.After);
        Assert.Equal(250, all.Prizes.Count);
        var ten = Apply(new(115, 240), Enumerable.Repeat(Miss, 10).ToArray());
        Assert.Equal(new[] { 9, 10 }, ten.Snapshot.GuaranteedDrawIndexes);
        Assert.Equal(new GachaPityState(1, 0), ten.Snapshot.After);
        Assert.Equal(NormalGachaAlphaPrizeKind.Equipment, ten.Prizes[8].PrizeKind);
        Assert.Equal(NormalGachaAlphaPrizeKind.Unit, ten.Prizes[9].PrizeKind);
        Assert.Equal(NormalGachaAlphaPrizeKind.Equipment, all.Prizes[124].PrizeKind);
        Assert.Equal(NormalGachaAlphaPrizeKind.Equipment, all.Prizes[248].PrizeKind);
        Assert.Equal(NormalGachaAlphaPrizeKind.Unit, all.Prizes[249].PrizeKind);
    }

    [Theory]
    [InlineData(NormalGachaPrizeTier.EquipmentThreeStar, 0, 249)]
    [InlineData(NormalGachaPrizeTier.CharacterThreeStar, 124, 0)]
    public void NaturalUpResolvesPreCollisionWithoutForcingAnotherPrize(NormalGachaPrizeTier tier, int mirrors, int characters)
    {
        var natural = Prize(tier, true);
        var result = GachaPickupPity.Apply(Revision, new(123, 248), [natural], _ => throw new Exception("Unexpected guarantee"));
        Assert.Equal(natural, Assert.Single(result.Prizes));
        Assert.Equal(new GachaPityState(mirrors, characters), result.Snapshot.After);
        Assert.Empty(result.Snapshot.GuaranteedDrawIndexes);
    }

    [Theory]
    [InlineData(NormalGachaPrizeTier.EquipmentThreeStar)]
    [InlineData(NormalGachaPrizeTier.CharacterThreeStar)]
    [InlineData(NormalGachaPrizeTier.EquipmentTwoStar)]
    [InlineData(NormalGachaPrizeTier.CharacterTwoStar)]
    public void NonUpGoldAndLowRaritiesDoNotReset(NormalGachaPrizeTier tier)
    {
        var natural = Prize(tier, false);
        // Even a historical silver/2-star pickup flag must not make it eligible.
        var pool = Pool with { Boxes = Pool.Boxes.Select(b => b with { Prizes = b.Prizes.Select(p =>
            p.GachaPrizeId == natural.SourcePrizeId && natural.Rarity < 3 ? p with { PickupType = 1 } : p).ToArray() }).ToArray() };
        var result = GachaPickupPity.Apply(pool.ToRevision(), new(20, 40), [natural], _ => throw new Exception());
        Assert.Equal(new GachaPityState(21, 41), result.Snapshot.After);
    }

    [Theory]
    [InlineData(124, 21, NormalGachaAlphaPrizeKind.Equipment, 0, 22)]
    [InlineData(23, 249, NormalGachaAlphaPrizeKind.Unit, 24, 0)]
    public void HardGuaranteeOnlyResetsFinalPrize(int mirrors, int characters, NormalGachaAlphaPrizeKind due, int afterMirror, int afterCharacter)
    {
        var opposite = Prize(due == NormalGachaAlphaPrizeKind.Unit
            ? NormalGachaPrizeTier.EquipmentThreeStar : NormalGachaPrizeTier.CharacterThreeStar, true);
        var result = Apply(new(mirrors, characters), [opposite]);
        Assert.Equal(due, Assert.Single(result.Prizes).PrizeKind);
        Assert.Equal(new GachaPityState(afterMirror, afterCharacter), result.Snapshot.After);
    }

    [Theory]
    [InlineData(149, 299)] [InlineData(-1, 0)] [InlineData(0, -1)] [InlineData(150, 0)] [InlineData(0, 300)]
    public void InvalidCountersFailClosed(int mirrors, int characters) =>
        Assert.Throws<InvalidOperationException>(() => Apply(new(mirrors, characters), [Prize(NormalGachaPrizeTier.EquipmentOneStar, false)]));

    [Theory]
    [InlineData(124, 249)]
    [InlineData(124, 250)]
    [InlineData(149, 298)]
    [InlineData(148, 299)]
    public void LegacyOverdueCountersGuaranteeCharacterThenMirrorWithoutLosingProgress(int mirrors, int characters)
    {
        var before = new GachaPityState(mirrors, characters);
        var character = Apply(before, [Miss]);
        Assert.Equal(before, character.Snapshot.Before);
        Assert.Equal(UpCharacter, Assert.Single(character.Prizes));
        Assert.Equal(new GachaPityState(Math.Min(mirrors + 1, 149), 0), character.Snapshot.After);
        Assert.Equal(new[] { 1 }, character.Snapshot.GuaranteedDrawIndexes);
        var mirror = Apply(character.Snapshot.After, [Miss]);
        Assert.Equal(UpMirror, Assert.Single(mirror.Prizes));
        Assert.Equal(new GachaPityState(0, 1), mirror.Snapshot.After);
        Assert.Equal(new[] { 1 }, mirror.Snapshot.GuaranteedDrawIndexes);
    }

    [Fact]
    public void AllLegalLegacyStatesRemainValidAndResolveOverdueCategoriesWithinTwoMisses()
    {
        IReadOnlyList<NormalGachaAlphaPrizeRoll> misses = [Miss, Miss];
        IReadOnlyList<NormalGachaAlphaPrizeRoll> singleMiss = [Miss];
        var checkedStates = 0;
        for (var mirrors = 0; mirrors <= 149; mirrors++)
        for (var characters = 0; characters <= 299; characters++)
        {
            if (mirrors == 149 && characters == 299) continue;
            var before = new GachaPityState(mirrors, characters);
            var first = Apply(before, singleMiss);
            var result = Apply(before, misses);
            Assert.Equal(before, result.Snapshot.Before);
            GachaPickupPity.Validate(first.Snapshot.After);
            GachaPickupPity.Validate(result.Snapshot.After);
            Assert.InRange(result.Snapshot.After.MirrorMisses, 0, 149);
            Assert.InRange(result.Snapshot.After.CharacterMisses, 0, 299);
            if (characters >= 249) Assert.Equal(UpCharacter, first.Prizes[0]);
            if (mirrors >= 123) Assert.Contains(UpMirror, result.Prizes);
            if (characters >= 248) Assert.Contains(UpCharacter, result.Prizes);
            if (mirrors < 122 && characters < 247)
            {
                Assert.Empty(result.Snapshot.GuaranteedDrawIndexes);
                Assert.Equal(new GachaPityState(mirrors + 2, characters + 2), result.Snapshot.After);
            }
            checkedStates++;
        }
        Assert.Equal(44999, checkedStates);
    }

    [Theory]
    [InlineData(NormalGachaPrizeTier.EquipmentThreeStar, 99, 21, 0, 22)]
    [InlineData(NormalGachaPrizeTier.CharacterThreeStar, 23, 199, 24, 0)]
    [InlineData(NormalGachaPrizeTier.EquipmentThreeStar, 149, 21, 0, 22)]
    [InlineData(NormalGachaPrizeTier.CharacterThreeStar, 23, 299, 24, 0)]
    public void EligibleNaturalUpAtCurrentOrLegacyLimitNeedsNoReplacement(NormalGachaPrizeTier tier,
        int mirrors, int characters, int afterMirror, int afterCharacter)
    {
        var natural = Prize(tier, true);
        var result = GachaPickupPity.Apply(Revision, new(mirrors, characters), [natural],
            _ => throw new Exception("Natural UP must satisfy the guarantee"));
        Assert.Equal(natural, Assert.Single(result.Prizes));
        Assert.Empty(result.Snapshot.GuaranteedDrawIndexes);
        Assert.Equal(new GachaPityState(afterMirror, afterCharacter), result.Snapshot.After);
    }

    [Fact]
    public void ConditionalPickupWeightsIncludeBoxWeightsAndNonUpMass()
    {
        var source = Pool.Boxes.Single(b => b.Tier == NormalGachaPrizeTier.CharacterThreeStar);
        var p = source.Prizes.Take(3).ToArray();
        var boxes = new[] {
            source with { LotWeight = 3, Prizes = [p[0] with { LotWeight = 1, PickupType = 1 }, p[2] with { LotWeight = 3, PickupType = 0 }] },
            source with { LotWeight = 2, Prizes = [p[1] with { LotWeight = 2, PickupType = 1 }] }
        };
        var revision = (Pool with { Boxes = boxes }).ToRevision();
        var observed = Enumerable.Range(0, 11).Select(i => Service(new FixedRandom(i, 11)).DrawPickup(revision, NormalGachaAlphaPrizeKind.Unit)).ToArray();
        Assert.Equal(3, observed.Count(x => x.SourcePrizeId == p[0].GachaPrizeId));
        Assert.Equal(8, observed.Count(x => x.SourcePrizeId == p[1].GachaPrizeId));
    }

    [Fact]
    public void ThreeEqualUpsAreAllReachableAndRepeatedSelectionsAreAllowed()
    {
        var box = Pool.Boxes.Single(b => b.Tier == NormalGachaPrizeTier.CharacterThreeStar);
        var three = box.Prizes.Take(3).Select(p => p with { PickupType = 1, LotWeight = 1 }).ToArray();
        var revision = (Pool with { Boxes = [box with { Prizes = three }] }).ToRevision();
        Assert.Equal(three.Select(p => p.GachaPrizeId), Enumerable.Range(0, 3).Select(i =>
            Service(new FixedRandom(i, 3)).DrawPickup(revision, NormalGachaAlphaPrizeKind.Unit).SourcePrizeId));
        var service = Service(new FixedRandom(0, 3));
        Assert.Equal(service.DrawPickup(revision, NormalGachaAlphaPrizeKind.Unit), service.DrawPickup(revision, NormalGachaAlphaPrizeKind.Unit));
    }

    [Fact]
    public void AllPublishedPoolCandidatesHaveBothGoldPickupTypes()
    {
        foreach (var pool in LaunchGachaCatalog.LoadFromContentRoot(Root).Pools)
        {
            var revision = pool.ToRevision();
            foreach (var kind in Enum.GetValues<NormalGachaAlphaPrizeKind>())
                Assert.True(GachaPickupPity.IsPickup(Service(new FixedRandom(0)).DrawPickup(revision, kind), revision, kind));
        }
    }

    private static GachaPityDraw Apply(GachaPityState before, IReadOnlyList<NormalGachaAlphaPrizeRoll> prizes) =>
        GachaPickupPity.Apply(Revision, before, prizes, kind => kind == NormalGachaAlphaPrizeKind.Unit ? UpCharacter : UpMirror);

    private static NormalGachaAlphaPrizeRoll Prize(NormalGachaPrizeTier tier, bool up)
    {
        var p = Pool.Boxes.Where(b => b.Tier == tier).SelectMany(b => b.Prizes).First(p => (p.PickupType == 1) == up);
        var rarity = tier is NormalGachaPrizeTier.CharacterThreeStar or NormalGachaPrizeTier.EquipmentThreeStar ? 3
            : tier is NormalGachaPrizeTier.CharacterTwoStar or NormalGachaPrizeTier.EquipmentTwoStar ? 2 : 1;
        var unit = p.AnyType == 2102 ? Units.Units.Single(u => u.CharacterVariationId == p.AnyId) : null;
        return new(p.GachaPrizeId, unit is null ? NormalGachaAlphaPrizeKind.Equipment : NormalGachaAlphaPrizeKind.Unit,
            rarity, unit?.UnitId ?? 0, unit?.CharacterVariationId ?? 0, unit is null ? (int)p.AnyId : 0, p.AnyType, p.AnyId, 1);
    }

    private static NormalGachaPrizeDrawService Service(INormalGachaRandomSource random) =>
        new(NormalGachaPrizeCatalog.LoadFromContentRoot(Root), Units, random);
    private sealed class FixedRandom(int value, int? expectedBound = null) : INormalGachaRandomSource
    {
        public int GetInt32(int bound) { if (expectedBound is not null) Assert.Equal(expectedBound, bound); return value; }
    }
    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (Directory.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server")))
                return Path.Combine(directory.FullName, "src", "LostFlag.Server");
        throw new DirectoryNotFoundException();
    }
}
