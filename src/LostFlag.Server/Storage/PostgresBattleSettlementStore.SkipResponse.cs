using System.Text.Json;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresBattleSettlementStore
{
    // Internal storage format only. A recovery DLL must include this resolver before
    // rolling back business code; an older DLL would expose the marker as a response.
    // Non-reference responses pass through unchanged. Terminal payload retention
    // can replace either a ticket or its authoritative batch response after 24h.
    internal const string OrdinarySkipResponseReference =
        "{\"$lostflag_ordinary_skip_response\":1}";

    private static async Task<BattleTicketSnapshot?> ResolveOrdinarySkipResponseAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        BattleTicketSnapshot? ticket,
        CancellationToken cancellationToken)
    {
        if (ticket is null || !IsOrdinarySkipResponseReference(ticket.StoredResponseJson))
        {
            return ticket;
        }

        const string sql =
            """
            SELECT operations.response_json
            FROM ordinary_battle_skip_runs runs
            JOIN ordinary_battle_skip_operations operations USING (operation_id)
            WHERE runs.ticket_id = @ticket_id
              AND operations.user_id = @user_id
              AND operations.stage_id = @stage_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ticket_id", ticket.TicketId);
        command.Parameters.AddWithValue("user_id", ticket.UserId);
        command.Parameters.AddWithValue("stage_id", ticket.StageId);
        var response = await command.ExecuteScalarAsync(cancellationToken) as string;
        if (!ticket.IsCompleted || string.IsNullOrWhiteSpace(response) ||
            IsOrdinarySkipResponseReference(response))
        {
            throw new InvalidOperationException(
                "The completed battle skip ticket has no authoritative batch response.");
        }

        return ticket with { StoredResponseJson = response };
    }

    private static bool IsOrdinarySkipResponseReference(string? response)
    {
        // Avoid parsing large legacy full responses. Accept JSON whitespace, but
        // require exactly one reserved property, with the supported numeric version.
        if (string.IsNullOrEmpty(response) || response.Length > 256)
            return false;
        try
        {
            using var document = JsonDocument.Parse(response);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            var properties = document.RootElement.EnumerateObject();
            if (!properties.MoveNext())
                return false;
            var property = properties.Current;
            return property.NameEquals("$lostflag_ordinary_skip_response") &&
                property.Value.ValueKind == JsonValueKind.Number &&
                property.Value.TryGetInt32(out var version) && version == 1 &&
                !properties.MoveNext();
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
