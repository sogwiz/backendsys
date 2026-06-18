defmodule PokerStream.TableIntegrationTest do
  @moduledoc """
  End-to-end durable path with real objects: the `PokerCore.Table` actor driving
  through the production-shaped `PokerStream.Producer` (no mocks). Verifies the
  U4 guarantee — every acked action is present on the topic, in per-table order.

  `async: false` — sets the global `:poker_core, :producer` so the table resolves
  the real adapter.
  """
  use ExUnit.Case, async: false

  alias PokerCore.Table
  alias PokerStream.Producer

  setup do
    prev = Application.get_env(:poker_core, :producer)
    Application.put_env(:poker_core, :producer, PokerStream.Producer)

    on_exit(fn ->
      if prev,
        do: Application.put_env(:poker_core, :producer, prev),
        else: Application.delete_env(:poker_core, :producer)
    end)

    :ok
  end

  test "every acked table action is durable on the topic, in monotonic order" do
    {:ok, pid} = Table.start_link(:int_full, %{small_blind: 1, big_blind: 2, turn_ms: 60_000})
    :ok = Table.join(pid, "a", 0, 200)
    :ok = Table.join(pid, "b", 1, 200)
    :ok = Table.join(pid, "c", 2, 200)

    # start_hand and the action both block until their writes are durable (the
    # table acks only after the broker ack), so the log is settled when they return.
    :ok = Table.start_hand(pid)
    actor = Table.state(pid).to_act
    assert {:ok, _events} = Table.action(pid, %{seat: actor, type: :call, action_id: "x"})

    log = Producer.consume(:int_full)

    # The acked work is on the topic.
    assert Enum.any?(log, &(&1.type == :hand_started))
    assert Enum.any?(log, &(&1.type == :player_called))

    # The shuffle seed is committed before any deal (KTD-6, audit/provably-fair).
    assert hd(log).type == :hand_started
    assert %PokerCore.Events.HandStarted{seed_commitment: c} = hd(log).data
    assert is_binary(c)

    # Versions are strictly increasing and unique per table (ordering preserved).
    versions = Enum.map(log, & &1.version)
    assert versions == Enum.sort(versions)
    assert versions == Enum.uniq(versions)
    assert hd(versions) == 1
  end
end
