using Arya.Domain.Cards;
using Arya.Domain.Events;
using Arya.Domain.Pot;

namespace Arya.Domain.Hand;

/// <summary>Outcome of an engine step: a new state + emitted events, or a rejection reason.</summary>
public sealed record EngineResult(TableState? State, IReadOnlyList<IGameEvent> Events, string? Error)
{
    public bool IsOk => Error is null;

    public static EngineResult Ok(TableState state, IReadOnlyList<IGameEvent> events) => new(state, events, null);

    public static EngineResult Err(string error) => new(null, [], error);
}

/// <summary>
/// Pure transition engine for a Texas Hold'em hand. Every method takes a
/// <see cref="TableState"/> and returns a new one + events (or an error) — no
/// processes, no I/O, no timers. The Orleans grain (U4) drives this engine;
/// keeping it pure is what makes it microsecond-fast (R1) and exhaustively
/// testable.
///
/// Private hole cards never enter an event — only a <see cref="HoleCardsDealt"/>
/// marker with the seats dealt.
/// </summary>
public static class Engine
{
    /// <summary>
    /// Deal a new hand: rotate button, shuffle (from <paramref name="seed"/> if
    /// given, else fresh CSPRNG), post blinds, deal hole cards. The seed flows
    /// into <see cref="HandStarted"/> so replay reproduces the exact deck (KTD-6).
    /// </summary>
    public static EngineResult StartHand(TableState s, byte[]? seed = null)
    {
        if (SeatedSeats(s).Count < s.Config.MinPlayers)
        {
            return EngineResult.Err("not_enough_players");
        }

        seed ??= Shuffle.NewSeed();

        s = s with
        {
            HandNo = s.HandNo + 1,
            Seed = seed,
            Deck = Shuffle.DeriveDeck(seed),
            Board = [],
            Button = NextButton(s),
            Phase = Phase.Preflop,
            CurrentBet = 0,
            MinRaise = s.Config.BigBlind,
            Pots = [],
            Results = null,
            AppliedActions = [],
        };
        s = ResetPlayers(s);

        var (afterDeal, dealEvents) = DealHole(s);
        var (afterBlinds, blindEvents) = PostBlinds(afterDeal);
        afterBlinds = afterBlinds with { ToAct = EnsureActive(afterBlinds, FirstToActPreflop(afterBlinds)) };

        var events = new List<IGameEvent> { HandStartedEvent(afterBlinds) };
        events.AddRange(dealEvents);
        events.AddRange(blindEvents);
        return EngineResult.Ok(afterBlinds, events);
    }

    /// <summary>
    /// Apply a player action. Idempotent on <see cref="PlayerAction.ActionId"/> —
    /// replaying an already-seen action is a no-op (KTD-7).
    /// </summary>
    public static EngineResult ApplyAction(TableState s, PlayerAction action)
    {
        if (action.ActionId is not null && s.AppliedActions.Contains(action.ActionId))
        {
            return EngineResult.Ok(s, []);
        }

        var error = Betting.Validate(s, action);
        if (error is not null)
        {
            return EngineResult.Err(error.Value.ToString());
        }

        var (applied, actionEvents) = DoApply(s, action);
        if (action.ActionId is not null)
        {
            applied = applied with { AppliedActions = applied.AppliedActions.Add(action.ActionId) };
        }

        var (progressed, progressEvents) = Progress(applied);
        return EngineResult.Ok(progressed, [.. actionEvents, .. progressEvents]);
    }

    // ── action effects ─────────────────────────────────────────────────
    private static (TableState, List<IGameEvent>) DoApply(TableState s, PlayerAction a) => a.Type switch
    {
        ActionType.Fold => (
            UpdatePlayer(s, a.Seat, p => p with { Status = PlayerStatus.Folded, HasActed = true }),
            [new PlayerFolded(a.Seat)]),
        ActionType.Check => (
            UpdatePlayer(s, a.Seat, p => p with { HasActed = true }),
            [new PlayerChecked(a.Seat)]),
        ActionType.Call => DoCall(s, a.Seat),
        ActionType.Bet => DoBet(s, a.Seat, a.Amount!.Value),
        ActionType.Raise => DoRaise(s, a.Seat, a.Amount!.Value),
        _ => throw new InvalidOperationException("unreachable: action already validated"),
    };

    private static (TableState, List<IGameEvent>) DoCall(TableState s, int seat)
    {
        int pay = Math.Min(s.ToCall(seat), s.Players[seat].Stack);
        return (Commit(s, seat, pay), [new PlayerCalled(seat, pay)]);
    }

    private static (TableState, List<IGameEvent>) DoBet(TableState s, int seat, int amount)
    {
        s = Reopen(Commit(s, seat, amount), seat) with { CurrentBet = amount, MinRaise = amount };
        return (s, [new PlayerBet(seat, amount)]);
    }

    private static (TableState, List<IGameEvent>) DoRaise(TableState s, int seat, int target)
    {
        int pay = target - s.Players[seat].CommittedRound;
        int raiseSize = target - s.CurrentBet;
        s = Reopen(Commit(s, seat, pay), seat) with
        {
            CurrentBet = target,
            MinRaise = Math.Max(s.MinRaise, raiseSize),
        };
        return (s, [new PlayerRaised(seat, target)]);
    }

    // Move `pay` chips from a player's stack into the pot; mark acted; all-in if busted.
    private static TableState Commit(TableState s, int seat, int pay) =>
        UpdatePlayer(s, seat, p =>
        {
            int stack = p.Stack - pay;
            return p with
            {
                Stack = stack,
                CommittedRound = p.CommittedRound + pay,
                CommittedTotal = p.CommittedTotal + pay,
                HasActed = true,
                Status = stack == 0 ? PlayerStatus.AllIn : p.Status,
            };
        });

    // A bet/raise reopens the round: every other still-active player must act again.
    private static TableState Reopen(TableState s, int actorSeat) =>
        s with
        {
            Players = s.Players.ToDictionary(
                kv => kv.Key,
                kv => kv.Key != actorSeat && kv.Value.Status == PlayerStatus.Active
                    ? kv.Value with { HasActed = false }
                    : kv.Value),
        };

    // ── progression ────────────────────────────────────────────────────
    private static (TableState, List<IGameEvent>) Progress(TableState s)
    {
        if (s.InHand.Count == 1)
        {
            return AwardUncontested(s);
        }

        if (RoundClosed(s))
        {
            return Advance(s);
        }

        return (s with { ToAct = s.NextSeat(s.ToAct!.Value, p => p.Status == PlayerStatus.Active) }, []);
    }

    private static bool RoundClosed(TableState s)
    {
        var actable = s.Actable;
        return actable.Count == 0 || actable.All(p => p.HasActed && p.CommittedRound == s.CurrentBet);
    }

    private static (TableState, List<IGameEvent>) Advance(TableState s) => s.Phase switch
    {
        Phase.Preflop => OpenStreet(s, 3, Phase.Flop),
        Phase.Flop => OpenStreet(s, 1, Phase.Turn),
        Phase.Turn => OpenStreet(s, 1, Phase.River),
        Phase.River => Showdown(s),
        _ => throw new InvalidOperationException($"cannot advance from {s.Phase}"),
    };

    private static (TableState, List<IGameEvent>) OpenStreet(TableState s, int n, Phase phase)
    {
        var drawn = s.Deck.Take(n).ToArray();
        var rest = s.Deck.Skip(n).ToArray();

        s = s with
        {
            Deck = rest,
            Board = [.. s.Board, .. drawn],
            Phase = phase,
            CurrentBet = 0,
            MinRaise = s.Config.BigBlind,
            Players = s.Players.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.Status is PlayerStatus.Active or PlayerStatus.AllIn
                    ? kv.Value with { CommittedRound = 0, HasActed = false }
                    : kv.Value),
        };

        var events = new List<IGameEvent> { new StreetDealt(phase, drawn) };

        // Nobody can act (all-in run-out): immediately deal the next street.
        if (s.Actable.Count == 0)
        {
            var (next, nextEvents) = Advance(s);
            events.AddRange(nextEvents);
            return (next, events);
        }

        return (s with { ToAct = s.NextSeat(s.Button!.Value, p => p.Status == PlayerStatus.Active) }, events);
    }

    private static (TableState, List<IGameEvent>) Showdown(TableState s)
    {
        var entries = s.Players.Values
            .Where(p => p.CommittedTotal > 0)
            .Select(p => new PotEntry(p.Seat, p.CommittedTotal, p.Status == PlayerStatus.Folded))
            .ToList();

        var pots = SidePot.Calculate(entries);
        var players = new Dictionary<int, Player>(s.Players);
        var awards = new Dictionary<int, int>();

        foreach (var pot in pots)
        {
            var ranked = pot.Eligible
                .Select(seat => (seat, value: Evaluator.Evaluate([.. players[seat].Hole, .. s.Board])))
                .ToList();

            var best = ranked.Max(r => r.value);
            var winners = ranked
                .Where(r => r.value.CompareTo(best) == 0)
                .Select(r => r.seat)
                .OrderBy(x => x)
                .ToList();

            foreach (var (seat, chips) in SidePot.Distribute(pot.Amount, winners))
            {
                players[seat] = players[seat] with { Stack = players[seat].Stack + chips };
                awards[seat] = awards.GetValueOrDefault(seat) + chips;
            }
        }

        var results = new HandResults(awards, pots);
        s = s with { Players = players, Phase = Phase.HandOver, ToAct = null, Pots = pots, Results = results };

        // Showdown reveal (U11): the contesting seats' hole cards + the raw seed,
        // for the audit archive only (R7/R12) — egress never sees this event.
        var revealed = s.InHand
            .OrderBy(p => p.Seat)
            .Select(p => new RevealedHand(p.Seat, p.UserId, p.Hole))
            .ToList();
        var events = new List<IGameEvent> { new HandRevealed(revealed, s.Seed) };

        // One PotAwarded per winning seat (ledger credits, KTD-5/U8) + the HandEnded summary.
        foreach (var (seat, chips) in awards.OrderBy(kv => kv.Key))
        {
            events.Add(new PotAwarded(seat, players[seat].UserId, chips, Uncontested: false));
        }

        events.Add(new HandEnded(results));
        return (s, events);
    }

    private static (TableState, List<IGameEvent>) AwardUncontested(TableState s)
    {
        var winner = s.InHand.Single();
        int total = s.Players.Values.Sum(p => p.CommittedTotal);
        var awarded = UpdatePlayer(s, winner.Seat, p => p with { Stack = p.Stack + total });

        var results = new HandResults(new Dictionary<int, int> { [winner.Seat] = total }, []);
        awarded = awarded with { Phase = Phase.HandOver, ToAct = null, Results = results };

        return (awarded,
        [
            new PotAwarded(winner.Seat, winner.UserId, total, Uncontested: true),
            new HandEnded(results),
        ]);
    }

    // ── setup helpers ──────────────────────────────────────────────────
    private static TableState ResetPlayers(TableState s) =>
        s with
        {
            Players = s.Players.ToDictionary(
                kv => kv.Key,
                kv => kv.Value with
                {
                    Status = kv.Value.Stack > 0 ? PlayerStatus.Active : PlayerStatus.SittingOut,
                    CommittedTotal = 0,
                    CommittedRound = 0,
                    HasActed = false,
                    Hole = [],
                }),
        };

    private static (TableState, List<IGameEvent>) DealHole(TableState s)
    {
        var order = OrderedActive(s, s.Button!.Value);
        var players = new Dictionary<int, Player>(s.Players);

        int idx = 0;
        foreach (var seat in order)
        {
            players[seat] = players[seat] with { Hole = [s.Deck[idx], s.Deck[idx + 1]] };
            idx += 2;
        }

        var rest = s.Deck.Skip(idx).ToArray();
        return (s with { Deck = rest, Players = players }, [new HoleCardsDealt(order)]);
    }

    private static (TableState, List<IGameEvent>) PostBlinds(TableState s)
    {
        var ordered = OrderedActive(s, s.Button!.Value);
        int n = ordered.Count;
        int sbSeat = n == 2 ? s.Button.Value : ordered[0];
        int bbSeat = n == 2 ? ordered[0] : ordered[1];

        int sb = Math.Min(s.Config.SmallBlind, s.Players[sbSeat].Stack);
        int bb = Math.Min(s.Config.BigBlind, s.Players[bbSeat].Stack);

        // Blinds are forced, not voluntary action — committed, then marked unacted.
        s = MarkUnacted(MarkUnacted(Commit(Commit(s, sbSeat, sb), bbSeat, bb), sbSeat), bbSeat);
        int currentBet = s.Players.Values.Max(p => p.CommittedRound);
        s = s with { CurrentBet = currentBet, MinRaise = s.Config.BigBlind };

        return (s, [new BlindPosted(sbSeat, sb, Blind.Small), new BlindPosted(bbSeat, bb, Blind.Big)]);
    }

    private static int FirstToActPreflop(TableState s)
    {
        var ordered = OrderedActive(s, s.Button!.Value);
        int n = ordered.Count;
        return n == 2 ? s.Button.Value : ordered[2 % n];
    }

    private static IReadOnlyList<int> OrderedActive(TableState s, int from)
    {
        var seats = s.Actable.Select(p => p.Seat).OrderBy(x => x).ToList();
        return [.. seats.Where(x => x > from), .. seats.Where(x => x <= from)];
    }

    private static IReadOnlyList<int> SeatedSeats(TableState s) =>
        s.Players.Values.Where(p => p.Stack > 0).Select(p => p.Seat).OrderBy(x => x).ToArray();

    private static int? NextButton(TableState s) =>
        s.Button is null
            ? SeatedSeats(s).First()
            : s.NextSeat(s.Button.Value, p => p.Stack > 0) ?? SeatedSeats(s).First();

    private static int? EnsureActive(TableState s, int seat) =>
        s.Players[seat].Status == PlayerStatus.Active
            ? seat
            : s.NextSeat(seat, p => p.Status == PlayerStatus.Active);

    private static TableState MarkUnacted(TableState s, int seat) =>
        UpdatePlayer(s, seat, p => p with { HasActed = false });

    private static TableState UpdatePlayer(TableState s, int seat, Func<Player, Player> f)
    {
        var players = new Dictionary<int, Player>(s.Players);
        players[seat] = f(players[seat]);
        return s with { Players = players };
    }

    private static HandStarted HandStartedEvent(TableState s) =>
        new(s.HandNo, s.Button!.Value, Shuffle.Commitment(s.Seed!));
}
