using System.Security.Cryptography;
using System.Numerics;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public interface INormalGachaRandomSource
{
    int GetInt32(int exclusiveUpperBound);
}

internal sealed class CryptographicNormalGachaRandomSource : INormalGachaRandomSource
{
    public int GetInt32(int exclusiveUpperBound) =>
        RandomNumberGenerator.GetInt32(exclusiveUpperBound);
}

public sealed class NormalGachaPrizeDrawService
{
    private readonly NormalGachaPrizeCatalog prizes;
    private readonly IReadOnlyDictionary<int, AlphaPlayableUnit> unitsByVariationId;
    private readonly INormalGachaRandomSource random;

    public NormalGachaPrizeDrawService(
        NormalGachaPrizeCatalog prizes,
        AlphaPlayableUnitCatalog units,
        INormalGachaRandomSource random)
    {
        this.prizes = prizes ?? throw new ArgumentNullException(nameof(prizes));
        ArgumentNullException.ThrowIfNull(units);
        this.random = random ?? throw new ArgumentNullException(nameof(random));
        unitsByVariationId = units.Units.ToDictionary(unit => unit.CharacterVariationId);
    }

    public IReadOnlyList<NormalGachaAlphaPrizeRoll> Draw(
        int buttonId,
        NormalGachaPoolRevision revision)
    {
        ArgumentNullException.ThrowIfNull(revision);

        var policyButton = NormalGachaAlphaPolicy.GetButton(buttonId);
        if (revision.PoolId != buttonId / 100)
            throw new InvalidOperationException("Gacha button and pool differ.");
        if (revision.LaunchPool is { } launch)
        {
            var rolls = new NormalGachaAlphaPrizeRoll[policyButton.DrawCount];
            for (var index = 0; index < rolls.Length; index++)
            {
                LaunchGachaBox box;
                if (launch.UsesNativeBoxWeights)
                {
                    var guaranteed = rolls.Length == 10 && index == 9 &&
                        launch.GuaranteesMinimumTwoStarOnLastTenDraw;
                    var weights = guaranteed ? launch.TenDrawLastDrawBoxWeights : null;
                    var boxes = weights is null ? launch.Boxes : launch.Boxes.Where(b => weights.ContainsKey(b.BoxId)).ToArray();
                    box = SelectWeighted(boxes, b => weights is null ? b.LotWeight : weights[b.BoxId]);
                }
                else
                {
                    var guaranteed = rolls.Length == 10 && index == 9 &&
                        launch.GuaranteesMinimumTwoStarOnLastTenDraw;
                    var weights = guaranteed
                        ? prizes.GetGuaranteedTierWeights() : prizes.GetNormalTierWeights();
                    var tier = SelectWeighted(weights, w => w.LotWeight).Tier;
                    box = SelectWeighted(launch.Boxes.Where(b => b.Tier == tier).ToArray(), b => b.LotWeight);
                }

                rolls[index] = ProjectPrize(
                    SelectWeighted(box.Prizes, p => p.LotWeight).ToPrize(),
                    box.Tier);
            }
            return rolls;
        }
        var sourceButtonId = policyButton.UsesUniversalTicket
            ? (policyButton.DrawCount == 1 ? NormalGachaAlphaPolicy.SingleDrawButtonId : NormalGachaAlphaPolicy.TenDrawButtonId)
            : buttonId;
        var masterButton = prizes.Buttons.SingleOrDefault(button => button.GachaButtonId == sourceButtonId)
            ?? throw new InvalidOperationException("The normal gacha button is absent from the approved Master catalog.");
        if (masterButton.LotNum != policyButton.DrawCount ||
            (!policyButton.UsesUniversalTicket && masterButton.PriceAnyNum != policyButton.FreePreciousCoinCost))
        {
            throw new InvalidOperationException("The normal gacha button differs from the approved settlement policy.");
        }

        var result = new NormalGachaAlphaPrizeRoll[policyButton.DrawCount];
        for (var drawIndex = 0; drawIndex < result.Length; drawIndex++)
        {
            var isGuaranteedDraw = masterButton.EnsuredLotNum1 > 0 &&
                drawIndex >= result.Length - masterButton.EnsuredLotNum1;
            var tierWeights = isGuaranteedDraw
                ? prizes.GetGuaranteedTierWeights()
                : prizes.GetNormalTierWeights();
            var tier = SelectWeighted(tierWeights, weight => weight.LotWeight).Tier;
            var revisionPrizes = revision.Prizes.Where(prize => prize.Tier == tier).ToArray();
            if (revisionPrizes.Length == 0)
            {
                throw new InvalidOperationException(
                    $"The approved normal gacha revision {revision.Id} has no prizes in tier {tier}.");
            }

            result[drawIndex] = ProjectPrize(
                SelectWeighted(revisionPrizes, prize => prize.LotWeight),
                tier);
        }

        return result;
    }

    public NormalGachaAlphaPrizeRoll DrawPickup(NormalGachaPoolRevision revision, NormalGachaAlphaPrizeKind kind)
    {
        var tier = kind == NormalGachaAlphaPrizeKind.Unit
            ? NormalGachaPrizeTier.CharacterThreeStar : NormalGachaPrizeTier.EquipmentThreeStar;
        var boxes = revision.LaunchPool?.Boxes.Where(b => b.Tier == tier).ToArray()
            ?? throw new InvalidOperationException("Pickup draws require a launch pool.");
        // Conditional probability of each UP is boxWeight * prizeWeight / boxTotal.
        // Normalize exact rational masses; flattening prize weights alone loses box odds.
        var totals = boxes.Select(b => b.Prizes.Aggregate(BigInteger.Zero, (sum, p) => sum + p.LotWeight)).ToArray();
        var denominator = totals.Aggregate(BigInteger.One,
            (lcm, total) => lcm / BigInteger.GreatestCommonDivisor(lcm, total) * total);
        var candidates = boxes.SelectMany((box, i) => box.Prizes.Where(p => p.PickupType == 1)
            .Select(p => (Prize: p, Weight: box.LotWeight * (BigInteger)p.LotWeight * denominator / totals[i]))).ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException("No eligible gold UP prizes.");
        var divisor = candidates.Select(p => p.Weight).Aggregate(BigInteger.GreatestCommonDivisor);
        var weighted = candidates.Select(p => (p.Prize, Weight: checked((int)(p.Weight / divisor)))).ToArray();
        return ProjectPrize(SelectWeighted(weighted, p => p.Weight).Prize.ToPrize(), tier);
    }

    private NormalGachaAlphaPrizeRoll ProjectPrize(
        NormalGachaPrize prize,
        NormalGachaPrizeTier tier)
    {
        var rarity = TierRarity(tier);
        if (prize.AnyType == AlphaPlayableUnitCatalog.HistoricalGachaPrizeAnyType)
        {
            if (!unitsByVariationId.TryGetValue(checked((int)prize.AnyId), out var unit))
            {
                throw new InvalidOperationException(
                    $"Normal gacha prize {prize.GachaPrizeId} lost its playable-unit identity.");
            }

            return new NormalGachaAlphaPrizeRoll(
                prize.GachaPrizeId,
                NormalGachaAlphaPrizeKind.Unit,
                rarity,
                unit.UnitId,
                unit.CharacterVariationId,
                0,
                prize.AnyType,
                prize.AnyId,
                prize.AnyNum);
        }

        if (prize.AnyType != 2501)
        {
            throw new InvalidOperationException(
                $"Normal gacha prize {prize.GachaPrizeId} has an unsupported asset type.");
        }

        return new NormalGachaAlphaPrizeRoll(
            prize.GachaPrizeId,
            NormalGachaAlphaPrizeKind.Equipment,
            rarity,
            0,
            0,
            checked((int)prize.AnyId),
            prize.AnyType,
            prize.AnyId,
            prize.AnyNum);
    }

    private T SelectWeighted<T>(IReadOnlyList<T> values, Func<T, int> weightSelector)
    {
        if (values.Count == 0)
        {
            throw new InvalidOperationException("A weighted gacha choice cannot be empty.");
        }

        var totalWeight = values.Aggregate(
            0,
            (total, value) => checked(total + PositiveWeight(value, weightSelector)));
        var roll = random.GetInt32(totalWeight);
        if (roll < 0 || roll >= totalWeight)
        {
            throw new InvalidOperationException("The normal gacha random source returned an out-of-range value.");
        }

        foreach (var value in values)
        {
            var weight = PositiveWeight(value, weightSelector);
            if (roll < weight)
            {
                return value;
            }

            roll -= weight;
        }

        throw new InvalidOperationException("The normal gacha weighted choice did not resolve a value.");
    }

    private static int PositiveWeight<T>(T value, Func<T, int> weightSelector)
    {
        var weight = weightSelector(value);
        return weight > 0
            ? weight
            : throw new InvalidOperationException("Normal gacha weights must be positive.");
    }

    private static int TierRarity(NormalGachaPrizeTier tier) =>
        tier switch
        {
            NormalGachaPrizeTier.CharacterThreeStar or
            NormalGachaPrizeTier.EquipmentThreeStar => 3,
            NormalGachaPrizeTier.CharacterTwoStar or
            NormalGachaPrizeTier.EquipmentTwoStar => 2,
            NormalGachaPrizeTier.CharacterOneStar or
            NormalGachaPrizeTier.EquipmentOneStar => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(tier), tier, "Unknown normal gacha tier.")
        };
}
