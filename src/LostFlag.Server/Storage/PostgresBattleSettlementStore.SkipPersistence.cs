using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresBattleSettlementStore
{
    private async Task InsertOrdinaryBattleSkipTicketsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid operationId,
        string sessionFingerprint,
        IReadOnlyList<OrdinaryBattleSkipRunSettlement> runs,
        DateTimeOffset completedAtUtc,
        CancellationToken cancellationToken)
    {
        await using var batch = new NpgsqlBatch(connection, transaction);
        for (var index = 0; index < runs.Count; index++)
        {
            batch.BatchCommands.Add(CreateCompletedBattleSkipTicketCommand(
                runs[index].Ticket, sessionFingerprint, completedAtUtc));
            batch.BatchCommands.Add(CreateOrdinaryBattleSkipRunCommand(
                operationId, index + 1, runs[index].Ticket.TicketId));
        }

        await ExecuteOrdinarySkipBatchAsync(batch, cancellationToken);
    }

    private static async Task PersistOrdinaryBattleSkipGrowthAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        IReadOnlyList<OrdinaryBattleSkipRunSettlement> runs,
        CancellationToken cancellationToken)
    {
        // Growth was calculated sequentially for every run, including rank/level
        // caps and wasted EXP. Only the locked current rows can be coalesced;
        // each run's original before/after audit rows must remain independent.
        var first = runs[0];
        var last = runs[^1];
        await using var batch = new NpgsqlBatch(connection, transaction);
        var player = new NpgsqlBatchCommand(
            """
            UPDATE players SET user_rank = @after_rank, user_exp = @after_exp
            WHERE user_id = @user_id AND user_rank = @before_rank AND user_exp = @before_exp;
            """);
        player.Parameters.AddWithValue("user_id", first.Ticket.UserId);
        player.Parameters.AddWithValue("before_rank", first.Growth.BeforePlayer.Rank);
        player.Parameters.AddWithValue("before_exp", first.Growth.BeforePlayer.Exp);
        player.Parameters.AddWithValue("after_rank", last.Growth.AfterPlayer.Rank);
        player.Parameters.AddWithValue("after_exp", last.Growth.AfterPlayer.Exp);
        batch.BatchCommands.Add(player);

        var finalUnits = last.Growth.Units.ToDictionary(change => change.After.UnitId);
        foreach (var change in first.Growth.Units)
        {
            var after = finalUnits[change.Before.UnitId].After;
            var unit = new NpgsqlBatchCommand(
                """
                UPDATE player_units SET level = @after_level, exp = @after_exp
                WHERE user_id = @user_id AND unit_id = @unit_id
                  AND level = @before_level AND exp = @before_exp;
                """);
            unit.Parameters.AddWithValue("user_id", first.Ticket.UserId);
            unit.Parameters.AddWithValue("unit_id", change.Before.UnitId);
            unit.Parameters.AddWithValue("before_level", change.Before.Level);
            unit.Parameters.AddWithValue("before_exp", change.Before.Exp);
            unit.Parameters.AddWithValue("after_level", after.Level);
            unit.Parameters.AddWithValue("after_exp", after.Exp);
            batch.BatchCommands.Add(unit);
        }

        foreach (var run in runs)
        {
            var growth = run.Growth;
            var playerLedger = new NpgsqlBatchCommand(
                """
                INSERT INTO battle_player_growth_ledger
                    (ticket_id, user_id, growth_revision, before_rank, before_exp,
                     after_rank, after_exp, before_max_stamina, after_max_stamina,
                     user_exp_delta, created_at)
                VALUES
                    (@ticket_id, @user_id, @growth_revision, @before_rank, @before_exp,
                     @after_rank, @after_exp, @before_max_stamina, @after_max_stamina,
                     @user_exp_delta, @created_at);
                """);
            playerLedger.Parameters.AddWithValue("ticket_id", run.Ticket.TicketId);
            playerLedger.Parameters.AddWithValue("user_id", run.Ticket.UserId);
            playerLedger.Parameters.AddWithValue("growth_revision", growth.Revision);
            playerLedger.Parameters.AddWithValue("before_rank", growth.BeforePlayer.Rank);
            playerLedger.Parameters.AddWithValue("before_exp", growth.BeforePlayer.Exp);
            playerLedger.Parameters.AddWithValue("after_rank", growth.AfterPlayer.Rank);
            playerLedger.Parameters.AddWithValue("after_exp", growth.AfterPlayer.Exp);
            playerLedger.Parameters.AddWithValue("before_max_stamina", growth.BeforePlayer.MaxStamina);
            playerLedger.Parameters.AddWithValue("after_max_stamina", growth.AfterPlayer.MaxStamina);
            playerLedger.Parameters.AddWithValue("user_exp_delta", growth.AfterPlayer.Exp - growth.BeforePlayer.Exp);
            playerLedger.Parameters.AddWithValue("created_at", run.Ticket.StartedAtUtc);
            batch.BatchCommands.Add(playerLedger);

            foreach (var change in growth.Units)
            {
                var unitLedger = new NpgsqlBatchCommand(
                    """
                    INSERT INTO battle_unit_growth_ledger
                        (ticket_id, user_id, unit_id, growth_revision, before_level,
                         before_exp, after_level, after_exp, unit_exp_delta, created_at)
                    VALUES
                        (@ticket_id, @user_id, @unit_id, @growth_revision, @before_level,
                         @before_exp, @after_level, @after_exp, @unit_exp_delta, @created_at);
                    """);
                unitLedger.Parameters.AddWithValue("ticket_id", run.Ticket.TicketId);
                unitLedger.Parameters.AddWithValue("user_id", run.Ticket.UserId);
                unitLedger.Parameters.AddWithValue("unit_id", change.Before.UnitId);
                unitLedger.Parameters.AddWithValue("growth_revision", growth.Revision);
                unitLedger.Parameters.AddWithValue("before_level", change.Before.Level);
                unitLedger.Parameters.AddWithValue("before_exp", change.Before.Exp);
                unitLedger.Parameters.AddWithValue("after_level", change.After.Level);
                unitLedger.Parameters.AddWithValue("after_exp", change.After.Exp);
                unitLedger.Parameters.AddWithValue("unit_exp_delta", change.CreditedExperience);
                unitLedger.Parameters.AddWithValue("created_at", run.Ticket.StartedAtUtc);
                batch.BatchCommands.Add(unitLedger);
            }
        }

        await ExecuteOrdinarySkipBatchAsync(batch, cancellationToken);
    }

    private static async Task ExecuteOrdinarySkipBatchAsync(
        NpgsqlBatch batch,
        CancellationToken cancellationToken)
    {
        await batch.ExecuteNonQueryAsync(cancellationToken);
        foreach (NpgsqlBatchCommand command in batch.BatchCommands)
        {
            if (command.RecordsAffected != 1)
                throw new InvalidOperationException(
                    "A locked ordinary battle skip persistence row changed unexpectedly.");
        }
    }
}
