using Arya.Domain.Cards;
using Arya.Domain.Events;
using Arya.Domain.Hand;

namespace Arya.Domain.Tests;

public class EngineTests
{
    private static TableState Table(int[] stacks, TableConfig? config = null)
    {
        var players = stacks
            .Select((stack, seat) => (stack, seat))
            .ToDictionary(
                t => t.seat,
                t => new Player { Id = t.seat, Seat = t.seat, Stack = t.stack, Status = PlayerStatus.SittingOut });

        return TableState.New("t", config) with { Players = players };
    }

    private static int TotalChips(TableState s) => s.Players.Values.Sum(p => p.Stack);

    private static Player Seat(TableState s, int i) => s.Players[i];

    private static TableState Act(TableState s, PlayerAction action)
    {
        var r = Engine.ApplyAction(s, action);
        Assert.True(r.IsOk, $"action rejected: {r.Error}");
        return r.State!;
    }

    private static int Committed(TableState s) => s.Players.Values.Sum(p => p.CommittedTotal);

    // ── start_hand ─────────────────────────────────────────────────────
    [Fact]
    public void StartHand_SetsUpBlindsButtonHoleCardsAndTurn()
    {
        var r = Engine.StartHand(Table([200, 200, 200]), [1, 2, 3]);
        Assert.True(r.IsOk);
        var s = r.State!;

        Assert.Equal(Phase.Preflop, s.Phase);
        Assert.Equal(2, s.CurrentBet);
        Assert.All(s.Players.Values, p => Assert.Equal(2, p.Hole.Count));
        Assert.Equal(46, s.Deck.Count); // 52 - 6 dealt
        Assert.Contains(r.Events, e => e is HandStarted);
        Assert.Equal(2, r.Events.Count(e => e is BlindPosted));
    }

    [Fact]
    public void StartHand_RefusesWithoutEnoughPlayers()
    {
        var r = Engine.StartHand(Table([200]));
        Assert.False(r.IsOk);
        Assert.Equal("not_enough_players", r.Error);
    }

    [Fact]
    public void StartHand_BlindsMoveTheRightChips_TableConserves()
    {
        var s = Engine.StartHand(Table([200, 200, 200]), [9]).State!;
        Assert.Equal(3, Committed(s));
        Assert.Equal(600, TotalChips(s) + Committed(s));
    }

    // ── betting flow ───────────────────────────────────────────────────
    [Fact]
    public void FoldAroundPreflop_AwardsBlindsUncontested_ChipsConserved()
    {
        var s = Engine.StartHand(Table([200, 200, 200]), [5]).State!;
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Fold));
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Fold));

        Assert.Equal(Phase.HandOver, s.Phase);
        Assert.Equal(600, TotalChips(s));
        Assert.Equal(201, s.Players.Values.Max(p => p.Stack));
    }

    [Fact]
    public void LimpedPot_AdvancesToFlopWithFreshRound()
    {
        var s = Engine.StartHand(Table([200, 200, 200]), [5]).State!;
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Call));
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Call));
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Check));

        Assert.Equal(Phase.Flop, s.Phase);
        Assert.Equal(3, s.Board.Count);
        Assert.Equal(0, s.CurrentBet);
        Assert.All(s.Players.Values, p => Assert.Equal(0, p.CommittedRound));
    }

    [Fact]
    public void ARaise_ReopensActionForPlayersWhoAlreadyCalled()
    {
        var s = Engine.StartHand(Table([200, 200, 200]), [5]).State!;
        int firstCaller = s.ToAct!.Value;
        s = Act(s, new PlayerAction(firstCaller, ActionType.Call));
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Raise, 10));

        Assert.False(Seat(s, firstCaller).HasActed);
        Assert.Equal(10, s.CurrentBet);
    }

    // ── idempotency (KTD-7) ────────────────────────────────────────────
    [Fact]
    public void ReplayingSameActionId_IsANoOp()
    {
        var s = Engine.StartHand(Table([200, 200, 200]), [5]).State!;
        var action = new PlayerAction(s.ToAct!.Value, ActionType.Call, ActionId: "abc");

        var r1 = Engine.ApplyAction(s, action);
        var r2 = Engine.ApplyAction(r1.State!, action);

        Assert.Empty(r2.Events);
        Assert.Equal(r1.State!.ToAct, r2.State!.ToAct);
        Assert.Same(r1.State, r2.State);
    }

    // ── all-in run-out ─────────────────────────────────────────────────
    [Fact]
    public void BothAllIn_RunsOutTheBoardToShowdown_ChipsConserved()
    {
        var s = Engine.StartHand(Table([100, 30], new TableConfig { SmallBlind = 1, BigBlind = 2 }), [3]).State!;
        // heads-up: button (seat 0) is SB and acts first preflop
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Raise, 100));
        s = Act(s, new PlayerAction(s.ToAct!.Value, ActionType.Call));

        Assert.Equal(Phase.HandOver, s.Phase);
        Assert.Equal(5, s.Board.Count);
        Assert.Equal(130, TotalChips(s));
    }

    // ── showdown (constructed states) ──────────────────────────────────
    [Fact]
    public void BestHand_WinsTheWholePot()
    {
        var players = new Dictionary<int, Player>
        {
            [0] = new Player
            {
                Id = 0, Seat = 0, Stack = 0, Status = PlayerStatus.Active, CommittedTotal = 100,
                Hole = [new Card(14, Suit.Hearts), new Card(14, Suit.Diamonds)],
            },
            [1] = new Player
            {
                Id = 1, Seat = 1, Stack = 0, Status = PlayerStatus.Active, CommittedTotal = 100,
                Hole = [new Card(13, Suit.Clubs), new Card(2, Suit.Spades)],
            },
        };
        var s = TableState.New("t") with
        {
            Players = players,
            Board =
            [
                new Card(7, Suit.Hearts), new Card(9, Suit.Diamonds), new Card(3, Suit.Clubs),
                new Card(4, Suit.Spades), new Card(5, Suit.Hearts),
            ],
            Phase = Phase.River,
            CurrentBet = 0,
            MinRaise = 2,
            Button = 0,
            ToAct = 0,
        };

        s = Act(s, new PlayerAction(0, ActionType.Check));
        s = Act(s, new PlayerAction(1, ActionType.Check));

        Assert.Equal(Phase.HandOver, s.Phase);
        Assert.Equal(200, Seat(s, 0).Stack);
        Assert.Equal(0, Seat(s, 1).Stack);
    }

    [Fact]
    public void SidePot_ShortAllInWinsMain_DeeperStacksContestTheSide()
    {
        var players = new Dictionary<int, Player>
        {
            [0] = new Player
            {
                Id = 0, Seat = 0, Stack = 0, Status = PlayerStatus.AllIn, CommittedTotal = 30,
                Hole = [new Card(14, Suit.Hearts), new Card(14, Suit.Diamonds)], // aces
            },
            [1] = new Player
            {
                Id = 1, Seat = 1, Stack = 0, Status = PlayerStatus.Active, CommittedTotal = 100,
                Hole = [new Card(13, Suit.Clubs), new Card(13, Suit.Spades)], // kings
            },
            [2] = new Player
            {
                Id = 2, Seat = 2, Stack = 0, Status = PlayerStatus.Active, CommittedTotal = 100,
                Hole = [new Card(12, Suit.Clubs), new Card(12, Suit.Spades)], // queens
            },
        };
        var s = TableState.New("t") with
        {
            Players = players,
            Board =
            [
                new Card(2, Suit.Hearts), new Card(5, Suit.Diamonds), new Card(7, Suit.Clubs),
                new Card(9, Suit.Spades), new Card(11, Suit.Hearts),
            ],
            Phase = Phase.River,
            CurrentBet = 0,
            MinRaise = 2,
            Button = 2,
            ToAct = 1,
        };

        s = Act(s, new PlayerAction(1, ActionType.Check));
        s = Act(s, new PlayerAction(2, ActionType.Check));

        Assert.Equal(Phase.HandOver, s.Phase);
        Assert.Equal(90, Seat(s, 0).Stack); // main pot 30*3
        Assert.Equal(140, Seat(s, 1).Stack); // side pot 70*2
        Assert.Equal(0, Seat(s, 2).Stack);
    }

    // ── showdown reveal (U11: provably-fair + audit fidelity) ──────────
    // Nobody folds — every seat checks/calls down to a real river showdown.
    private static (TableState State, List<IGameEvent> Events) PlayDownToShowdown(TableState start)
    {
        var all = new List<IGameEvent>();
        var s = start;
        while (s.Phase != Phase.HandOver)
        {
            int seat = s.ToAct!.Value;
            var type = s.ToCall(seat) > 0 ? ActionType.Call : ActionType.Check;
            var r = Engine.ApplyAction(s, new PlayerAction(seat, type));
            Assert.True(r.IsOk, $"action rejected: {r.Error}");
            all.AddRange(r.Events);
            s = r.State!;
        }

        return (s, all);
    }

    [Fact]
    public void Showdown_EmitsHandRevealed_WithContestingHands_AndSeedThatOpensTheCommitment()
    {
        byte[] seed = [7, 7, 7, 42];
        var start = Engine.StartHand(Table([200, 200]), seed);
        var commitment = start.Events.OfType<HandStarted>().Single().SeedCommitment;

        var (s, events) = PlayDownToShowdown(start.State!);

        Assert.Equal(Phase.HandOver, s.Phase);
        var revealed = events.OfType<HandRevealed>().Single();

        // both heads-up players checked/called down — both reveal two hole cards
        Assert.Equal(2, revealed.Hands.Count);
        Assert.All(revealed.Hands, h => Assert.Equal(2, h.Hole.Count));

        // the raw seed is revealed and opens the HandStarted commitment (provably fair)
        Assert.NotNull(revealed.Seed);
        Assert.True(revealed.Seed!.SequenceEqual(seed));
        Assert.True(Shuffle.Commitment(revealed.Seed).SequenceEqual(commitment));
    }
}
