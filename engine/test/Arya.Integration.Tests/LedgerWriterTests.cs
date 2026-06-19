using System.Data.Common;
using Arya.Ledger;
using Microsoft.Data.Sqlite;

namespace Arya.Integration.Tests;

/// <summary>
/// Money-anchor tests (U8) on in-process SQLite — faithful for primary-key
/// uniqueness + transaction rollback, so it proves "double-credit is
/// uncommittable" without Docker. The same writer runs against MySQL/Aurora in
/// <see cref="LedgerMySqlTests"/> (Docker-gated) and U10.
/// </summary>
public sealed class LedgerWriterTests : IDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly Func<DbConnection> _factory;

    public LedgerWriterTests()
    {
        // unique shared-cache in-memory db per test; keepAlive holds it open
        var cs = $"Data Source=ledger_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(cs);
        _keepAlive.Open();
        _factory = () => new SqliteConnection(cs);

        using var c = _factory();
        c.Open();
        LedgerSchema.EnsureCreatedAsync(c).GetAwaiter().GetResult();
    }

    public void Dispose() => _keepAlive.Dispose();

    private LedgerWriter Writer(ISettlement? settlement = null) => new(_factory, settlement ?? new RealSettlement());

    [Fact]
    public async Task ConstraintAnchor_RejectsADuplicateStreamVersion()
    {
        async Task InsertOnce()
        {
            await using var c = _factory();
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText =
                "INSERT INTO ledger_entries (stream_id, version, user_id, amount, kind) VALUES ('t1', 5, 'alice', 100, 'pot_award')";
            await cmd.ExecuteNonQueryAsync();
        }

        await InsertOnce();
        await Assert.ThrowsAnyAsync<DbException>(InsertOnce); // the PK rejects the second
    }

    [Fact]
    public async Task ApplyPotAward_IsIdempotent_CreditsExactlyOnce()
    {
        var w = Writer();

        Assert.True(await w.ApplyPotAward("t1", 5, "alice", 100));
        Assert.Equal(100, await w.Balance("alice"));

        // zombie / Kafka redelivery: same (stream_id, version) -> rejected, no double-credit
        Assert.False(await w.ApplyPotAward("t1", 5, "alice", 100));
        Assert.Equal(100, await w.Balance("alice"));
    }

    [Fact]
    public async Task ApplyPotAward_CreditsTheWalletAndAccumulatesAcrossVersions()
    {
        // each PotAwarded is its own event with its own version, so distinct
        // credits never collide on (stream_id, version).
        var w = Writer();
        await w.ApplyPotAward("t1", 5, "alice", 100);
        await w.ApplyPotAward("t1", 9, "alice", 50);
        await w.ApplyPotAward("t1", 9, "bob", 30); // (t1,9) already taken by alice -> rejected, bob not credited
        Assert.Equal(150, await w.Balance("alice"));
        Assert.Equal(0, await w.Balance("bob"));
    }

    [Fact]
    public async Task PlayMoney_RecordsTheAnchorButMovesNoFunds()
    {
        var w = Writer(new PlayMoneySettlement());

        Assert.True(await w.ApplyPotAward("t1", 5, "alice", 100));
        Assert.Equal(0, await w.Balance("alice")); // no real funds moved (R10)

        // the anchor is still recorded, so a reprocess is rejected
        Assert.False(await w.ApplyPotAward("t1", 5, "alice", 100));
    }
}
