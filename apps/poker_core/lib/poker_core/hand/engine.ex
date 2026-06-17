defmodule PokerCore.Hand.Engine do
  @moduledoc """
  Pure transition engine for a Texas Hold'em hand.

  Every function takes a `State` and returns either `{:ok, new_state, events}`
  or `{:error, reason}` — no processes, no I/O, no timers. The `:gen_statem`
  table process (`PokerCore.Table`) drives this engine; keeping the logic pure
  is what makes it microsecond-fast (R1) and exhaustively testable.

  Events are plain maps with a `:type` key. In production the table publishes
  them to Kafka before acking (U4); here they are returned so callers (and
  tests) can observe every mutation. Private hole cards are never placed in
  events — only a `:hole_cards_dealt` marker with the seats dealt.
  """

  alias PokerCore.Cards.{Evaluator, Shuffle}
  alias PokerCore.Pot.SidePot
  alias PokerCore.Hand.Betting
  alias PokerCore.Table.State

  @doc """
  Deal a new hand: rotate button, shuffle, post blinds, deal hole cards.

  `opts[:seed]` injects a fixed shuffle seed — used by tests for determinism
  and by recovery to reproduce the exact deck on replay (KTD-6).
  """
  @spec start_hand(State.t(), keyword()) :: {:ok, State.t(), [map()]} | {:error, atom()}
  def start_hand(%State{} = s, opts \\ []) do
    if length(seated_seats(s)) < s.config.min_players do
      {:error, :not_enough_players}
    else
      seed = Keyword.get(opts, :seed) || Shuffle.new_seed()

      s =
        %{
          s
          | hand_no: s.hand_no + 1,
            seed: seed,
            deck: Shuffle.derive_deck(seed),
            board: [],
            button: next_button(s),
            phase: :preflop,
            current_bet: 0,
            min_raise: s.config.big_blind,
            pots: [],
            results: nil,
            applied_actions: MapSet.new()
        }
        |> reset_players()

      {s, deal_ev} = deal_hole(s)
      {s, blind_ev} = post_blinds(s)
      s = %{s | to_act: ensure_active(s, first_to_act_preflop(s))}

      {:ok, s, [hand_started_event(s) | deal_ev ++ blind_ev]}
    end
  end

  @doc """
  Apply a player action. Idempotent on `:action_id` — replaying an already-seen
  action is a no-op (KTD-7). Returns the new state and the events produced.
  """
  @spec apply_action(State.t(), Betting.action()) ::
          {:ok, State.t(), [map()]} | {:error, atom()}
  def apply_action(%State{} = s, action) do
    id = Map.get(action, :action_id)

    if id != nil and MapSet.member?(s.applied_actions, id) do
      {:ok, s, []}
    else
      case Betting.validate(s, action) do
        {:error, reason} ->
          {:error, reason}

        :ok ->
          {s, ev} = do_apply(s, action)
          s = if id, do: %{s | applied_actions: MapSet.put(s.applied_actions, id)}, else: s
          {s, ev2} = progress(s)
          {:ok, s, ev ++ ev2}
      end
    end
  end

  # ── action effects ────────────────────────────────────────────────

  defp do_apply(s, %{seat: seat, type: :fold}) do
    s = update_player(s, seat, fn p -> %{p | status: :folded, has_acted: true} end)
    {s, [%{type: :player_folded, seat: seat}]}
  end

  defp do_apply(s, %{seat: seat, type: :check}) do
    s = update_player(s, seat, fn p -> %{p | has_acted: true} end)
    {s, [%{type: :player_checked, seat: seat}]}
  end

  defp do_apply(s, %{seat: seat, type: :call}) do
    pay = min(State.to_call(s, seat), player(s, seat).stack)
    s = commit(s, seat, pay)
    {s, [%{type: :player_called, seat: seat, amount: pay}]}
  end

  defp do_apply(s, %{seat: seat, type: :bet, amount: amount}) do
    s =
      s
      |> commit(seat, amount)
      |> reopen(seat)
      |> Map.put(:current_bet, amount)
      |> Map.put(:min_raise, amount)

    {s, [%{type: :player_bet, seat: seat, amount: amount}]}
  end

  defp do_apply(s, %{seat: seat, type: :raise, amount: target}) do
    pay = target - player(s, seat).committed_round
    raise_size = target - s.current_bet

    s =
      s
      |> commit(seat, pay)
      |> reopen(seat)
      |> Map.put(:current_bet, target)
      |> Map.update!(:min_raise, &max(&1, raise_size))

    {s, [%{type: :player_raised, seat: seat, to: target}]}
  end

  # Move `pay` chips from a player's stack into the pot; mark them acted; all-in if busted.
  defp commit(s, seat, pay) do
    update_player(s, seat, fn p ->
      stack = p.stack - pay
      status = if stack == 0, do: :allin, else: p.status

      %{
        p
        | stack: stack,
          committed_round: p.committed_round + pay,
          committed_total: p.committed_total + pay,
          has_acted: true,
          status: status
      }
    end)
  end

  # A bet/raise reopens the round: every other still-active player must act again.
  defp reopen(s, actor_seat) do
    players =
      Map.new(s.players, fn {seat, p} ->
        if seat != actor_seat and p.status == :active,
          do: {seat, %{p | has_acted: false}},
          else: {seat, p}
      end)

    %{s | players: players}
  end

  # ── progression ───────────────────────────────────────────────────

  defp progress(s) do
    cond do
      match?([_one], State.in_hand(s)) -> award_uncontested(s)
      round_closed?(s) -> advance(s)
      true -> {%{s | to_act: State.next_seat(s, s.to_act, &(&1.status == :active))}, []}
    end
  end

  defp round_closed?(s) do
    case State.actable(s) do
      [] -> true
      actable -> Enum.all?(actable, &(&1.has_acted and &1.committed_round == s.current_bet))
    end
  end

  defp advance(%{phase: :preflop} = s), do: open_street(s, 3, :flop)
  defp advance(%{phase: :flop} = s), do: open_street(s, 1, :turn)
  defp advance(%{phase: :turn} = s), do: open_street(s, 1, :river)
  defp advance(%{phase: :river} = s), do: showdown(s)

  defp open_street(s, n, phase) do
    {drawn, rest} = Enum.split(s.deck, n)

    players =
      Map.new(s.players, fn {seat, p} ->
        if p.status in [:active, :allin],
          do: {seat, %{p | committed_round: 0, has_acted: false}},
          else: {seat, p}
      end)

    s = %{
      s
      | deck: rest,
        board: s.board ++ drawn,
        phase: phase,
        players: players,
        current_bet: 0,
        min_raise: s.config.big_blind
    }

    ev = [%{type: :street_dealt, phase: phase, cards: drawn}]

    case State.actable(s) do
      # nobody can act (all-in run-out): immediately deal the next street
      [] ->
        {s2, ev2} = advance(s)
        {s2, ev ++ ev2}

      _ ->
        {%{s | to_act: State.next_seat(s, s.button, &(&1.status == :active))}, ev}
    end
  end

  defp showdown(s) do
    entries =
      for p <- Map.values(s.players), p.committed_total > 0 do
        %{player: p.seat, contributed: p.committed_total, folded: p.status == :folded}
      end

    pots = SidePot.calculate(entries)

    {players, awards} =
      Enum.reduce(pots, {s.players, %{}}, fn pot, {players, awards} ->
        ranked =
          for seat <- pot.eligible do
            {seat, Evaluator.evaluate(Map.fetch!(players, seat).hole ++ s.board)}
          end

        best = ranked |> Enum.map(&elem(&1, 1)) |> Enum.max()

        winners =
          ranked
          |> Enum.filter(fn {_s, v} -> v == best end)
          |> Enum.map(&elem(&1, 0))
          |> Enum.sort()

        dist = SidePot.distribute(pot.amount, winners)

        players =
          Enum.reduce(dist, players, fn {seat, chips}, pl ->
            Map.update!(pl, seat, &%{&1 | stack: &1.stack + chips})
          end)

        {players, Map.merge(awards, dist, fn _k, a, b -> a + b end)}
      end)

    results = %{winners: awards, pots: pots}
    s = %{s | players: players, phase: :hand_over, to_act: nil, pots: pots, results: results}
    {s, [%{type: :hand_ended, results: results}]}
  end

  defp award_uncontested(s) do
    [winner] = State.in_hand(s)
    total = s.players |> Map.values() |> Enum.map(& &1.committed_total) |> Enum.sum()
    s = update_player(s, winner.seat, fn p -> %{p | stack: p.stack + total} end)
    results = %{winners: %{winner.seat => total}, pots: []}
    s = %{s | phase: :hand_over, to_act: nil, results: results}

    {s,
     [
       %{type: :pot_awarded, seat: winner.seat, amount: total, uncontested: true},
       %{type: :hand_ended, results: results}
     ]}
  end

  # ── setup helpers ─────────────────────────────────────────────────

  defp reset_players(s) do
    players =
      Map.new(s.players, fn {seat, p} ->
        status = if p.stack > 0, do: :active, else: :sitting_out

        {seat,
         %{p | status: status, committed_total: 0, committed_round: 0, has_acted: false, hole: []}}
      end)

    %{s | players: players}
  end

  defp deal_hole(s) do
    order = ordered_active(s, s.button)

    {deck, players} =
      Enum.reduce(order, {s.deck, s.players}, fn seat, {deck, players} ->
        {two, rest} = Enum.split(deck, 2)
        {rest, Map.update!(players, seat, &%{&1 | hole: two})}
      end)

    {%{s | deck: deck, players: players}, [%{type: :hole_cards_dealt, seats: order}]}
  end

  defp post_blinds(s) do
    ordered = ordered_active(s, s.button)
    n = length(ordered)

    {sb_seat, bb_seat} =
      if n == 2, do: {s.button, hd(ordered)}, else: {Enum.at(ordered, 0), Enum.at(ordered, 1)}

    sb = min(s.config.small_blind, player(s, sb_seat).stack)
    bb = min(s.config.big_blind, player(s, bb_seat).stack)

    s = s |> commit(sb_seat, sb) |> commit(bb_seat, bb)
    # blinds don't count as voluntary action this round
    s = s |> mark_unacted(sb_seat) |> mark_unacted(bb_seat)
    current_bet = s.players |> Map.values() |> Enum.map(& &1.committed_round) |> Enum.max()
    s = %{s | current_bet: current_bet, min_raise: s.config.big_blind}

    {s,
     [
       %{type: :blind_posted, seat: sb_seat, amount: sb, blind: :small},
       %{type: :blind_posted, seat: bb_seat, amount: bb, blind: :big}
     ]}
  end

  defp first_to_act_preflop(s) do
    ordered = ordered_active(s, s.button)
    n = length(ordered)
    if n == 2, do: s.button, else: Enum.at(ordered, rem(2, n))
  end

  defp ordered_active(s, from) do
    seats = s |> State.actable() |> Enum.map(& &1.seat) |> Enum.sort()
    {le, gt} = Enum.split_while(seats, &(&1 <= from))
    gt ++ le
  end

  defp seated_seats(s),
    do:
      s.players
      |> Map.values()
      |> Enum.filter(&(&1.stack > 0))
      |> Enum.map(& &1.seat)
      |> Enum.sort()

  defp next_button(%{button: nil} = s), do: s |> seated_seats() |> List.first()

  defp next_button(s),
    do: State.next_seat(s, s.button, &(&1.stack > 0)) || List.first(seated_seats(s))

  defp ensure_active(s, seat) do
    if player(s, seat).status == :active,
      do: seat,
      else: State.next_seat(s, seat, &(&1.status == :active))
  end

  defp hand_started_event(s) do
    %{
      type: :hand_started,
      hand_no: s.hand_no,
      button: s.button,
      seed_commitment: Shuffle.commitment(s.seed)
    }
  end

  defp player(s, seat), do: Map.fetch!(s.players, seat)
  defp update_player(s, seat, fun), do: %{s | players: Map.update!(s.players, seat, fun)}
  defp mark_unacted(s, seat), do: update_player(s, seat, &%{&1 | has_acted: false})
end
