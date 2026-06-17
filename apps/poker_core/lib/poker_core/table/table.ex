defmodule PokerCore.Table do
  @moduledoc """
  The table process: one `:gen_statem` per `table_id`, holding the live hand
  state in its RAM heap (R1).

  This is a thin driver over the pure `PokerCore.Hand.Engine`: it routes player
  commands into the engine, holds the resulting state, and uses a `state_timeout`
  as the per-turn deadline (auto-check if legal, else auto-fold) — the OTP
  primitive that replaces manual timer bookkeeping (KTD-3).

  In production the durable Kafka produce (U4) wraps `apply_action` with a
  deferred reply so the player is acked only after the event is durable. Here,
  with no broker, actions apply synchronously. Event publication, ETS snapshot,
  and PubSub broadcast are the responsibility of later units; this unit emits
  the events as the engine return value.
  """

  @behaviour :gen_statem

  alias PokerCore.Table.{Player, State}

  # ── client API ────────────────────────────────────────────────────

  def start_link(table_id, config \\ %{}) do
    :gen_statem.start_link(__MODULE__, {table_id, config}, [])
  end

  @doc "Seat a player with a buy-in stack (takes effect on the next hand)."
  def join(pid, id, seat, stack), do: :gen_statem.call(pid, {:join, id, seat, stack})

  @doc "Deal a new hand. Returns `:ok` or `{:error, reason}`."
  def start_hand(pid), do: :gen_statem.call(pid, :start_hand)

  @doc "Submit a player action map (`%{seat:, type:, amount?, action_id?}`)."
  def action(pid, action), do: :gen_statem.call(pid, {:action, action})

  @doc "Return the current `State` (for tests / inspection)."
  def state(pid), do: :gen_statem.call(pid, :get_state)

  # ── gen_statem callbacks ──────────────────────────────────────────

  @impl true
  def callback_mode, do: :handle_event_function

  @impl true
  def init({table_id, config}) do
    {:ok, :running, State.new(table_id, config)}
  end

  @impl true
  def handle_event({:call, from}, {:join, id, seat, stack}, :running, data) do
    player = %Player{id: id, seat: seat, stack: stack, status: :sitting_out}
    data = %{data | players: Map.put(data.players, seat, player)}
    {:keep_state, data, [{:reply, from, :ok}]}
  end

  def handle_event({:call, from}, :start_hand, :running, data) do
    case PokerCore.Hand.Engine.start_hand(data) do
      {:ok, data, _events} ->
        {:keep_state, data, [{:reply, from, :ok}, turn_timeout(data)]}

      {:error, reason} ->
        {:keep_state_and_data, [{:reply, from, {:error, reason}}]}
    end
  end

  def handle_event({:call, from}, {:action, action}, :running, data) do
    case PokerCore.Hand.Engine.apply_action(data, action) do
      {:ok, data, events} ->
        {:keep_state, data, [{:reply, from, {:ok, events}}, turn_timeout(data)]}

      {:error, reason} ->
        {:keep_state_and_data, [{:reply, from, {:error, reason}}]}
    end
  end

  def handle_event({:call, from}, :get_state, :running, data) do
    {:keep_state_and_data, [{:reply, from, data}]}
  end

  # Turn deadline expired — auto-act for the player on the clock.
  def handle_event(:state_timeout, :turn, :running, data) do
    auto = auto_action(data, data.to_act)
    {:ok, data, _events} = PokerCore.Hand.Engine.apply_action(data, auto)
    {:keep_state, data, [turn_timeout(data)]}
  end

  # ── helpers ───────────────────────────────────────────────────────

  # Arm (or cancel) the turn timer based on whether someone is on the clock.
  defp turn_timeout(%State{to_act: nil}), do: {:state_timeout, :infinity, :turn}
  defp turn_timeout(%State{} = data), do: {:state_timeout, data.config.turn_ms, :turn}

  defp auto_action(data, seat) do
    type = if State.to_call(data, seat) == 0, do: :check, else: :fold
    %{seat: seat, type: type, action_id: make_ref()}
  end
end
