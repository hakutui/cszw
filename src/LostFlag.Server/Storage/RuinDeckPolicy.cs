using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal sealed record RuinDeckCommand(int? DirectRuinId, IReadOnlyList<SpecializedDeckGroup> Groups);

internal static class RuinDeckPolicy
{
    public const int MaxDecks = 7;

    // Master/ruins 56802: 28 exact identities. Not a gameplay publication list.
    internal static readonly IReadOnlyList<int> KnownRuinIds = Array.AsReadOnly(
        Enumerable.Range(1, 6).Concat(Enumerable.Range(101, 22)).ToArray());
    public static bool IsKnownRuin(int id) => KnownRuinIds.Contains(id);

    public static RuinDeckCommand Parse(JsonObject body)
    {
        if (body.Any(p => p.Key is not ("decks" or "ruin_id" or "user_id" or "uuid")) ||
            body["decks"] is not JsonArray rows || rows.Count > KnownRuinIds.Count * MaxDecks) throw Invalid();
        int? directId = null;
        if (body.ContainsKey("ruin_id"))
        {
            directId = Number(body["ruin_id"]);
            if (!IsKnownRuin(directId.Value)) throw Invalid();
        }

        var groups = new SortedDictionary<int, JsonArray>();
        foreach (var node in rows)
        {
            if (node is not JsonObject row) throw Invalid();
            var id = Number(row["ruin_id"]);
            // The direct helper supplies the scope outside SaveDeckRequestData;
            // its default constructor may leave each inner ruin_id at zero.
            if (directId is { } outer)
            {
                if (id != 0 && id != outer) throw Invalid();
                id = outer;
            }
            if (!IsKnownRuin(id)) throw Invalid();
            if (!groups.TryGetValue(id, out var decks)) groups[id] = decks = new JsonArray();
            var copy = row.DeepClone().AsObject();
            copy["ruin_id"] = id;
            decks.Add(copy);
        }
        if (directId is { } selected && !groups.ContainsKey(selected)) groups[selected] = new JsonArray();
        try
        {
            return new(directId, groups.Select(g => new SpecializedDeckGroup(g.Key,
                ExpeditionDeckPolicy.Parse(g.Value, g.Key))).ToArray());
        }
        catch (ProtocolException) { throw Invalid(); }
    }

    private static int Number(JsonNode? node) => node is JsonValue value && value.TryGetValue<int>(out var n) ? n : -1;
    private static ProtocolException Invalid() => new("invalid_ruin_deck", "遗迹编队或自动连击设置不正确，请重新选择。");
}
