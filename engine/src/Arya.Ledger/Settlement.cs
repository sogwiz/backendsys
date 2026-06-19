using System.Data.Common;

namespace Arya.Ledger;

/// <summary>
/// Moves (or doesn't) real funds for a credit, within the ledger's transaction.
/// Real-money everywhere is the default; <see cref="PlayMoneySettlement"/> is the
/// config flag (R10) that exercises the same durability machinery — the ledger
/// entry (the audit + idempotency anchor) is still written — without touching the
/// wallet balance.
/// </summary>
public interface ISettlement
{
    Task Credit(DbConnection connection, DbTransaction transaction, string userId, long amount, CancellationToken cancellationToken);
}

/// <summary>Real money: credit the wallet (portable upsert — update, else insert).</summary>
public sealed class RealSettlement : ISettlement
{
    public async Task Credit(DbConnection connection, DbTransaction transaction, string userId, long amount, CancellationToken cancellationToken)
    {
        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE wallets SET balance = balance + @a WHERE user_id = @u";
        Db.AddParam(update, "@a", amount);
        Db.AddParam(update, "@u", userId);

        if (await update.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO wallets (user_id, balance) VALUES (@u, @a)";
            Db.AddParam(insert, "@u", userId);
            Db.AddParam(insert, "@a", amount);
            await insert.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}

/// <summary>Play money: no real funds move (the ledger entry is still recorded).</summary>
public sealed class PlayMoneySettlement : ISettlement
{
    public Task Credit(DbConnection connection, DbTransaction transaction, string userId, long amount, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

internal static class Db
{
    public static void AddParam(DbCommand cmd, string name, object value)
    {
        var p = cmd.CreateParameter();
        p.ParameterName = name;
        p.Value = value;
        cmd.Parameters.Add(p);
    }
}
