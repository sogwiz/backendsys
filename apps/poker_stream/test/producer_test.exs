defmodule PokerStream.ProducerTest do
  use ExUnit.Case, async: true

  alias PokerStream.Producer
  alias PokerCore.Events.Event

  defp events(table_id, types_to_versions) do
    Enum.map(types_to_versions, fn {type, v} ->
      Event.from_engine(%{type: type, seat: 0, amount: v}, table_id, v)
    end)
  end

  # A broker that fails `fails` times with `reason` then succeeds, counting calls
  # into an Agent so the test can assert how many attempts were made.
  defp flaky(reason, fails) do
    {:ok, counter} = Agent.start_link(fn -> 0 end)

    broker = fn _table_id, _payloads ->
      n = Agent.get_and_update(counter, &{&1 + 1, &1 + 1})
      if n <= fails, do: {:error, reason}, else: {:ok, 99}
    end

    {broker, fn -> Agent.get(counter, & &1) end}
  end

  describe "produce_sync/3 — durable append" do
    test "partitions by table_id with independent monotonic offsets" do
      assert {:ok, 1} =
               Producer.produce_sync(
                 :part_a,
                 events(:part_a, [{:player_bet, 1}, {:player_bet, 2}])
               )

      assert {:ok, 0} = Producer.produce_sync(:part_b, events(:part_b, [{:player_bet, 1}]))
      # a's partition is untouched by b; next append to a continues its offset
      assert {:ok, 2} = Producer.produce_sync(:part_a, events(:part_a, [{:player_bet, 3}]))
    end

    test "codec round-trip: consume reflects the produced events exactly" do
      evs = events(:rt, [{:player_bet, 1}, {:pot_awarded, 2}])
      assert {:ok, _} = Producer.produce_sync(:rt, evs)
      assert Producer.consume(:rt) == evs
    end

    test "offset is the index of the last appended record" do
      assert {:ok, 2} = Producer.produce_sync(:off, events(:off, [{:a, 1}, {:b, 2}, {:c, 3}]))
    end
  end

  describe "produce_sync/3 — retry policy" do
    test "retries a transient error, then succeeds" do
      {broker, calls} = flaky(:timeout, 2)

      assert {:ok, 99} =
               Producer.produce_sync(:retry_ok, events(:retry_ok, [{:player_bet, 1}]),
                 broker: broker,
                 sleep: fn _ -> :ok end
               )

      assert calls.() == 3
    end

    test "gives up after max_attempts on a persistent transient error" do
      {broker, calls} = flaky(:timeout, 99)

      assert {:error, :timeout} =
               Producer.produce_sync(:retry_exhaust, events(:retry_exhaust, [{:player_bet, 1}]),
                 broker: broker,
                 max_attempts: 4,
                 sleep: fn _ -> :ok end
               )

      assert calls.() == 4
    end

    test "does not retry a non-transient error" do
      {broker, calls} = flaky(:malformed, 99)

      assert {:error, :malformed} =
               Producer.produce_sync(:no_retry, events(:no_retry, [{:player_bet, 1}]),
                 broker: broker,
                 sleep: fn _ -> :ok end
               )

      assert calls.() == 1
    end
  end

  describe "produce/3 — async ack (PokerCore.Producer behaviour)" do
    test "delivers {:produce_ack, ref, {:ok, offset}} to reply_to" do
      ref = make_ref()

      :ok =
        Producer.produce(:async, events(:async, [{:player_bet, 1}]), ref: ref, reply_to: self())

      assert_receive {:produce_ack, ^ref, {:ok, 0}}, 1_000
    end

    test "round-trips produce -> consume through the async path" do
      ref = make_ref()
      evs = events(:async_rt, [{:player_bet, 1}, {:street_dealt, 2}])
      :ok = Producer.produce(:async_rt, evs, ref: ref, reply_to: self())
      assert_receive {:produce_ack, ^ref, {:ok, _}}, 1_000
      assert Producer.consume(:async_rt) == evs
    end
  end
end
