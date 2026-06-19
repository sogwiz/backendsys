using Arya.Domain.Cards;
using Arya.Domain.Hand;

namespace Arya.Domain.Events;

/// <summary>
/// Marker for the immutable events the engine emits on every transition. The
/// grain (U7) stamps these with table_id + stream version and produces them to
/// the durable log (audit) + Redis egress. Private hole cards never appear in an
/// event — only <see cref="HoleCardsDealt"/> records which seats were dealt.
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

/// <summary>
/// A seated player left — a wallet-boundary settlement event. Defined now so the
/// log schema is forward-stable; the leave/cash-out path is wired in a later unit.
/// </summary>
public sealed record PlayerLeft(int Seat, int Id, int Stack) : IGameEvent;
