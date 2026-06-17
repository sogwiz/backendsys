defmodule PokerCore.Hand.EngineTest do
  use ExUnit.Case, async: true

  alias PokerCore.Hand.Engine
  alias PokerCore.Table.{Player, State}

  defp table(stacks, config \\ %{}) do
    players =
      stacks
      |> Enum.with_index()
      |> Map.new(fn {stack, seat} ->
        {seat, %Player{id: seat, seat: seat, stack: stack, status: :sitting_out}}
      end)

    %State{State.new(:t, config) | players: players}
  end

  defp total_chips(s), do: s.players |> Map.values() |> Enum.map(& &1.stack) |> Enum.sum()
  defp seat(s, i), do: Map.fetch!(s.players, i)
  defp act!(s, action), do: (fn {:ok, s2, _ev} -> s2 end).(Engine.apply_action(s, action))

  describe "start_hand/2" do
    test "sets up blinds, button, hole cards, and the turn" do
      {:ok, s, events} = Engine.start_hand(table([200, 200, 200]), seed: <<1, 2, 3>>)

      assert s.phase == :preflop
      assert s.current_bet == 2
      assert Enum.all?(Map.values(s.players), &(length(&1.hole) == 2))
      # 52 - 6 dealt = 46 left
      assert length(s.deck) == 46
      assert Enum.any?(events, &(&1.type == :hand_started))
      assert Enum.count(events, &(&1.type == :blind_posted)) == 2
    end

    test "refuses to start without enough players" do
      assert {:error, :not_enough_players} = Engine.start_hand(table([200]))
    end

    test "blinds move the right chip totals; table conserves chips" do
      {:ok, s, _ev} = Engine.start_hand(table([200, 200, 200]), seed: <<9>>)
      committed = s.players |> Map.values() |> Enum.map(& &1.committed_total) |> Enum.sum()
      assert committed == 3
      assert total_chips(s) + committed == 600
    end
  end

  describe "betting flow" do
    test "fold-around preflop awards blinds uncontested; chips conserved" do
      {:ok, s, _ev} = Engine.start_hand(table([200, 200, 200]), seed: <<5>>)

      s = act!(s, %{seat: s.to_act, type: :fold})
      s = act!(s, %{seat: s.to_act, type: :fold})

      assert s.phase == :hand_over
      assert total_chips(s) == 600
      # winner collected the 3 chips of blinds
      assert Enum.max(Enum.map(Map.values(s.players), & &1.stack)) == 201
    end

    test "limped pot advances to the flop with a fresh betting round" do
      {:ok, s, _ev} = Engine.start_hand(table([200, 200, 200]), seed: <<5>>)

      s = act!(s, %{seat: s.to_act, type: :call})
      s = act!(s, %{seat: s.to_act, type: :call})
      s = act!(s, %{seat: s.to_act, type: :check})

      assert s.phase == :flop
      assert length(s.board) == 3
      assert s.current_bet == 0
      assert Enum.all?(Map.values(s.players), &(&1.committed_round == 0))
    end

    test "a raise reopens the action for players who already called" do
      {:ok, s, _ev} = Engine.start_hand(table([200, 200, 200]), seed: <<5>>)

      first = s.to_act
      s = act!(s, %{seat: first, type: :call})
      caller_seat = first

      s = act!(s, %{seat: s.to_act, type: :raise, amount: 10})

      # the original caller must act again
      assert seat(s, caller_seat).has_acted == false
      assert s.current_bet == 10
    end
  end

  describe "idempotency (KTD-7)" do
    test "replaying an action with the same action_id is a no-op" do
      {:ok, s, _ev} = Engine.start_hand(table([200, 200, 200]), seed: <<5>>)
      action = %{seat: s.to_act, type: :call, action_id: "abc"}

      {:ok, s1, _} = Engine.apply_action(s, action)
      {:ok, s2, ev2} = Engine.apply_action(s1, action)

      assert ev2 == []
      assert s2.to_act == s1.to_act
      assert s2 == s1
    end
  end

  describe "all-in run-out" do
    test "both all-in deals out the board and reaches showdown; chips conserved" do
      {:ok, s, _ev} =
        Engine.start_hand(table([100, 30], %{small_blind: 1, big_blind: 2}), seed: <<3>>)

      # heads-up: button (seat 0) is SB and acts first preflop
      s = act!(s, %{seat: s.to_act, type: :raise, amount: 100})
      s = act!(s, %{seat: s.to_act, type: :call})

      assert s.phase == :hand_over
      assert length(s.board) == 5
      assert total_chips(s) == 130
    end
  end

  describe "showdown (constructed states)" do
    test "best hand wins the whole pot" do
      players = %{
        0 => %Player{
          id: 0,
          seat: 0,
          stack: 0,
          status: :active,
          committed_total: 100,
          hole: [{14, :hearts}, {14, :diamonds}]
        },
        1 => %Player{
          id: 1,
          seat: 1,
          stack: 0,
          status: :active,
          committed_total: 100,
          hole: [{13, :clubs}, {2, :spades}]
        }
      }

      s = %State{
        State.new(:t)
        | players: players,
          board: [{7, :hearts}, {9, :diamonds}, {3, :clubs}, {4, :spades}, {5, :hearts}],
          phase: :river,
          current_bet: 0,
          min_raise: 2,
          button: 0,
          to_act: 0
      }

      s = act!(s, %{seat: 0, type: :check})
      s = act!(s, %{seat: 1, type: :check})

      assert s.phase == :hand_over
      assert seat(s, 0).stack == 200
      assert seat(s, 1).stack == 0
    end

    test "side pot: short all-in wins main, deeper stacks contest the side" do
      players = %{
        # a: short all-in 30, strongest hand (aces)
        0 => %Player{
          id: 0,
          seat: 0,
          stack: 0,
          status: :allin,
          committed_total: 30,
          hole: [{14, :hearts}, {14, :diamonds}]
        },
        # b: kings — beats c for the side pot
        1 => %Player{
          id: 1,
          seat: 1,
          stack: 0,
          status: :active,
          committed_total: 100,
          hole: [{13, :clubs}, {13, :spades}]
        },
        # c: queens
        2 => %Player{
          id: 2,
          seat: 2,
          stack: 0,
          status: :active,
          committed_total: 100,
          hole: [{12, :clubs}, {12, :spades}]
        }
      }

      s = %State{
        State.new(:t)
        | players: players,
          board: [{2, :hearts}, {5, :diamonds}, {7, :clubs}, {9, :spades}, {11, :hearts}],
          phase: :river,
          current_bet: 0,
          min_raise: 2,
          button: 2,
          to_act: 1
      }

      s = act!(s, %{seat: 1, type: :check})
      s = act!(s, %{seat: 2, type: :check})

      assert s.phase == :hand_over
      # main pot 90 (30*3) -> a; side pot 140 (70*2) -> b
      assert seat(s, 0).stack == 90
      assert seat(s, 1).stack == 140
      assert seat(s, 2).stack == 0
    end
  end
end
