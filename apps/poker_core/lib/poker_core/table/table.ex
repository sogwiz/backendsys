defmodule PokerCore.Table do
  @moduledoc """
  The table process: one `:gen_statem` per `table_id`, holding the live hand
  state in its RAM heap (R1).

  It is a thin driver over the pure `PokerCore.Hand.Engine`: it routes player
  commands into the engine, holds the resulting state, and uses a `state_timeout`
  as the per-turn deadline (auto-check if legal, else auto-fold) — the OTP
  primitive that replaces manual timer bookkeeping (KTD-3).

  ## Durable-before-ack (U4, KTD-2)

  A confirmed real-money action must be durable off-node **before** the acting
  player is acked (R2). The handler does not block its mailbox on the broker
  round-trip; instead it:

    1. validates the command against in-memory state (µs) via the pure engine,
       computing the *candidate* next state without committing it;
    2. produces the resulting events to the durable log (partition key =
       `table_id`) asynchronously, holding the caller's `from` and the candidate
       in `pending`, and replies to nothing yet (deferred reply);
    3. on the broker ack, commits the candidate, acks the player, then (later
       units) snapshots to ETS (U5) and broadcasts the public view (U8);
    4. on broker failure, replies an error and leaves state **unmutated** — no
       acked-then-lost write.

  While a produce is in flight the table refuses new mutations
  (`{:error, :awaiting_durability}`) — correct for poker, where the next player
  cannot act until the current action resolves (confirm-then-broadcast) — but
  stays responsive to reads and to the incoming ack.

  The loop data is `%{state: State.t(), pending: pending() | nil}`; `pending`
  keeps the transport concern out of the domain `State` (which is what gets
  snapshotted in U6).
  """

  @behaviour :gen_statem

  alias PokerCore.Table.{Player, State}
  alias PokerCore.Events.Event
  alias PokerCore.Hand.Engine
  alias PokerCore.Producer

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
    {:ok, :running, %{state: State.new(table_id, config), pending: nil}}
  end

  # Reads are always serviced, even mid-produce (mailbox not blocked).
  @impl true
  def handle_event({:call, from}, :get_state, :running, data) do
    {:keep_state_and_data, [{:reply, from, data.state}]}
  end

  # While a durable produce is in flight, refuse new mutations.
  def handle_event({:call, from}, cmd, :running, %{pending: pending})
      when pending != nil and
             (cmd == :start_hand or (is_tuple(cmd) and elem(cmd, 0) in [:join, :action])) do
    {:keep_state_and_data, [{:reply, from, {:error, :awaiting_durability}}]}
  end

  def handle_event({:call, from}, {:join, id, seat, stack}, :running, data) do
    player = %Player{id: id, seat: seat, stack: stack, status: :sitting_out}
    state = %{data.state | players: Map.put(data.state.players, seat, player)}
    {:keep_state, %{data | state: state}, [{:reply, from, :ok}]}
  end

  def handle_event({:call, from}, :start_hand, :running, data) do
    case Engine.start_hand(data.state) do
      {:ok, next, events} -> begin_durable(data, from, next, events, fn _ -> :ok end)
      {:error, reason} -> {:keep_state_and_data, [{:reply, from, {:error, reason}}]}
    end
  end

  def handle_event({:call, from}, {:action, action}, :running, data) do
    case Engine.apply_action(data.state, action) do
      # Idempotent replay (KTD-7): nothing new to make durable — ack immediately.
      {:ok, next, []} ->
        {:keep_state, %{data | state: next}, [{:reply, from, {:ok, []}}]}

      {:ok, next, events} ->
        begin_durable(data, from, next, events, fn evs -> {:ok, evs} end)

      {:error, reason} ->
        {:keep_state_and_data, [{:reply, from, {:error, reason}}]}
    end
  end

  # Broker confirmed the write is durable → commit the candidate and ack.
  def handle_event(
        :info,
        {:produce_ack, ref, {:ok, _offset}},
        :running,
        %{pending: %{ref: ref} = p} = data
      ) do
    data = %{data | state: p.next_state, pending: nil}

    # U5: snapshot `p.next_state` to ETS here (fast-restart cache).
    # U8: broadcast the public view of `p.next_state` / `p.events` to seated players here.

    replies = if p.from, do: [{:reply, p.from, p.on_ok.(p.events)}], else: []
    {:keep_state, data, replies ++ [turn_timeout(data.state)]}
  end

  # Broker failed → reply error, leave state unmutated (R2), re-arm the clock.
  def handle_event(
        :info,
        {:produce_ack, ref, {:error, reason}},
        :running,
        %{pending: %{ref: ref} = p} = data
      ) do
    data = %{data | pending: nil}
    replies = if p.from, do: [{:reply, p.from, {:error, reason}}], else: []
    {:keep_state, data, replies ++ [turn_timeout(data.state)]}
  end

  # Stale ack for a superseded produce — ignore.
  def handle_event(:info, {:produce_ack, _ref, _result}, :running, _data) do
    :keep_state_and_data
  end

  # Turn deadline expired — auto-act for the player on the clock, durably.
  #
  # gen_statem discards an already-fired state_timeout when the clock is reset
  # (begin_durable disarms to :infinity during a produce; every transition to
  # `to_act = nil` re-arms via turn_timeout/1) — so in practice this only runs
  # with a live `to_act` and `pending == nil`. The nil guard is belt-and-
  # suspenders: it keeps crash-safety from depending on that timing guarantee in
  # a money-critical FSM (a stray timeout after a hand ends must never crash).
  def handle_event(:state_timeout, :turn, :running, %{state: %State{to_act: nil}}) do
    :keep_state_and_data
  end

  def handle_event(:state_timeout, :turn, :running, data) do
    seat = data.state.to_act
    auto = auto_action(data.state, seat)

    case Engine.apply_action(data.state, auto) do
      {:ok, next, []} -> {:keep_state, %{data | state: next}, [turn_timeout(next)]}
      {:ok, next, events} -> begin_durable(data, nil, next, events, fn _ -> :ok end)
    end
  end

  # ── helpers ───────────────────────────────────────────────────────

  # Stamp the engine events with monotonic stream versions, produce them to the
  # durable log, and park the candidate state + caller until the broker acks.
  defp begin_durable(data, from, next, events, on_ok) do
    table_id = data.state.table_id
    {stamped, last_version} = Event.stamp_batch(events, table_id, data.state.version)
    next = %{next | version: last_version}

    ref = make_ref()
    :ok = Producer.produce(table_id, stamped, ref: ref, reply_to: self())

    pending = %{from: from, ref: ref, next_state: next, events: stamped, on_ok: on_ok}
    # Disarm the turn clock until the write commits (re-armed on ack).
    {:keep_state, %{data | pending: pending}, [{:state_timeout, :infinity, :turn}]}
  end

  # Arm (or cancel) the turn timer based on whether someone is on the clock.
  defp turn_timeout(%State{to_act: nil}), do: {:state_timeout, :infinity, :turn}
  defp turn_timeout(%State{} = s), do: {:state_timeout, s.config.turn_ms, :turn}

  defp auto_action(%State{} = s, seat) do
    type = if State.to_call(s, seat) == 0, do: :check, else: :fold
    %{seat: seat, type: type, action_id: make_ref()}
  end
end
