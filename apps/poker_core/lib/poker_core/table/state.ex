defmodule PokerCore.Table.Player do
  @moduledoc "A seated player's in-hand state (lives in the table's RAM heap)."

  @type status :: :active | :folded | :allin | :sitting_out
  @type t :: %__MODULE__{
          id: any(),
          seat: non_neg_integer(),
          stack: non_neg_integer(),
          status: status(),
          committed_total: non_neg_integer(),
          committed_round: non_neg_integer(),
          has_acted: boolean(),
          hole: [PokerCore.Cards.Deck.card()]
        }

  defstruct [
    :id,
    :seat,
    :stack,
    status: :active,
    committed_total: 0,
    committed_round: 0,
    has_acted: false,
    hole: []
  ]
end

defmodule PokerCore.Table.State do
  @moduledoc """
  The complete live state of one poker table — the value that lives exclusively
  in the table process's RAM heap (R1). Pure data; all transitions are pure
  functions over this struct (see `PokerCore.Hand.Engine`).
  """

  alias PokerCore.Table.Player

  @type phase :: :waiting | :preflop | :flop | :turn | :river | :showdown | :hand_over

  @type t :: %__MODULE__{
          table_id: any(),
          config: map(),
          button: non_neg_integer() | nil,
          phase: phase(),
          players: %{non_neg_integer() => Player.t()},
          deck: [PokerCore.Cards.Deck.card()],
          board: [PokerCore.Cards.Deck.card()],
          seed: binary() | nil,
          hand_no: non_neg_integer(),
          to_act: non_neg_integer() | nil,
          current_bet: non_neg_integer(),
          min_raise: non_neg_integer(),
          applied_actions: MapSet.t(),
          pots: [PokerCore.Pot.SidePot.pot()],
          results: map() | nil,
          version: non_neg_integer()
        }

  defstruct table_id: nil,
            config: %{small_blind: 1, big_blind: 2, min_players: 2, turn_ms: 15_000},
            button: nil,
            phase: :waiting,
            players: %{},
            deck: [],
            board: [],
            seed: nil,
            hand_no: 0,
            to_act: nil,
            current_bet: 0,
            min_raise: 0,
            applied_actions: MapSet.new(),
            pots: [],
            results: nil,
            # Monotonic per-table stream version: the domain-level sequence number
            # stamped onto every produced event (U4). Parallels the Kafka offset the
            # producer assigns; survives in snapshots for replay (U6).
            version: 0

  @doc "Create a fresh table with the given id and (optional) config overrides."
  @spec new(any(), map()) :: t()
  def new(table_id, config \\ %{}) do
    %__MODULE__{table_id: table_id, config: Map.merge(default_config(), config)}
  end

  def default_config, do: %{small_blind: 1, big_blind: 2, min_players: 2, turn_ms: 15_000}

  @doc "Seat numbers in ascending order."
  @spec seats(t()) :: [non_neg_integer()]
  def seats(%__MODULE__{players: players}), do: players |> Map.keys() |> Enum.sort()

  @doc "Players still in the hand (not folded, not sitting out): active or all-in."
  @spec in_hand(t()) :: [Player.t()]
  def in_hand(%__MODULE__{players: players}),
    do: players |> Map.values() |> Enum.filter(&(&1.status in [:active, :allin]))

  @doc "Players who can still take an action this round (active only)."
  @spec actable(t()) :: [Player.t()]
  def actable(%__MODULE__{players: players}),
    do: players |> Map.values() |> Enum.filter(&(&1.status == :active))

  @doc "The chips `seat` must add to match the current bet (0 if already matched)."
  @spec to_call(t(), non_neg_integer()) :: non_neg_integer()
  def to_call(%__MODULE__{} = state, seat) do
    player = Map.fetch!(state.players, seat)
    max(0, state.current_bet - player.committed_round)
  end

  @doc """
  The next seat after `from` (cyclic, ascending) whose player satisfies `pred`.
  Returns nil if none match.
  """
  @spec next_seat(t(), non_neg_integer(), (Player.t() -> boolean())) ::
          non_neg_integer() | nil
  def next_seat(%__MODULE__{} = state, from, pred) do
    seats = seats(state)
    {le, gt} = Enum.split_while(seats, &(&1 <= from))

    (gt ++ le)
    |> Enum.find(fn seat -> pred.(Map.fetch!(state.players, seat)) end)
  end
end
