using Arya.Domain.Events;
using Arya.Domain.Hand;
using Arya.Lobby;
using Arya.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arya.Integration.Tests;

/// <summary>
/// The lobby projection (U9) over real U7 envelopes (EgressFormat) — pins the
/// U7→U9 contract and verifies the read model is built from the event stream
/// (never Aurora). In-memory store; real Redis is exercised in U10.
/// </summary>
public class LobbyProjectorTests
{
    private static (LobbyProjector projector, InMemoryLobbyStore store) New()
    {
        var store = new InMemoryLobbyStore();
        return (new LobbyProjector(store, NullLogger<LobbyProjector>.Instance), store);
    }

    private static string Env(long version, IGameEvent evt) => EgressFormat.EventEnvelope("t1", version, evt);

    [Fact]
    public async Task HandStarted_MarksPlayingWithHandNumber()
    {
        var (p, store) = New();
        await p.Project(Env(1, new HandStarted(HandNo: 7, Button: 0, SeedCommitment: [1, 2, 3])));

        var e = await store.Get("t1");
        Assert.NotNull(e);
        Assert.Equal("playing", e!.Status);
        Assert.Equal(7, e.HandNo);
    }

    [Fact]
    public async Task HoleCardsDealt_SetsPlayerCount()
    {
        var (p, store) = New();
        await p.Project(Env(2, new HoleCardsDealt([0, 1, 2])));
        Assert.Equal(3, (await store.Get("t1"))!.Players);
    }

    [Fact]
    public async Task HandEnded_MarksWaitingAndRecordsPot()
    {
        var (p, store) = New();
        var results = new HandResults(new Dictionary<int, int> { [0] = 120, [1] = 0 }, []);
        await p.Project(Env(3, new HandEnded(results)));

        var e = await store.Get("t1");
        Assert.Equal("waiting", e!.Status);
        Assert.Equal(120, e.AvgPot); // pot = sum of winners
    }

    [Fact]
    public async Task AvgPot_AveragesAcrossHands()
    {
        var (p, store) = New();
        await p.Project(Env(3, new HandEnded(new HandResults(new Dictionary<int, int> { [0] = 100 }, []))));
        await p.Project(Env(7, new HandEnded(new HandResults(new Dictionary<int, int> { [1] = 200 }, []))));
        Assert.Equal(150, (await store.Get("t1"))!.AvgPot);
    }

    [Fact]
    public async Task MidHandEvents_AreIgnored()
    {
        var (p, store) = New();
        await p.Project(Env(2, new PlayerBet(Seat: 0, Amount: 50)));
        Assert.Null(await store.Get("t1")); // no lobby entry created for a mid-hand event
    }

    [Fact]
    public async Task ReadApi_ListsProjectedTables()
    {
        var store = new InMemoryLobbyStore();
        var p = new LobbyProjector(store, NullLogger<LobbyProjector>.Instance);
        await p.Project(EgressFormat.EventEnvelope("t1", 1, new HandStarted(1, 0, [1])));
        await p.Project(EgressFormat.EventEnvelope("t2", 1, new HandStarted(1, 0, [1])));

        var read = new LobbyReadApi(store);
        var tables = await read.ActiveTables();
        Assert.Equal(2, tables.Count);
        Assert.Contains(tables, t => t.TableId == "t1");
        Assert.Contains(tables, t => t.TableId == "t2");
    }
}
