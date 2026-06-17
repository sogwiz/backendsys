defmodule PokerCore.TableTest do
  use ExUnit.Case, async: true

  alias PokerCore.Table

  defp seat_three(turn_ms \\ 15_000) do
    {:ok, pid} = Table.start_link(:t1, %{small_blind: 1, big_blind: 2, turn_ms: turn_ms})
    :ok = Table.join(pid, "a", 0, 200)
    :ok = Table.join(pid, "b", 1, 200)
    :ok = Table.join(pid, "c", 2, 200)
    pid
  end

  test "join then start_hand deals a hand" do
    pid = seat_three()
    assert :ok = Table.start_hand(pid)
    s = Table.state(pid)
    assert s.phase == :preflop
    assert s.current_bet == 2
  end

  test "start_hand fails without enough players" do
    {:ok, pid} = Table.start_link(:lonely)
    :ok = Table.join(pid, "a", 0, 200)
    assert {:error, :not_enough_players} = Table.start_hand(pid)
  end

  test "routes a player action and advances the turn" do
    pid = seat_three()
    :ok = Table.start_hand(pid)
    s = Table.state(pid)
    actor = s.to_act

    assert {:ok, _events} = Table.action(pid, %{seat: actor, type: :call, action_id: "x"})
    refute Table.state(pid).to_act == actor
  end

  test "rejects an out-of-turn action" do
    pid = seat_three()
    :ok = Table.start_hand(pid)
    s = Table.state(pid)
    not_turn = Enum.find(0..2, &(&1 != s.to_act))

    assert {:error, :out_of_turn} = Table.action(pid, %{seat: not_turn, type: :call})
  end

  test "turn timeout auto-acts (folds when facing a bet)" do
    # very short turn clock so the deadline fires during the test
    pid = seat_three(40)
    :ok = Table.start_hand(pid)
    s0 = Table.state(pid)
    on_clock = s0.to_act

    # wait past the turn deadline without acting
    Process.sleep(120)

    s1 = Table.state(pid)
    # the player who was on the clock should have been auto-folded (they faced the blind)
    assert Map.fetch!(s1.players, on_clock).status == :folded
  end
end
