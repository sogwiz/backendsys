defmodule PokerCore.Hand.Betting do
  @moduledoc """
  Legal-action validation for a betting round (pure).

  All checks run against the in-memory `State` only — no I/O — so a command can
  be validated in microseconds (R1). `validate/2` is the single gate every
  player action passes through before the engine mutates state.

  Simplification (documented): an all-in raise for less than a full min-raise is
  permitted but does **not** reopen the betting to players who have already
  acted. Full no-limit reopening semantics are deferred.
  """

  alias PokerCore.Table.State

  @type action :: %{
          required(:seat) => non_neg_integer(),
          required(:type) => :fold | :check | :call | :bet | :raise,
          optional(:amount) => non_neg_integer(),
          optional(:action_id) => any()
        }

  @doc "Validate an action against the current state. Returns `:ok` or `{:error, reason}`."
  @spec validate(State.t(), action()) :: :ok | {:error, atom()}
  def validate(%State{} = state, %{seat: seat} = action) do
    player = Map.get(state.players, seat)

    cond do
      is_nil(player) -> {:error, :no_such_seat}
      state.phase not in [:preflop, :flop, :turn, :river] -> {:error, :not_a_betting_phase}
      state.to_act != seat -> {:error, :out_of_turn}
      player.status != :active -> {:error, :cannot_act}
      true -> validate_type(state, player, action)
    end
  end

  @doc """
  The set of legal action types for `seat` right now, with their constraints.

  Returns a map like `%{fold: true, call: 10, raise: %{min: 20, max: 200}}`.
  """
  @spec legal_actions(State.t(), non_neg_integer()) :: map()
  def legal_actions(%State{} = state, seat) do
    player = Map.fetch!(state.players, seat)
    to_call = State.to_call(state, seat)
    max_to = player.committed_round + player.stack

    base = %{fold: true}

    base =
      if to_call == 0,
        do: Map.put(base, :check, true),
        else: Map.put(base, :call, min(to_call, player.stack))

    cond do
      # No outstanding bet: player may open with a bet.
      state.current_bet == 0 ->
        Map.put(base, :bet, %{min: min(state.config.big_blind, player.stack), max: player.stack})

      # Outstanding bet and player can afford to raise above it.
      max_to > state.current_bet ->
        Map.put(base, :raise, %{min: min_raise_to(state, player), max: max_to})

      true ->
        base
    end
  end

  defp validate_type(_state, _player, %{type: :fold}), do: :ok

  defp validate_type(state, player, %{type: :check}) do
    if State.to_call(state, player.seat) == 0, do: :ok, else: {:error, :cannot_check}
  end

  defp validate_type(state, player, %{type: :call}) do
    if State.to_call(state, player.seat) > 0, do: :ok, else: {:error, :nothing_to_call}
  end

  defp validate_type(state, player, %{type: :bet, amount: amount}) do
    cond do
      state.current_bet != 0 -> {:error, :bet_not_allowed}
      amount > player.stack -> {:error, :insufficient_stack}
      amount < min(state.config.big_blind, player.stack) -> {:error, :bet_too_small}
      true -> :ok
    end
  end

  defp validate_type(_state, _player, %{type: :bet}), do: {:error, :amount_required}

  defp validate_type(state, player, %{type: :raise, amount: amount}) do
    max_to = player.committed_round + player.stack
    all_in? = amount == max_to

    cond do
      state.current_bet == 0 -> {:error, :raise_without_bet}
      amount > max_to -> {:error, :insufficient_stack}
      amount <= state.current_bet -> {:error, :raise_too_small}
      all_in? -> :ok
      amount < min_raise_to(state, player) -> {:error, :raise_too_small}
      true -> :ok
    end
  end

  defp validate_type(_state, _player, %{type: :raise}), do: {:error, :amount_required}
  defp validate_type(_state, _player, _action), do: {:error, :unknown_action}

  defp min_raise_to(state, _player), do: state.current_bet + state.min_raise
end
