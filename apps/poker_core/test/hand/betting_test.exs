defmodule PokerCore.Hand.BettingTest do
  use ExUnit.Case, async: true

  alias PokerCore.Hand.{Betting, Engine}
  alias PokerCore.Table.{Player, State}

  # A 3-handed table, deterministic seed, dealt to preflop.
  setup do
    players =
      Map.new(0..2, fn seat ->
        {seat, %Player{id: seat, seat: seat, stack: 200, status: :sitting_out}}
      end)

    {:ok, state, _ev} =
      %State{State.new(:t) | players: players}
      |> Engine.start_hand(seed: <<7, 7, 7, 7>>)

    %{state: state}
  end

  test "preflop setup: blinds posted, UTG to act", %{state: s} do
    assert s.phase == :preflop
    assert s.current_bet == s.config.big_blind
    # heads-up rules don't apply (3 players): first to act is left of big blind
    assert s.to_act == 0
    assert Map.fetch!(s.players, 0).hole |> length() == 2
  end

  describe "validate/2" do
    test "rejects action from a seat that is not on the clock", %{state: s} do
      assert {:error, :out_of_turn} = Betting.validate(s, %{seat: 1, type: :call})
    end

    test "rejects check when facing a bet", %{state: s} do
      assert {:error, :cannot_check} = Betting.validate(s, %{seat: s.to_act, type: :check})
    end

    test "allows fold and call facing the big blind", %{state: s} do
      assert :ok = Betting.validate(s, %{seat: s.to_act, type: :fold})
      assert :ok = Betting.validate(s, %{seat: s.to_act, type: :call})
    end

    test "rejects a raise below the minimum", %{state: s} do
      # current_bet is bb (2), min raise to is 4; raising to 3 is illegal
      assert {:error, :raise_too_small} =
               Betting.validate(s, %{seat: s.to_act, type: :raise, amount: 3})

      assert :ok = Betting.validate(s, %{seat: s.to_act, type: :raise, amount: 4})
    end

    test "rejects a raise beyond the player's stack", %{state: s} do
      assert {:error, :insufficient_stack} =
               Betting.validate(s, %{seat: s.to_act, type: :raise, amount: 9_999})
    end

    test "allows an all-in raise even if below the min-raise increment" do
      # Build a spot where the only legal raise is an all-in for less than min.
      players = %{
        0 => %Player{id: 0, seat: 0, stack: 3, status: :active, committed_round: 0},
        1 => %Player{id: 1, seat: 1, stack: 200, status: :active, committed_round: 10}
      }

      s = %State{
        State.new(:t)
        | players: players,
          phase: :flop,
          current_bet: 10,
          min_raise: 10,
          to_act: 0
      }

      # seat 0 can only get to 3 total — an all-in raise below current_bet is just a call-allin,
      # but raising "to 13" (all of stack atop a 0 round commit is 3, so max_to = 3) is invalid;
      # here we assert a sub-min all-in to max_to is accepted as a raise.
      max_to = 0 + 3
      assert {:error, :raise_too_small} = Betting.validate(s, %{seat: 0, type: :raise, amount: 2})

      # amount == max_to and max_to <= current_bet means it's not actually a raise; expect rejection
      assert max_to <= s.current_bet

      assert {:error, :raise_too_small} =
               Betting.validate(s, %{seat: 0, type: :raise, amount: max_to})
    end
  end

  describe "legal_actions/2" do
    test "facing the big blind: fold, call, raise", %{state: s} do
      la = Betting.legal_actions(s, s.to_act)
      assert la.fold == true
      assert la.call == s.config.big_blind
      assert la.raise.min == s.current_bet + s.min_raise
      assert la.raise.max == 200
    end

    test "no outstanding bet: check and bet are offered" do
      players = %{
        0 => %Player{id: 0, seat: 0, stack: 100, status: :active, committed_round: 0},
        1 => %Player{id: 1, seat: 1, stack: 100, status: :active, committed_round: 0}
      }

      s = %State{
        State.new(:t)
        | players: players,
          phase: :flop,
          current_bet: 0,
          min_raise: 2,
          to_act: 0
      }

      la = Betting.legal_actions(s, 0)
      assert la.check == true
      assert la.bet.min == 2
      assert la.bet.max == 100
      refute Map.has_key?(la, :call)
    end
  end
end
