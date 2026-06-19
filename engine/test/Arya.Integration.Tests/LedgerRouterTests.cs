using System.Data.Common;
using Arya.Domain.Events;
using Arya.Ledger;
using Arya.Streaming;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arya.Integration.Tests;

/// <summary>
/// The ledger's boundary filter (U8c) over real U7 envelopes (EgressFormat) — so
/// this also pins the U7→U8 wire contract. Only PotAwarded writes; mid-hand and
/// summary events are ignored (the flat-writes mechanism, R4). SQLite-backed.
/// </summary>
public sealed class LedgerRouterTests : IDisposable
{
    private readonly SqliteConnection _keepAlive;
    private readonly LedgerWriter _writer;
    private readonly LedgerEventRouter _router;

    public LedgerRouterTests()
    {
        var cs = $"Data Source=ledrtr_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        _keepAlive = new SqliteConnection(cs);
        _keepAlive.Open();
        Func<DbConnection> factory = () => new SqliteConnection(cs);
        using (var c = factory()) { c.Open(); LedgerSchema.EnsureCreatedAsync(c).GetAwaiter().GetResult(); }

        _writer = new LedgerWriter(factory, new RealSettlement());
        _router = new LedgerEventRouter(_writer, NullLogger<LedgerEventRouter>.Instance);
    }

    public void Dispose() => _keepAlive.Dispose();

    [Fact]
    public async Task PotAwarded_CreditsTheWallet()
    {
        var envelope = EgressFormat.EventEnvelope("t1", 5, new PotAwarded(0, "alice", 100, Uncontested: false));
        Assert.True(await _router.Route(envelope));
        Assert.Equal(100, await _writer.Balance("alice"));
    }

    [Fact]
    public async Task MidHandEvent_IsIgnored_NoWrite()
    {
        var envelope = EgressFormat.EventEnvelope("t1", 6, new PlayerBet(Seat: 0, Amount: 50));
        Assert.False(await _router.Route(envelope)); // not a money boundary
        Assert.Equal(0, await _writer.Balance("alice"));
    }

    [Fact]
    public async Task HandEndedSummary_IsIgnored_CreditsComeFromPotAwarded()
    {
        var results = new Arya.Domain.Hand.HandResults(new Dictionary<int, int> { [0] = 100 }, []);
        var envelope = EgressFormat.EventEnvelope("t1", 7, new HandEnded(results));
        Assert.False(await _router.Route(envelope));
    }

    [Fact]
    public async Task PotAwarded_WithoutUserId_IsSkipped()
    {
        var envelope = EgressFormat.EventEnvelope("t1", 8, new PotAwarded(0, UserId: null, Amount: 100, Uncontested: false));
        Assert.False(await _router.Route(envelope));
    }
}
