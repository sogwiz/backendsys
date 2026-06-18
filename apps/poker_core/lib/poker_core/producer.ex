defmodule PokerCore.Producer do
  @moduledoc """
  The durable-log producer **port** (U4, KTD-1/KTD-2).

  The table actor depends on this behaviour — never on a concrete broker — so
  `poker_core` carries no dependency on `poker_stream` (the dependency points
  the other way: the stream app provides the adapter). The production adapter is
  `PokerStream.Producer` (Kafka/MSK); the dependency-free default is
  `PokerCore.Producer.InMemory`, which powers tests and the IEx demo.

  ## Async ack contract

  `produce/3` is **non-blocking**: it enqueues the durable write and returns
  `:ok` immediately, so the table's `:gen_statem` mailbox is never stalled on the
  broker round-trip (KTD-2). When the broker acks (or fails), the adapter sends
  exactly one message to `opts[:reply_to]`:

      {:produce_ack, ref, {:ok, offset}}      # durable — table commits + acks player
      {:produce_ack, ref, {:error, reason}}   # failed   — table replies error, state unmutated

  where `ref` is the `opts[:ref]` the caller passed. This is what realizes
  *durable-before-ack*: the table holds the acting player's reply and the
  candidate state until the `{:ok, _}` message arrives.

  The partition key is always `table_id`, which is what guarantees per-table
  ordering on the durable log.
  """

  alias PokerCore.Events.Event

  @type offset :: non_neg_integer()
  @type ack :: {:ok, offset()} | {:error, term()}

  @doc """
  Enqueue a batch of stamped events for `table_id` (the partition key) and
  arrange for a `{:produce_ack, ref, ack}` message to `reply_to`. Returns `:ok`
  synchronously; the ack arrives asynchronously.

  Required opts: `:ref` (term echoed back in the ack), `:reply_to` (pid).
  """
  @callback produce(table_id :: any(), events :: [Event.t()], opts :: keyword()) :: :ok

  @doc "The configured producer module (defaults to the in-memory adapter)."
  @spec resolve() :: module()
  def resolve, do: Application.get_env(:poker_core, :producer, PokerCore.Producer.InMemory)

  @doc "Delegate to the configured producer module."
  @spec produce(any(), [Event.t()], keyword()) :: :ok
  def produce(table_id, events, opts), do: resolve().produce(table_id, events, opts)
end
