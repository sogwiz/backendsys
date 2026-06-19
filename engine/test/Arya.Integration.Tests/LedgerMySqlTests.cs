using System.Data.Common;
using Arya.Ledger;
using MySqlConnector;
using Testcontainers.MySql;

namespace Arya.Integration.Tests;

/// <summary>
/// Brings up a real MySQL container so this class's tests are skipped (not failed)
/// when Docker is unavailable.
/// </summary>
public sealed class MySqlFixture : IAsyncLifetime
{
    public MySqlContainer? Container { get; private set; }
    public string? SkipReason { get; private set; }

    public Func<DbConnection> Factory => () => new MySqlConnection(Container!.GetConnectionString());

    public async Task InitializeAsync()
    {
        try
        {
            Container = new MySqlBuilder().WithDatabase("arya").Build();
            await Container.StartAsync();
            await using var conn = new MySqlConnection(Container.GetConnectionString());
            await conn.OpenAsync();
            await LedgerSchema.EnsureCreatedAsync(conn);
        }
        catch (Exception ex)
        {
            SkipReason = $"Docker/MySQL unavailable: {ex.Message}";
        }
    }

    public async Task DisposeAsync()
    {
        if (Container is not null)
        {
            await Container.DisposeAsync();
        }
    }
}

/// <summary>
/// The money anchor (U8) on the production dialect — real MySQL via Testcontainers.
/// Confirms the standard SQL + the SQLSTATE-based unique-violation detection that
/// U8 verified on SQLite. The forced-double-activation case is the U10 one-writer
/// money gate: two activations writing the same event → the DB rejects the second.
/// </summary>
public sealed class LedgerMySqlTests(MySqlFixture fixture) : IClassFixture<MySqlFixture>
{
    [SkippableFact]
    public async Task MoneyAnchor_RejectsDoubleCredit_OnRealMySql()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        var writer = new LedgerWriter(fixture.Factory, new RealSettlement());

        Assert.True(await writer.ApplyPotAward("t1", 5, "alice", 100));
        Assert.Equal(100, await writer.Balance("alice"));

        Assert.False(await writer.ApplyPotAward("t1", 5, "alice", 100)); // UNIQUE rejects on real MySQL
        Assert.Equal(100, await writer.Balance("alice"));
    }

    [SkippableFact]
    public async Task ForcedDoubleActivation_SecondPotAwardIsRejectedByTheDb()
    {
        Skip.If(fixture.SkipReason is not null, fixture.SkipReason);

        // two independent writers = two zombie grain activations writing the same event
        var writer1 = new LedgerWriter(fixture.Factory, new RealSettlement());
        var writer2 = new LedgerWriter(fixture.Factory, new RealSettlement());

        Assert.True(await writer1.ApplyPotAward("t9", 12, "bob", 200));
        Assert.False(await writer2.ApplyPotAward("t9", 12, "bob", 200)); // the (stream_id, version) anchor rejects it
        Assert.Equal(200, await writer2.Balance("bob"));
    }
}
