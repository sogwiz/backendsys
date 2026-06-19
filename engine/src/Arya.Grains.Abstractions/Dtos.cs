using Arya.Domain.Hand;

namespace Arya.Grains.Abstractions;

/// <summary>
/// A player command as it crosses the grain boundary (produced by the edge,
/// consumed from Kafka in U6). The actor is identified by the **authenticated
/// <see cref="UserId"/>**, never a client-supplied seat — the grain resolves the
/// seat from its own seating, so a client cannot act for another seat.
/// <see cref="Type"/> reuses the domain <see cref="ActionType"/>;
/// <see cref="Amount"/> is the target total for Bet/Raise; <see cref="ActionId"/>
/// is the idempotency key (KTD-7).
/// </summary>
[GenerateSerializer]
public sealed record ActionCommand
{
    [Id(0)]
    public required string UserId { get; init; }

    [Id(1)]
    public required ActionType Type { get; init; }

    [Id(2)]
    public int? Amount { get; init; }

    [Id(3)]
    public string? ActionId { get; init; }
}

/// <summary>Result of a mutating grain call: ok/error plus the resulting public view.</summary>
[GenerateSerializer]
public sealed record ApplyResult(
    [property: Id(0)] bool Ok,
    [property: Id(1)] string? Error,
    [property: Id(2)] TableView? View);

[GenerateSerializer]
public sealed record JoinResult([property: Id(0)] bool Ok, [property: Id(1)] string? Error);

/// <summary>A seat in the public view — never carries hole cards.</summary>
[GenerateSerializer]
public sealed record SeatView(
    [property: Id(0)] int Seat,
    [property: Id(1)] string? UserId,
    [property: Id(2)] int Stack,
    [property: Id(3)] PlayerStatus Status,
    [property: Id(4)] int CommittedRound,
    [property: Id(5)] bool HasActed);

/// <summary>
/// The public table state broadcast to players/spectators. Hole cards are
/// stripped (R7) — the board is shared, hands are not. Cards are rendered as
/// short strings (e.g. "Ah") for a language-neutral wire form.
/// </summary>
[GenerateSerializer]
public sealed record TableView
{
    [Id(0)]
    public required string TableId { get; init; }

    [Id(1)]
    public Phase Phase { get; init; }

    [Id(2)]
    public int HandNo { get; init; }

    [Id(3)]
    public int? Button { get; init; }

    [Id(4)]
    public int? ToAct { get; init; }

    [Id(5)]
    public int CurrentBet { get; init; }

    [Id(6)]
    public IReadOnlyList<string> Board { get; init; } = [];

    [Id(7)]
    public IReadOnlyList<SeatView> Seats { get; init; } = [];

    [Id(8)]
    public int Pot { get; init; }

    [Id(9)]
    public long Version { get; init; }
}
