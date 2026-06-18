defmodule PokerCore.Events.EventTest do
  use ExUnit.Case, async: true

  alias PokerCore.Events.{Event, Codec, HandStarted, PlayerBet, StreetDealt, PotAwarded}

  describe "from_engine/3" do
    test "maps canonical engine events to typed payload structs" do
      hs =
        Event.from_engine(
          %{type: :hand_started, hand_no: 1, button: 0, seed_commitment: "c"},
          :t1,
          1
        )

      assert %HandStarted{hand_no: 1, button: 0, seed_commitment: "c"} = hs.data

      bet = Event.from_engine(%{type: :player_bet, seat: 2, amount: 50}, :t1, 2)
      assert %PlayerBet{seat: 2, amount: 50} = bet.data

      street = Event.from_engine(%{type: :street_dealt, phase: :flop, cards: [1, 2, 3]}, :t1, 3)
      assert %StreetDealt{phase: :flop, cards: [1, 2, 3]} = street.data

      pot =
        Event.from_engine(%{type: :pot_awarded, seat: 1, amount: 100, uncontested: true}, :t1, 4)

      assert %PotAwarded{seat: 1, amount: 100, uncontested: true} = pot.data
    end

    test "keeps auxiliary engine events as plain maps (no struct invented)" do
      ev = Event.from_engine(%{type: :player_folded, seat: 3}, :t1, 1)
      assert ev.type == :player_folded
      assert ev.data == %{seat: 3}
    end

    test "stamps table_id, version, and a deterministic id" do
      ev = Event.from_engine(%{type: :player_checked, seat: 0}, :t1, 7)
      assert ev.table_id == :t1
      assert ev.version == 7
      assert ev.id == "t1:7"
    end

    test "event id is deterministic for a (table_id, version) pair (replay-stable)" do
      a = Event.from_engine(%{type: :player_checked, seat: 0}, :t1, 7)
      b = Event.from_engine(%{type: :player_checked, seat: 0}, :t1, 7)
      assert a.id == b.id
    end
  end

  describe "stamp_batch/3" do
    test "assigns consecutive versions and returns the last version" do
      engine_events = [
        %{type: :player_bet, seat: 0, amount: 10},
        %{type: :street_dealt, phase: :flop, cards: []},
        %{type: :player_checked, seat: 1}
      ]

      {events, last} = Event.stamp_batch(engine_events, :t1, 4)

      assert Enum.map(events, & &1.version) == [5, 6, 7]
      assert last == 7
      assert Enum.map(events, & &1.type) == [:player_bet, :street_dealt, :player_checked]
    end

    test "empty batch leaves the version untouched" do
      assert {[], 9} = Event.stamp_batch([], :t1, 9)
    end
  end

  describe "Codec round-trip" do
    test "encode |> decode reproduces the event exactly (typed payload preserved)" do
      ev =
        Event.from_engine(%{type: :pot_awarded, seat: 1, amount: 100, uncontested: false}, :t1, 3)

      assert ev == ev |> Codec.encode() |> Codec.decode()
    end

    test "encode produces a binary suitable for the durable log" do
      ev = Event.from_engine(%{type: :player_bet, seat: 0, amount: 5}, :t1, 1)
      assert is_binary(Codec.encode(ev))
    end
  end
end
