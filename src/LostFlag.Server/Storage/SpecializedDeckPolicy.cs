using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal enum SpecializedDeckMode { Raid = 1, TotalWar = 2, Ruin = 3 }

internal sealed record SpecializedDeckGroup(int GroupId, IReadOnlyList<PlayerDeckRecord> Decks);

internal sealed record SpecializedDeckSnapshot(
    IReadOnlyList<PlayerDeckRecord> RaidDecks,
    IReadOnlyList<PlayerDeckRecord> TotalWarDecks)
{
    public IReadOnlyList<SpecializedDeckGroup> RaidGroups { get; init; } = [];
    public IReadOnlyList<SpecializedDeckGroup> RuinDecks { get; init; } = [];
}

internal static class SpecializedDeckPolicy
{
    public const string Revision = "specialized-decks-local/v1";
    public const int MaxDecks = 5;

    public static IReadOnlyList<PlayerDeckRecord> Parse(JsonNode? node)
    {
        if (node is not JsonArray rows || rows.Count > MaxDecks) throw Invalid();
        IReadOnlyList<PlayerDeckRecord> result;
        try { result = ExpeditionDeckPolicy.Parse(node); }
        catch (ProtocolException) { throw Invalid(); }
        if (result.Any(d => d.DeckId > MaxDecks)) throw Invalid();
        return result;
    }

    public static void ValidateIdentity(SpecializedDeckMode mode, int groupId)
    {
        // Explicit initial local policy, not original-server unlock-count evidence.
        if (mode == SpecializedDeckMode.Raid && groupId is 1 or 2 ||
            mode == SpecializedDeckMode.TotalWar && groupId == 0 ||
            mode == SpecializedDeckMode.Ruin && RuinDeckPolicy.IsKnownRuin(groupId)) return;
        throw new ProtocolException("invalid_specialized_deck_group", "该专用编队组尚未开放，请重新选择。");
    }

    internal static void ValidateRows(IReadOnlyList<PlayerDeckRecord> decks, SpecializedDeckMode mode = SpecializedDeckMode.Raid)
    {
        var maximum = mode == SpecializedDeckMode.Ruin ? RuinDeckPolicy.MaxDecks : MaxDecks;
        if (decks.Count > maximum || decks.Any(d => d.DeckId < 1 || d.DeckId > maximum) ||
            decks.Select(d => d.DeckId).Distinct().Count() != decks.Count) throw Invalid();
    }

    private static ProtocolException Invalid() => new("invalid_specialized_deck",
        "专用编队或自动连击设置不正确，请重新选择角色和装备。");
}
