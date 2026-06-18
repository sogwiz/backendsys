namespace Arya.Domain.Hand;

/// <summary>Reason a player action is illegal (null result = legal).</summary>
public enum BetError
{
    NoSuchSeat,
    NotABettingPhase,
    OutOfTurn,
    CannotAct,
    CannotCheck,
    NothingToCall,
    BetNotAllowed,
    InsufficientStack,
    BetTooSmall,
    AmountRequired,
    RaiseWithoutBet,
    RaiseTooSmall,
    UnknownAction,
}

public sealed record BetRange(int Min, int Max);

public sealed record RaiseRange(int Min, int Max);

/// <summary>The legal action types for a seat right now, with their constraints.</summary>
public sealed record LegalActions
{
    public bool Fold { get; init; } = true;
    public bool Check { get; init; }
    public int? Call { get; init; }
    public BetRange? Bet { get; init; }
    public RaiseRange? Raise { get; init; }
}

/// <summary>
/// Legal-action validation for a betting round (pure, R1). Every player action
/// passes <see cref="Validate"/> before the engine mutates state.
///
/// Documented simplification: an all-in raise for less than a full min-raise is
/// permitted but does not reopen betting to players who already acted. Full
/// no-limit reopening semantics are deferred.
/// </summary>
public static class Betting
{
    /// <summary>Validate an action against the current state. Returns null if legal, else the reason.</summary>
    public static BetError? Validate(TableState state, PlayerAction action)
    {
        if (!state.Players.TryGetValue(action.Seat, out var player))
        {
            return BetError.NoSuchSeat;
        }

        if (state.Phase is not (Phase.Preflop or Phase.Flop or Phase.Turn or Phase.River))
        {
            return BetError.NotABettingPhase;
        }

        if (state.ToAct != action.Seat)
        {
            return BetError.OutOfTurn;
        }

        if (player.Status != PlayerStatus.Active)
        {
            return BetError.CannotAct;
        }

        return ValidateType(state, player, action);
    }

    /// <summary>The set of legal action types for <paramref name="seat"/> right now.</summary>
    public static LegalActions LegalActions(TableState state, int seat)
    {
        var player = state.Players[seat];
        int toCall = state.ToCall(seat);
        int maxTo = player.CommittedRound + player.Stack;

        var la = new LegalActions { Fold = true };
        la = toCall == 0
            ? la with { Check = true }
            : la with { Call = Math.Min(toCall, player.Stack) };

        if (state.CurrentBet == 0)
        {
            return la with { Bet = new BetRange(Math.Min(state.Config.BigBlind, player.Stack), player.Stack) };
        }

        if (maxTo > state.CurrentBet)
        {
            return la with { Raise = new RaiseRange(MinRaiseTo(state), maxTo) };
        }

        return la;
    }

    private static BetError? ValidateType(TableState state, Player player, PlayerAction action) =>
        action.Type switch
        {
            ActionType.Fold => null,
            ActionType.Check => state.ToCall(player.Seat) == 0 ? null : BetError.CannotCheck,
            ActionType.Call => state.ToCall(player.Seat) > 0 ? null : BetError.NothingToCall,
            ActionType.Bet => ValidateBet(state, player, action),
            ActionType.Raise => ValidateRaise(state, player, action),
            _ => BetError.UnknownAction,
        };

    private static BetError? ValidateBet(TableState state, Player player, PlayerAction action)
    {
        if (action.Amount is not int amount)
        {
            return BetError.AmountRequired;
        }

        if (state.CurrentBet != 0)
        {
            return BetError.BetNotAllowed;
        }

        if (amount > player.Stack)
        {
            return BetError.InsufficientStack;
        }

        if (amount < Math.Min(state.Config.BigBlind, player.Stack))
        {
            return BetError.BetTooSmall;
        }

        return null;
    }

    private static BetError? ValidateRaise(TableState state, Player player, PlayerAction action)
    {
        if (action.Amount is not int amount)
        {
            return BetError.AmountRequired;
        }

        int maxTo = player.CommittedRound + player.Stack;
        bool allIn = amount == maxTo;

        if (state.CurrentBet == 0)
        {
            return BetError.RaiseWithoutBet;
        }

        if (amount > maxTo)
        {
            return BetError.InsufficientStack;
        }

        if (amount <= state.CurrentBet)
        {
            return BetError.RaiseTooSmall;
        }

        if (allIn)
        {
            return null;
        }

        return amount < MinRaiseTo(state) ? BetError.RaiseTooSmall : null;
    }

    private static int MinRaiseTo(TableState state) => state.CurrentBet + state.MinRaise;
}
