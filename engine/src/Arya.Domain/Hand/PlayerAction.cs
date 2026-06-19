namespace Arya.Domain.Hand;

public enum ActionType
{
    Fold,
    Check,
    Call,
    Bet,
    Raise,
}

/// <summary>
/// A player command. <see cref="Amount"/> is the target total for Bet/Raise
/// (null otherwise). <see cref="ActionId"/> is the client-supplied idempotency
/// key; replaying the same id is a no-op (KTD-7).
/// </summary>
public sealed record PlayerAction(int Seat, ActionType Type, int? Amount = null, string? ActionId = null);
