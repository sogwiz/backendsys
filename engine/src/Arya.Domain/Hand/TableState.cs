using System.Collections.Immutable;
using Arya.Domain.Cards;
using PotLayer = Arya.Domain.Pot.Pot; // 'Pot' is also a namespace — alias the type

namespace Arya.Domain.Hand;

public enum Phase
{
    Waiting,
    Preflop,
    Flop,
    Turn,
    River,
    Showdown,
    HandOver,
}

public enum PlayerStatus
{
    Active,
    Folded,
    AllIn,
    SittingOut,
}

/// <summary>A seated player's in-hand state (lives in the table's RAM heap, R1).</summary>
public sealed record Player
{
    public required int Id { get; init; }
    public required int Seat { get; init; }
    public required int Stack { get; init; }

    /// <summary>Authenticated user identity (set when the grain seats the player); null in pure-domain tests.</summary>
    public string? UserId { get; init; }
    public PlayerStatus Status { get; init; } = PlayerStatus.Active;
    public int CommittedTotal { get; init; }
    public int CommittedRound { get; init; }
    public bool HasActed { get; init; }
    public IReadOnlyList<Card> Hole { get; init; } = [];
}

public sealed record TableConfig
{
    public int SmallBlind { get; init; } = 1;
    public int BigBlind { get; init; } = 2;
    public int MinPlayers { get; init; } = 2;
}

/// <summary>Outcome of a completed hand: chips awarded per seat and the pots they came from.</summary>
public sealed record HandResults(IReadOnlyDictionary<int, int> Winners, IReadOnlyList<PotLayer> Pots);

/// <summary>
/// The complete live state of one poker table — pure data; all transitions are
/// pure functions over this record (see <see cref="Engine"/>). Immutable: engine
/// steps return a new <see cref="TableState"/>.
///
/// <see cref="AppliedActions"/> (idempotency, KTD-7) and <see cref="Version"/>
/// (stream version, stamped by the grain in U4/U5) are carried here so the whole
/// table state is one persistable/snapshot-able record.
/// </summary>
public sealed record TableState
{
    public required string TableId { get; init; }
    public TableConfig Config { get; init; } = new();
    public int? Button { get; init; }
    public Phase Phase { get; init; } = Phase.Waiting;
    public IReadOnlyDictionary<int, Player> Players { get; init; } = ImmutableDictionary<int, Player>.Empty;
    public IReadOnlyList<Card> Deck { get; init; } = [];
    public IReadOnlyList<Card> Board { get; init; } = [];
    public byte[]? Seed { get; init; }
    public int HandNo { get; init; }
    public int? ToAct { get; init; }
    public int CurrentBet { get; init; }
    public int MinRaise { get; init; }
    public IReadOnlyList<PotLayer> Pots { get; init; } = [];
    public HandResults? Results { get; init; }
    public ImmutableHashSet<string> AppliedActions { get; init; } = [];
    public long Version { get; init; }

    public static TableState New(string tableId, TableConfig? config = null) =>
        new() { TableId = tableId, Config = config ?? new TableConfig() };

    /// <summary>Seat numbers in ascending order.</summary>
    public IReadOnlyList<int> Seats => Players.Keys.OrderBy(s => s).ToArray();

    /// <summary>Players still in the hand (active or all-in).</summary>
    public IReadOnlyList<Player> InHand =>
        Players.Values.Where(p => p.Status is PlayerStatus.Active or PlayerStatus.AllIn).ToArray();

    /// <summary>Players who can still take an action this round (active only).</summary>
    public IReadOnlyList<Player> Actable =>
        Players.Values.Where(p => p.Status == PlayerStatus.Active).ToArray();

    /// <summary>Chips <paramref name="seat"/> must add to match the current bet.</summary>
    public int ToCall(int seat) => Math.Max(0, CurrentBet - Players[seat].CommittedRound);

    /// <summary>
    /// Next seat after <paramref name="from"/> (cyclic, ascending) whose player
    /// satisfies <paramref name="pred"/>; null if none.
    /// </summary>
    public int? NextSeat(int from, Func<Player, bool> pred)
    {
        var seats = Seats;
        foreach (var seat in seats.Where(s => s > from).Concat(seats.Where(s => s <= from)))
        {
            if (pred(Players[seat]))
            {
                return seat;
            }
        }

        return null;
    }
}
