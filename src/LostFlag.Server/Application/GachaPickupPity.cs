using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed record GachaPityState(int MirrorMisses = 0, int CharacterMisses = 0);
public sealed record GachaPitySnapshot(string Policy, GachaPityState Before, GachaPityState After,
    IReadOnlyList<int> GuaranteedDrawIndexes);
public sealed record GachaPityDraw(IReadOnlyList<NormalGachaAlphaPrizeRoll> Prizes, GachaPitySnapshot Snapshot);

/// <summary>Counts final prizes before duplicate conversion. Indexes in receipts are one-based.</summary>
public static class GachaPickupPity
{
    public const string Policy = "pickup-mirror125-character250/v3";
    public const int MirrorLimit = 125;
    public const int CharacterLimit = 250;
    // Existing counters keep their original storage range until their next UP resets them.
    private const int MaximumStoredMirrorMisses = 149;
    private const int MaximumStoredCharacterMisses = 299;

    public static void Validate(GachaPityState state)
    {
        if (state.MirrorMisses is < 0 or > MaximumStoredMirrorMisses ||
            state.CharacterMisses is < 0 or > MaximumStoredCharacterMisses ||
            state is { MirrorMisses: MaximumStoredMirrorMisses, CharacterMisses: MaximumStoredCharacterMisses })
            throw new InvalidOperationException("Invalid gacha pity state.");
    }

    public static bool IsPickup(NormalGachaAlphaPrizeRoll roll, NormalGachaPoolRevision revision,
        NormalGachaAlphaPrizeKind kind)
    {
        var tier = kind == NormalGachaAlphaPrizeKind.Unit
            ? NormalGachaPrizeTier.CharacterThreeStar : NormalGachaPrizeTier.EquipmentThreeStar;
        return roll.Rarity == 3 && roll.PrizeKind == kind &&
            revision.LaunchPool?.Boxes.Where(b => b.Tier == tier).SelectMany(b => b.Prizes)
                .Any(p => p.PickupType == 1 && p.GachaPrizeId == roll.SourcePrizeId &&
                    p.AnyType == roll.AwardAnyType && p.AnyId == roll.AwardAnyId) == true;
    }

    // A button ID is pool * 100 + slot, so this key can never be a real pool.
    // The per-player lock already serializes all paid and ticket draws.
    internal static int CounterKey(NormalGachaAlphaSettleCommand command) =>
        command.RequestedAtUtc >= new DateTimeOffset(2026, 12, 17, 16, 0, 0, TimeSpan.Zero)
            ? int.MaxValue : command.PoolId;

    internal static GachaPityDraw ApplyCommand(NormalGachaPoolRevision revision, GachaPityState before,
        IReadOnlyList<NormalGachaAlphaPrizeRoll> rolls, NormalGachaAlphaSettleCommand command) =>
        ApplyLimits(revision, before, rolls, command.PickupDrawFactory!, CounterKey(command) == int.MaxValue);

    public static GachaPityDraw Apply(NormalGachaPoolRevision revision, GachaPityState before,
        IReadOnlyList<NormalGachaAlphaPrizeRoll> naturalPrizes,
        Func<NormalGachaAlphaPrizeKind, NormalGachaAlphaPrizeRoll> drawPickup) =>
        ApplyLimits(revision, before, naturalPrizes, drawPickup, false);

    private static GachaPityDraw ApplyLimits(NormalGachaPoolRevision revision, GachaPityState before,
        IReadOnlyList<NormalGachaAlphaPrizeRoll> naturalPrizes,
        Func<NormalGachaAlphaPrizeKind, NormalGachaAlphaPrizeRoll> drawPickup, bool shared)
    {
        var mirror = shared ? 75 : MirrorLimit;
        var character = shared ? 150 : CharacterLimit;
        Validate(before);
        // A published pity pool must actually contain both promised gold UP categories.
        bool hasUnit = false, hasMirror = false;
        if (revision.LaunchPool is not null)
            foreach (var box in revision.LaunchPool.Boxes)
                foreach (var prize in box.Prizes)
                    if (prize.PickupType == 1)
                    {
                        hasUnit |= box.Tier == NormalGachaPrizeTier.CharacterThreeStar;
                        hasMirror |= box.Tier == NormalGachaPrizeTier.EquipmentThreeStar;
                    }
        if (!hasUnit || !hasMirror)
            throw new InvalidOperationException("Pity requires gold UP characters and mirrors in the pool.");

        var state = before;
        var prizes = new List<NormalGachaAlphaPrizeRoll>(naturalPrizes.Count);
        var guaranteed = new List<int>();
        foreach (var natural in naturalPrizes)
        {
            // Legacy counters may already exceed both new limits; award the character first.
            NormalGachaAlphaPrizeKind? due = state.CharacterMisses >= character - 1
                ? NormalGachaAlphaPrizeKind.Unit
                : state.MirrorMisses >= mirror - 1 ? NormalGachaAlphaPrizeKind.Equipment : null;
            // Only preempt a collision if this natural result does not already resolve it.
            if (due is null && state.MirrorMisses == mirror - 2 && state.CharacterMisses == character - 2 &&
                !IsPickup(natural, revision, NormalGachaAlphaPrizeKind.Unit) &&
                !IsPickup(natural, revision, NormalGachaAlphaPrizeKind.Equipment))
                due = NormalGachaAlphaPrizeKind.Equipment;

            var prize = natural;
            if (due is { } kind && !IsPickup(natural, revision, kind))
            {
                prize = drawPickup(kind);
                if (!IsPickup(prize, revision, kind))
                    throw new InvalidOperationException("The pity draw did not return an eligible gold UP prize.");
                guaranteed.Add(prizes.Count + 1);
            }
            // Keep an overdue second guarantee pending without exceeding the existing database bounds.
            state = new(
                IsPickup(prize, revision, NormalGachaAlphaPrizeKind.Equipment) ? 0 : Math.Min(state.MirrorMisses + 1, MaximumStoredMirrorMisses),
                IsPickup(prize, revision, NormalGachaAlphaPrizeKind.Unit) ? 0 : Math.Min(state.CharacterMisses + 1, MaximumStoredCharacterMisses));
            Validate(state);
            prizes.Add(prize);
        }
        return new(prizes, new(shared ? "shared-mirror75-character150/v4" : Policy, before, state, guaranteed));
    }
}
