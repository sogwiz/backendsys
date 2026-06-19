using Arya.Domain.Cards;
using Arya.Domain.Hand;

namespace Arya.Domain.Events;

/// <summary>
/// Marker for the immutable events the engine emits on every transition. The
/// grain (U7) stamps these with table_id + stream version and produces them to
/// the durable log (`table.events`, audit) + Redis egress.
///
/// Privacy boundary (R7): the public egress is a hole-card-free
/// <c>TableView</c> projection — hole cards never reach players. The audit stream
/// is internal (ledger U8, lobby U9, archive U11): in-hand it records only which
/// seats were dealt (<see cref="HoleCardsDealt"/>); at showdown
/// <see cref="HandRevealed"/> carries the contesting hands + the raw seed for the
/// archive. Neither ever crosses to the public feed.
/// </summary>
public interface IGameEvent;

public enum Blind
{
    Small,
    Big,
}

public sealed record HandStarted(int HandNo, int Button, byte[] SeedCommitment) : IGameEvent;

public sealed record HoleCardsDealt(IReadOnlyList<int> Seats) : IGameEvent;

public sealed record BlindPosted(int Seat, int Amount, Blind Blind) : IGameEvent;

public sealed record PlayerFolded(int Seat) : IGameEvent;

public sealed record PlayerChecked(int Seat) : IGameEvent;

public sealed record PlayerCalled(int Seat, int Amount) : IGameEvent;

public sealed record PlayerBet(int Seat, int Amount) : IGameEvent;

public sealed record PlayerRaised(int Seat, int To) : IGameEvent;

public sealed record StreetDealt(Phase Phase, IReadOnlyList<Card> Cards) : IGameEvent;

/// <summary>
/// A pot (or side pot) paid to a seat — a wallet-boundary money event the ledger
/// (U8) credits. <see cref="UserId"/> identifies the wallet (resolved from the
/// seated player); each award is its own event with its own stream version, so
/// the ledger's UNIQUE(stream_id, version) anchor maps one credit per version.
/// </summary>
public sealed record PotAwarded(int Seat, string? UserId, int Amount, bool Uncontested) : IGameEvent;

public sealed record HandEnded(HandResults Results) : IGameEvent;

/// <summary>One contesting seat's revealed hand at showdown.</summary>
public sealed record RevealedHand(int Seat, string? UserId, IReadOnlyList<Card> Hole);

/// <summary>
/// The showdown reveal (U11) — emitted on the <b>audit topic only</b>, never the
/// public egress (R7). Carries every contesting seat's hole cards plus the raw
/// shuffle <see cref="Seed"/>, which opens the <see cref="HandStarted.SeedCommitment"/>
/// (KTD-6) so the deal is provably-fair-verifiable. This is the fidelity the
/// analytics team (R12) needs off the long-term archive for hand history,
/// player-behavior profiles, and collusion/cheating detection. Access to the
/// archive (hole cards) is restricted; the public feed stays hole-card-free.
///
/// <see cref="Seed"/> is null only for constructed showdown states with no deal;
/// every real hand (via <c>Engine.StartHand</c>) carries it.
/// </summary>
public sealed record HandRevealed(IReadOnlyList<RevealedHand> Hands, byte[]? Seed) : IGameEvent;

/// <summary>
/// A seated player left — a wallet-boundary settlement event. Defined now so the
/// log schema is forward-stable; the leave/cash-out path is wired in a later unit.
/// </summary>
public sealed record PlayerLeft(int Seat, int Id, int Stack) : IGameEvent;
