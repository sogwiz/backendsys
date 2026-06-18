defmodule PokerCore.Table.DurableAckTest do
  @moduledoc """
  The U4 contract: a confirmed real-money action is durable off-node **before**
  the acting player is acked (R2, KTD-2). These tests drive the table with a
  controllable producer that withholds the broker ack so we can observe the
  window between "produced" and "acked".

  `async: false` — they mutate the global `:poker_core, :producer` config, so
  they must not run concurrently with other tests that resolve the producer.
  """
  use ExUnit.Case, async: false

  alias PokerCore.Table
  alias PokerCore.Table.State

  # A producer that forwards every produce call to the registered test process
  # and never acks on its own — the test sends the ack when it chooses.
  defmodule ControllableProducer do
    @behaviour PokerCore.Producer

    def register(pid), do: Application.put_env(:poker_core, :ctrl_test_pid, pid)

    @impl true
    def produce(table_id, events, opts) do
      ref = Keyword.fetch!(opts, :ref)
      reply_to = Keyword.fetch!(opts, :reply_to)

      send(
        Application.fetch_env!(:poker_core, :ctrl_test_pid),
        {:produced, table_id, events, ref, reply_to}
      )

      :ok
    end
  end

  setup do
    # Setup actions (join/start_hand) ack immediately; the scrutinized action
    # switches to the controllable producer inside each test.
    Application.put_env(:poker_core, :producer, PokerCore.Producer.InMemory)

    on_exit(fn ->
      Application.delete_env(:poker_core, :producer)
      Application.delete_env(:poker_core, :ctrl_test_pid)
    end)

    :ok
  end

  # Seat three players and deal a hand, leaving someone on the clock.
  defp dealt(table_id) do
    {:ok, pid} = Table.start_link(table_id, %{small_blind: 1, big_blind: 2, turn_ms: 60_000})
    :ok = Table.join(pid, "a", 0, 200)
    :ok = Table.join(pid, "b", 1, 200)
    :ok = Table.join(pid, "c", 2, 200)
    :ok = Table.start_hand(pid)
    pid
  end

  defp withhold_acks do
    Application.put_env(:poker_core, :producer, ControllableProducer)
    ControllableProducer.register(self())
  end

  test "acting player is not acked until the broker ack returns (R2)" do
    pid = dealt(:dur_ack)
    actor = Table.state(pid).to_act
    withhold_acks()

    task = Task.async(fn -> Table.action(pid, %{seat: actor, type: :call, action_id: "a1"}) end)

    # The table produced to the (mock) broker durably...
    assert_receive {:produced, :dur_ack, events, ref, reply_to}
    assert [_ | _] = events

    # ...but the player is NOT acked yet and the authoritative state has NOT advanced.
    refute Task.yield(task, 80)
    assert Table.state(pid).to_act == actor

    # The broker acks -> only now is the player acked and the state committed.
    send(reply_to, {:produce_ack, ref, {:ok, 1}})
    assert {:ok, ^events} = Task.await(task)
    refute Table.state(pid).to_act == actor
  end

  test "process stays responsive while a produce is in flight (mailbox not blocked)" do
    pid = dealt(:dur_resp)
    actor = Table.state(pid).to_act
    withhold_acks()

    task = Task.async(fn -> Table.action(pid, %{seat: actor, type: :call, action_id: "a1"}) end)
    assert_receive {:produced, :dur_resp, _events, ref, reply_to}

    # get_state is serviced even though the action's ack is still pending.
    assert %State{} = Table.state(pid)

    send(reply_to, {:produce_ack, ref, {:ok, 1}})
    assert {:ok, _} = Task.await(task)
  end

  test "a second action while one is committing is rejected (not double-produced)" do
    pid = dealt(:dur_busy)
    actor = Table.state(pid).to_act
    withhold_acks()

    task = Task.async(fn -> Table.action(pid, %{seat: actor, type: :call, action_id: "a1"}) end)
    assert_receive {:produced, :dur_busy, _events, ref, reply_to}

    assert {:error, :awaiting_durability} =
             Table.action(pid, %{seat: actor, type: :check, action_id: "a2"})

    # exactly one produce happened
    refute_receive {:produced, :dur_busy, _, _, _}

    send(reply_to, {:produce_ack, ref, {:ok, 1}})
    assert {:ok, _} = Task.await(task)
  end

  test "broker produce failure leaves state unmutated and replies error (no acked-then-lost)" do
    pid = dealt(:dur_fail)
    before = Table.state(pid)
    actor = before.to_act
    withhold_acks()

    task = Task.async(fn -> Table.action(pid, %{seat: actor, type: :call, action_id: "a1"}) end)
    assert_receive {:produced, :dur_fail, _events, ref, reply_to}

    send(reply_to, {:produce_ack, ref, {:error, :broker_down}})
    assert {:error, :broker_down} = Task.await(task)

    after_fail = Table.state(pid)
    assert after_fail.to_act == before.to_act
    assert after_fail.version == before.version

    # The table recovers: with the broker healthy again, the action succeeds.
    Application.put_env(:poker_core, :producer, PokerCore.Producer.InMemory)
    assert {:ok, _} = Table.action(pid, %{seat: actor, type: :call, action_id: "a2"})
    refute Table.state(pid).to_act == actor
  end
end
