using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal sealed record ExpeditionBatchAcceptSelection(int AuthId, int DeckId)
{
    // Do not change stored v1 request_json for an old no-guest batch replay.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExpeditionMercenarySelection? Mercenary { get; init; }
}
internal sealed record ExpeditionBatchAcceptInput(IReadOnlyList<ExpeditionBatchAcceptSelection> Selections,
    IReadOnlyList<PlayerDeckRecord> DeckUpdates);
internal sealed record ExpeditionBatchAcceptCommand(FriendSession Session, ExpeditionBatchAcceptInput Input,
    string? OperationId, string RewardRevision, DateTimeOffset AcceptedAtUtc,
    Func<IReadOnlyList<ExpeditionRequestState>, string> ResponseFactory);

internal static class ExpeditionBatchAcceptPolicy
{
    public static ExpeditionBatchAcceptInput Parse(JsonObject body)
    {
        if (body.Any(p => p.Key is not ("accept_info" or "decks" or "user_id" or "uuid")) ||
            body["accept_info"] is not JsonArray rows)
            throw Invalid();
        var selections = new List<ExpeditionBatchAcceptSelection>();
        foreach (var row in rows)
        {
            if (row is not JsonObject selection || selection.Any(p => p.Key is not
                    ("auth_id" or "deck_id" or "mercenary_info" or "original_mercenary_info" or "mercenary_use_info")) ||
                selection["auth_id"] is not JsonValue auth || !auth.TryGetValue<int>(out var authId) ||
                selection["deck_id"] is not JsonValue deck || !deck.TryGetValue<int>(out var deckId))
                throw Invalid();
            selections.Add(new(authId, deckId) { Mercenary = ExpeditionMercenaryPolicy.Parse(selection) });
        }
        var input = new ExpeditionBatchAcceptInput(selections.OrderBy(s => s.AuthId).ToArray(),
            ExpeditionDeckPolicy.Parse(body["decks"], allowAutomaticExpeditionIds: true));
        Validate(input, null);
        return input;
    }

    public static void Validate(ExpeditionBatchAcceptInput input, string? operationId)
    {
        var rows = input.Selections;
        if (rows.Count is < 1 or > 7 || rows.Any(s => s.AuthId < 1 ||
                !(s.DeckId is >= 1 and <= 7 or >= 11 and <= 17)) ||
            rows.Select(s => s.AuthId).Distinct().Count() != rows.Count ||
            rows.Select(s => s.DeckId).Distinct().Count() != rows.Count ||
            operationId is { Length: > 128 } || operationId is not null && string.IsNullOrWhiteSpace(operationId))
            throw Invalid();
        var automaticIds = rows.Where(s => s.DeckId >= 11).Select(s => s.DeckId).ToHashSet();
        if (automaticIds.Any(id => input.DeckUpdates.Count(d => d.DeckId == id) != 1) ||
            input.DeckUpdates.Any(d => d.DeckId >= 11 && !automaticIds.Contains(d.DeckId)))
            throw Invalid();
    }

    internal static ExpeditionBatchAcceptInput AssignAutomaticDecks(ExpeditionBatchAcceptInput input,
        IReadOnlyList<ExpeditionRequestState> states)
    {
        var automaticIds = input.Selections.Where(s => s.DeckId >= 11)
            .Select(s => s.DeckId).Order().ToArray();
        if (automaticIds.Length == 0) return input;
        var unavailable = states.Where(s => s.Status is ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable)
            .Select(s => s.DeckId).Concat(input.Selections.Where(s => s.DeckId <= 7).Select(s => s.DeckId))
            .Concat(input.DeckUpdates.Where(d => d.DeckId <= 7).Select(d => d.DeckId)).ToHashSet();
        var free = Enumerable.Range(1, 7).Where(id => !unavailable.Contains(id)).ToArray();
        if (free.Length < automaticIds.Length)
            throw new ProtocolException("expedition_deck_active", "空闲远征队伍不足，请先领奖或减少派遣数量。");
        // Native automatic parties use temporary IDs 11..17. Keep the original
        // request for replay, but persist and return the available editable slots.
        var assigned = automaticIds.Select((id, i) => (id, slot: free[i])).ToDictionary(p => p.id, p => p.slot);
        int Resolve(int id) => assigned.GetValueOrDefault(id, id);
        return new(input.Selections.Select(s => s with { DeckId = Resolve(s.DeckId) }).ToArray(),
            input.DeckUpdates.Select(d => d with { DeckId = Resolve(d.DeckId) }).ToArray());
    }

    public static bool CanStart(ExpeditionRequestState? state, long userId, int authId) =>
        state is { Status: ExpeditionLifecycleStatus.Before } ||
        authId == PermanentExpeditionPolicy.ResolveAuthId(userId) &&
        (state is null || state is { Status: ExpeditionLifecycleStatus.Claimed, SourceTicketId: null });

    private static ProtocolException Invalid() => new("invalid_expedition_accept_auto", "请选择1至7个不同的远征及空闲队伍。");
}
