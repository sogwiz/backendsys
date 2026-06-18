defmodule PokerStream.Producer.Log do
  @moduledoc """
  The in-memory durable-log backend behind `PokerStream.Producer` — a stand-in
  for the Kafka/MSK topic while no broker is wired (U4). It keeps an ordered,
  append-only sequence of encoded events **per `table_id`** (the partition), with
  a monotonic 0-based offset, and lets the tail be read back — which is exactly
  what node-loss replay (U6) needs.

  This is the dev/test broker. The production path swaps it for a `:brod`-backed
  append at the seam in `PokerStream.Producer` without changing the table.
  """

  use Agent

  @type table_id :: any()

  def start_link(_opts \\ []) do
    Agent.start_link(fn -> %{} end, name: __MODULE__)
  end

  @doc """
  Append encoded events to `table_id`'s partition; returns the offset of the
  last appended record (the broker ack cursor).
  """
  @spec append(table_id(), [binary()]) :: {:ok, non_neg_integer()}
  def append(table_id, payloads) when is_list(payloads) do
    Agent.get_and_update(__MODULE__, fn logs ->
      partition = Map.get(logs, table_id, [])
      appended = partition ++ payloads
      offset = length(appended) - 1
      {{:ok, offset}, Map.put(logs, table_id, appended)}
    end)
  end

  @doc "The raw encoded tail for `table_id` (oldest first)."
  @spec fetch(table_id()) :: [binary()]
  def fetch(table_id), do: Agent.get(__MODULE__, &Map.get(&1, table_id, []))

  @doc "Clear all partitions (test helper)."
  @spec reset() :: :ok
  def reset, do: Agent.update(__MODULE__, fn _ -> %{} end)
end
