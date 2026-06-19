using System.Data.Common;

namespace Arya.Ledger;

/// <summary>
/// Applies money-boundary credits to the ledger (U8). DB-agnostic (standard
/// ADO.NET) so the same code runs on Aurora MySQL (production) and SQLite (tests).
///
/// Each credit inserts a <c>ledger_entries</c> row keyed by <c>(stream_id,
/// version)</c> — the **money anchor** (KTD-5). A duplicate/zombie write hits the
/// primary key and the whole transaction rolls back, so the wallet is **credited
/// exactly once**; double-credit is physically uncommittable, independent of
/// anything upstream. The settlement adapter moves (real) or skips (play) funds.
/// </summary>
public sealed class LedgerWriter(Func<DbConnection> connectionFactory, ISettlement settlement)
{
    /// <summary>
    /// Credit a pot award. Returns true if applied, false if this
    /// <c>(stream_id, version)</c> was already processed (idempotent no-op).
    /// </summary>
    public async Task<bool> ApplyPotAward(string streamId, long version, string userId, long amount, CancellationToken cancellationToken = default)
    {
        await using var connection = connectionFactory();
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            await using (var insert = connection.CreateCommand())
            {
                insert.Transaction = transaction;
                insert.CommandText =
                    "INSERT INTO ledger_entries (stream_id, version, user_id, amount, kind) VALUES (@s, @v, @u, @a, 'pot_award')";
                Db.AddParam(insert, "@s", streamId);
                Db.AddParam(insert, "@v", version);
                Db.AddParam(insert, "@u", userId);
                Db.AddParam(insert, "@a", amount);
                await insert.ExecuteNonQueryAsync(cancellationToken); // PK violation on a duplicate
            }

            await settlement.Credit(connection, transaction, userId, amount, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbException ex) when (IsUniqueViolation(ex))
        {
            await transaction.RollbackAsync(cancellationToken);
            return false; // already processed — the anchor rejected the duplicate (no double-credit)
        }
    }

    /// <summary>Current wallet balance (0 if the wallet has no rows yet).</summary>
    public async Task<long> Balance(string userId, CancellationToken cancellationToken = default)
    {
        await using var connection = connectionFactory();
        await connection.OpenAsync(cancellationToken);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT balance FROM wallets WHERE user_id = @u";
        Db.AddParam(cmd, "@u", userId);
        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        return result is null or DBNull ? 0 : Convert.ToInt64(result);
    }

    // Detect a unique/primary-key violation across providers (MySQL SQLSTATE 23000 /
    // SQLite "UNIQUE constraint failed") without referencing a specific driver.
    private static bool IsUniqueViolation(DbException ex) =>
        ex.SqlState is "23000" or "23505"
        || ex.Message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("Duplicate", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("constraint failed", StringComparison.OrdinalIgnoreCase);
}
