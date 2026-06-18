defmodule PokerCore.Events.Event do
  @moduledoc """
  The immutable envelope written to the durable log (Kafka, U4). Every state
  mutation the engine produces becomes one `Event`, stamped with:

    * `table_id` — the stream identity (= `stream_id` in KTD-9); also the Kafka
      partition key, which is what guarantees per-table ordering.
    * `version` — the monotonic per-table stream version. Together `(table_id,
      version)` is the natural key the Aurora ledger enforces uniqueness on
      (KTD-9) and the cursor consumers dedupe on (KTD-7).
    * `id` — a deterministic `"<stream>:<version>"` string so replay reproduces
      byte-identical events (supports the U6 `snapshot+tail == full replay`
      invariant); never random.

  `data` is the typed payload struct for the five canonical events named in the
  plan (`HandStarted`, `PlayerBet`, `StreetDealt`, `PotAwarded`, `PlayerLeft`)
  and a plain map for auxiliary engine events (blinds, checks, folds, calls,
  raises, hand-ended). Private hole cards never enter an event — the engine only
  emits a `:hole_cards_dealt` marker with the seats dealt.
  """

  alias PokerCore.Events.{HandStarted, PlayerBet, StreetDealt, PotAwarded, PlayerLeft}

  @type t :: %__MODULE__{
          id: binary(),
          table_id: any(),
          version: non_neg_integer(),
          type: atom(),
          data: struct() | map()
        }

  @enforce_keys [:id, :table_id, :version, :type, :data]
  defstruct [:id, :table_id, :version, :type, :data]

  @doc """
  Stamp a raw engine-emitted map (`%{type: t, ...}`) into a versioned envelope
  for table `table_id` at stream `version`.
  """
  @spec from_engine(map(), any(), non_neg_integer()) :: t()
  def from_engine(%{type: type} = engine_event, table_id, version) do
    %__MODULE__{
      id: event_id(table_id, version),
      table_id: table_id,
      version: version,
      type: type,
      data: payload(type, Map.delete(engine_event, :type))
    }
  end

  @doc """
  Stamp a batch of engine events with consecutive versions starting at
  `from_version + 1`. Returns `{events, last_version}`.
  """
  @spec stamp_batch([map()], any(), non_neg_integer()) :: {[t()], non_neg_integer()}
  def stamp_batch(engine_events, table_id, from_version) do
    {events, last} =
      Enum.reduce(engine_events, {[], from_version}, fn ev, {acc, v} ->
        v = v + 1
        {[from_engine(ev, table_id, v) | acc], v}
      end)

    {Enum.reverse(events), last}
  end

  @doc "The deterministic natural key for a table's stream position."
  @spec event_id(any(), non_neg_integer()) :: binary()
  def event_id(table_id, version), do: "#{stream_key(table_id)}:#{version}"

  @doc "Stable string form of a `table_id` (the `stream_id` of KTD-9)."
  @spec stream_key(any()) :: binary()
  def stream_key(table_id) when is_binary(table_id), do: table_id
  def stream_key(table_id) when is_atom(table_id), do: Atom.to_string(table_id)
  def stream_key(table_id), do: inspect(table_id)

  defp payload(:hand_started, d), do: struct(HandStarted, d)
  defp payload(:player_bet, d), do: struct(PlayerBet, d)
  defp payload(:street_dealt, d), do: struct(StreetDealt, d)
  defp payload(:pot_awarded, d), do: struct(PotAwarded, d)
  defp payload(:player_left, d), do: struct(PlayerLeft, d)
  defp payload(_other, d), do: d
end
