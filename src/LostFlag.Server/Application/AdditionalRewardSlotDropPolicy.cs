namespace LostFlag.Server.Application;

// The extra skill slot uses this stage's ordinary pool, never its event-only
// conditional reward boxes. Box probabilities weight the extra draw; element
// weights remain local to the selected box. One skill slot is granted per deck.
internal static class AdditionalRewardSlotDropPolicy
{
    internal static (OrdinaryMainlineDropBox Box, OrdinaryMainlineDropElement Element)? Roll(
        IReadOnlyList<OrdinaryMainlineDropBox> boxes,
        Func<int, OrdinaryMainlineDropElementGroup> group,
        Func<int, int> choose)
    {
        var eligible = boxes.Where(box => box.Probability > 0).ToArray();
        if (eligible.Length == 0) return null;
        var roll = choose(eligible.Sum(box => box.Probability));
        var selected = eligible[^1];
        foreach (var box in eligible)
        {
            if (roll < box.Probability) { selected = box; break; }
            roll -= box.Probability;
        }
        var elements = group(selected.DropElementGroupId).Elements.Where(element => element.Weight > 0).ToArray();
        roll = choose(elements.Sum(element => element.Weight));
        foreach (var element in elements)
        {
            if (roll < element.Weight) return (selected, element);
            roll -= element.Weight;
        }
        throw new InvalidOperationException("Additional skill reward did not resolve an ordinary drop.");
    }
}
