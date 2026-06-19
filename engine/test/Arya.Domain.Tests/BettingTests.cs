using Arya.Domain.Hand;

namespace Arya.Domain.Tests;

public class BettingTests
{
    // A 3-handed table, deterministic seed, dealt to preflop.
    private static TableState Dealt()
    {
        var players = Enumerable
            .Range(0, 3)
            .ToDictionary(
                seat => seat,
                seat => new Player { Id = seat, Seat = seat, Stack = 200, Status = PlayerStatus.SittingOut });

        var result = Engine.StartHand(TableState.New("t") with { Players = players }, [7, 7, 7, 7]);
        Assert.True(result.IsOk);
        return result.State!;
    }

    [Fact]
    public void PreflopSetup_BlindsPosted_UtgToAct()
    {
        var s = Dealt();
        Assert.Equal(Phase.Preflop, s.Phase);
        Assert.Equal(s.Config.BigBlind, s.CurrentBet);
        Assert.Equal(0, s.ToAct); // 3-handed: first to act is left of the big blind
        Assert.Equal(2, s.Players[0].Hole.Count);
    }

    [Fact]
    public void RejectsActionFromASeatNotOnTheClock()
    {
        var s = Dealt();
        Assert.Equal(BetError.OutOfTurn, Betting.Validate(s, new PlayerAction(1, ActionType.Call)));
    }

    [Fact]
    public void RejectsCheckWhenFacingABet()
    {
        var s = Dealt();
        Assert.Equal(BetError.CannotCheck, Betting.Validate(s, new PlayerAction(s.ToAct!.Value, ActionType.Check)));
    }

    [Fact]
    public void AllowsFoldAndCallFacingTheBigBlind()
    {
        var s = Dealt();
        Assert.Null(Betting.Validate(s, new PlayerAction(s.ToAct!.Value, ActionType.Fold)));
        Assert.Null(Betting.Validate(s, new PlayerAction(s.ToAct.Value, ActionType.Call)));
    }

    [Fact]
    public void RejectsARaiseBelowTheMinimum()
    {
        var s = Dealt();
        // current_bet is bb (2), min raise to is 4; raising to 3 is illegal
        Assert.Equal(BetError.RaiseTooSmall, Betting.Validate(s, new PlayerAction(s.ToAct!.Value, ActionType.Raise, 3)));
        Assert.Null(Betting.Validate(s, new PlayerAction(s.ToAct.Value, ActionType.Raise, 4)));
    }

    [Fact]
    public void RejectsARaiseBeyondTheStack()
    {
        var s = Dealt();
        Assert.Equal(
            BetError.InsufficientStack,
            Betting.Validate(s, new PlayerAction(s.ToAct!.Value, ActionType.Raise, 9_999)));
    }

    [Fact]
    public void AllInRaiseBelowTheMinIncrement_IsStillNotARaiseWhenBelowCurrentBet()
    {
        // seat 0 can only reach 3 total; current bet is 10 — so "raising" is just a call-allin.
        var players = new Dictionary<int, Player>
        {
            [0] = new Player { Id = 0, Seat = 0, Stack = 3, Status = PlayerStatus.Active, CommittedRound = 0 },
            [1] = new Player { Id = 1, Seat = 1, Stack = 200, Status = PlayerStatus.Active, CommittedRound = 10 },
        };
        var s = TableState.New("t") with
        {
            Players = players,
            Phase = Phase.Flop,
            CurrentBet = 10,
            MinRaise = 10,
            ToAct = 0,
        };

        int maxTo = 0 + 3;
        Assert.Equal(BetError.RaiseTooSmall, Betting.Validate(s, new PlayerAction(0, ActionType.Raise, 2)));
        Assert.True(maxTo <= s.CurrentBet);
        Assert.Equal(BetError.RaiseTooSmall, Betting.Validate(s, new PlayerAction(0, ActionType.Raise, maxTo)));
    }

    [Fact]
    public void LegalActions_FacingTheBigBlind_FoldCallRaise()
    {
        var s = Dealt();
        var la = Betting.LegalActions(s, s.ToAct!.Value);
        Assert.True(la.Fold);
        Assert.Equal(s.Config.BigBlind, la.Call);
        Assert.NotNull(la.Raise);
        Assert.Equal(s.CurrentBet + s.MinRaise, la.Raise!.Min);
        Assert.Equal(200, la.Raise.Max);
    }

    [Fact]
    public void LegalActions_NoOutstandingBet_CheckAndBetOffered()
    {
        var players = new Dictionary<int, Player>
        {
            [0] = new Player { Id = 0, Seat = 0, Stack = 100, Status = PlayerStatus.Active, CommittedRound = 0 },
            [1] = new Player { Id = 1, Seat = 1, Stack = 100, Status = PlayerStatus.Active, CommittedRound = 0 },
        };
        var s = TableState.New("t") with
        {
            Players = players,
            Phase = Phase.Flop,
            CurrentBet = 0,
            MinRaise = 2,
            ToAct = 0,
        };

        var la = Betting.LegalActions(s, 0);
        Assert.True(la.Check);
        Assert.NotNull(la.Bet);
        Assert.Equal(2, la.Bet!.Min);
        Assert.Equal(100, la.Bet.Max);
        Assert.Null(la.Call);
    }
}
