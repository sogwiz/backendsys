using Arya.Domain.Events;
using Arya.Domain.Hand;
using Arya.Grains.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Hosting;
using Orleans.TestingHost;

namespace Arya.Grains.Tests;

public sealed class ClusterFixture : IDisposable
{
    public TestCluster Cluster { get; }

    public ClusterFixture()
    {
        var builder = new TestClusterBuilder();
        builder.AddSiloBuilderConfigurator<SiloConfigurator>();
        Cluster = builder.Build();
        Cluster.Deploy();
    }

    public void Dispose() => Cluster.StopAllSilos();

    // The grain persists to a "tableStore" provider (in-memory grain storage, which
    // survives deactivation) and emits via ITableEgress (a recording test egress).
    private sealed class SiloConfigurator : ISiloConfigurator
    {
        public void Configure(ISiloBuilder siloBuilder)
        {
            siloBuilder.AddMemoryGrainStorage("tableStore");
            siloBuilder.Services.AddSingleton<ITableEgress, RecordingTableEgress>();
        }
    }
}

public sealed class TableGrainTests(ClusterFixture fixture) : IClassFixture<ClusterFixture>
{
    private ITableGrain Grain(string id) => fixture.Cluster.GrainFactory.GetGrain<ITableGrain>(id);

    private static ActionCommand Action(string userId, ActionType type, int? amount = null, string? actionId = null) =>
        new() { UserId = userId, Type = type, Amount = amount, ActionId = actionId };

    // ThreeHandedDealt seats alice@0, bob@1, carol@2 — map a seat back to its user.
    private static string User(int seat) => new[] { "alice", "bob", "carol" }[seat];

    private async Task<ITableGrain> ThreeHandedDealt(string id)
    {
        var g = Grain(id);
        Assert.True((await g.Join("alice", 0, 200)).Ok);
        Assert.True((await g.Join("bob", 1, 200)).Ok);
        Assert.True((await g.Join("carol", 2, 200)).Ok);
        Assert.True((await g.StartHand()).Ok);
        return g;
    }

    [Fact]
    public async Task Join_ThenStartHand_ThenAction_AdvancesTurn()
    {
        var g = await ThreeHandedDealt("t_flow");
        var view = await g.GetView();
        Assert.Equal(Phase.Preflop, view.Phase);
        int actor = view.ToAct!.Value;

        var result = await g.Apply(Action(User(actor), ActionType.Call, actionId: "a1"));

        Assert.True(result.Ok);
        Assert.NotEqual(actor, result.View!.ToAct);
    }

    [Fact]
    public async Task OutOfTurnAction_IsRejected()
    {
        var g = await ThreeHandedDealt("t_oot");
        int actor = (await g.GetView()).ToAct!.Value;
        int notOnClock = Enumerable.Range(0, 3).First(s => s != actor);

        var result = await g.Apply(Action(User(notOnClock), ActionType.Call));

        Assert.False(result.Ok);
        Assert.Equal("OutOfTurn", result.Error);
    }

    [Fact]
    public async Task DuplicateActionId_IsANoOp()
    {
        var g = await ThreeHandedDealt("t_dup");
        int actor = (await g.GetView()).ToAct!.Value;

        var first = await g.Apply(Action(User(actor), ActionType.Call, actionId: "dup"));
        var afterFirst = first.View!.ToAct;

        var replay = await g.Apply(Action(User(actor), ActionType.Call, actionId: "dup"));

        Assert.True(replay.Ok); // dedupe short-circuits before the out-of-turn check
        Assert.Equal(afterFirst, replay.View!.ToAct); // state unchanged
    }

    [Fact]
    public async Task SingleActivationPerTableId_TwoRefsShareState()
    {
        var a = Grain("t_single");
        var b = Grain("t_single"); // same key -> same activation

        Assert.True((await a.Join("zoe", 0, 200)).Ok);

        var view = await b.GetView();
        Assert.Contains(view.Seats, s => s.Seat == 0 && s.UserId == "zoe");
    }

    [Fact]
    public async Task PublicView_ExposesSharedBoardButNoHoleCards()
    {
        var g = await ThreeHandedDealt("t_view");

        // preflop: no community cards yet
        Assert.Empty((await g.GetView()).Board);

        // limp to the flop
        var v = await g.GetView();
        await g.Apply(Action(User(v.ToAct!.Value), ActionType.Call, actionId: "c0"));
        v = await g.GetView();
        await g.Apply(Action(User(v.ToAct!.Value), ActionType.Call, actionId: "c1"));
        v = await g.GetView();
        await g.Apply(Action(User(v.ToAct!.Value), ActionType.Check, actionId: "c2"));

        var flop = await g.GetView();
        Assert.Equal(Phase.Flop, flop.Phase);
        Assert.Equal(3, flop.Board.Count); // the shared board is public...
        // ...and SeatView carries stacks/status but structurally no hole cards (R7).
        Assert.All(flop.Seats, s => Assert.True(s.Stack >= 0));
    }

    [Fact]
    public async Task SeatTaken_IsRejected()
    {
        var g = Grain("t_seat");
        Assert.True((await g.Join("a", 0, 200)).Ok);
        var dup = await g.Join("b", 0, 200);
        Assert.False(dup.Ok);
        Assert.Equal("seat_taken", dup.Error);
    }

    [Fact]
    public async Task ChipsAreConservedAcrossMultipleHands()
    {
        var g = await ThreeHandedDealt("t_conserve"); // 3 players @ 200 = 600, hand 1 dealt
        const int total = 600;

        for (int hand = 0; hand < 5; hand++)
        {
            // fold around until the hand resolves (uncontested award)
            var view = await g.GetView();
            while (view.Phase != Phase.HandOver && view.ToAct is int seat)
            {
                await g.Apply(Action(User(seat), ActionType.Fold, actionId: $"h{hand}-s{seat}"));
                view = await g.GetView();
            }

            Assert.Equal(Phase.HandOver, view.Phase);
            Assert.Equal(total, view.Seats.Sum(s => s.Stack)); // chip conservation — no rake, nothing lost

            if (hand < 4)
            {
                Assert.True((await g.StartHand()).Ok);
            }
        }
    }

    // drive every seat to check/call down to a real river showdown (nobody folds)
    private async Task PlayDownToShowdown(ITableGrain g)
    {
        var v = await g.GetView();
        int guard = 0;
        while (v.Phase != Phase.HandOver && guard++ < 60)
        {
            int seat = v.ToAct!.Value;
            var sv = v.Seats.First(x => x.Seat == seat);
            var type = v.CurrentBet - sv.CommittedRound > 0 ? ActionType.Call : ActionType.Check;
            await g.Apply(Action(User(seat), type, actionId: $"sd{guard}"));
            v = await g.GetView();
        }

        Assert.Equal(Phase.HandOver, v.Phase);
    }

    [Fact]
    public async Task HoleCards_RevealedAtShowdown_ReachTheAuditStreamButNeverThePublicView()
    {
        var g = await ThreeHandedDealt("t_reveal");
        await PlayDownToShowdown(g);

        var batches = RecordingTableEgress.For("t_reveal");

        // audit: the reveal IS on table.events, carrying real hole cards (for the archive/R12)
        var revealed = batches.SelectMany(b => b.Events).OfType<HandRevealed>().Single();
        Assert.NotEmpty(revealed.Hands);
        Assert.All(revealed.Hands, h => Assert.Equal(2, h.Hole.Count));

        // privacy (R7): TableView.Board is the view's ONLY card surface (SeatView carries
        // none), so no revealed hole card may appear in any published view's board.
        var holeCards = revealed.Hands.SelectMany(h => h.Hole).Select(c => c.ToString()).ToList();
        foreach (var b in batches)
        {
            foreach (var hc in holeCards)
            {
                Assert.DoesNotContain(hc, b.View.Board);
            }
        }
    }

    [Fact]
    public async Task ActionFromAUserNotSeated_IsRejected()
    {
        var g = await ThreeHandedDealt("t_intruder");
        // "mallory" never joined — the grain resolves no seat for her and rejects,
        // so a client cannot act for a seat that isn't theirs.
        var result = await g.Apply(Action("mallory", ActionType.Call, actionId: "x"));
        Assert.False(result.Ok);
        Assert.Equal("not_seated", result.Error);
    }

    [Fact]
    public async Task Mutations_EmitVersionStampedEvents_AndPublishViewWithActionId()
    {
        var g = await ThreeHandedDealt("t_egress"); // StartHand emits a batch

        var afterStart = RecordingTableEgress.For("t_egress");
        var startBatch = afterStart[0];
        Assert.Equal(1, startBatch.FirstVersion);  // stream version starts at 1
        Assert.NotEmpty(startBatch.Events);         // HandStarted, hole-cards, blinds...
        Assert.Null(startBatch.ActionId);           // start_hand carries no action id

        int actor = (await g.GetView()).ToAct!.Value;
        await g.Apply(Action(User(actor), ActionType.Call, actionId: "egA"));

        var batches = RecordingTableEgress.For("t_egress");
        Assert.True(batches.Count >= 2);
        var actionBatch = batches[^1];

        Assert.Equal("egA", actionBatch.ActionId); // action_id correlated for the player ack (KTD-9)
        // versions are contiguous and monotonic across batches
        Assert.Equal(startBatch.FirstVersion + startBatch.Events.Count, actionBatch.FirstVersion);
        Assert.Equal("t_egress", actionBatch.View.TableId);
        // the published view is the public projection — its type carries no hole cards (R7)
        Assert.NotEmpty(actionBatch.View.Seats);
    }
}
