using System.Data.Common;

namespace Arya.Ledger;

/// <summary>
/// The Aurora ledger schema (U8). Standard SQL so the same DDL runs on MySQL/Aurora
/// (production) and SQLite (Docker-free tests). The composite primary key
/// <c>(stream_id, version)</c> on <c>ledger_entries</c> is the money-correctness
/// anchor (KTD-5): a duplicate/zombie balance write is physically uncommittable.
/// </summary>
public static class LedgerSchema
{
    public static readonly string[] Ddl =
    [
        """
        CREATE TABLE IF NOT EXISTS wallets (
            user_id VARCHAR(64) NOT NULL PRIMARY KEY,
            balance BIGINT NOT NULL DEFAULT 0
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS ledger_entries (
            stream_id VARCHAR(64) NOT NULL,
            version   BIGINT      NOT NULL,
            user_id   VARCHAR(64) NOT NULL,
            amount    BIGINT      NOT NULL,
            kind      VARCHAR(32) NOT NULL,
            PRIMARY KEY (stream_id, version)
        )
        """,
        """
        CREATE TABLE IF NOT EXISTS applied_offsets (
            consumer     VARCHAR(64) NOT NULL,
            partition_id INT         NOT NULL,
            offset_val   BIGINT      NOT NULL,
            PRIMARY KEY (consumer, partition_id)
        )
        """,
    ];

    public static async Task EnsureCreatedAsync(DbConnection connection, CancellationToken cancellationToken = default)
    {
        foreach (var sql in Ddl)
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
