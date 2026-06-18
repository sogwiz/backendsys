defmodule PokerStream.Producer do
  @moduledoc """
  Production-shaped durable-log producer (U4, KTD-1) — the adapter behind
  `PokerCore.Producer` selected in dev/prod. It encodes events at the wire seam
  (`PokerCore.Events.Codec`), appends them to the table's partition, retries
  transient broker errors with exponential backoff + jitter, and delivers the
  async ack the table awaits.

  ## Async, non-blocking (KTD-2)

  `produce/3` returns `:ok` immediately and runs the append+retry on a
  supervised task, so the table's `:gen_statem` mailbox never blocks on the
  broker round-trip. The task always delivers exactly one
  `{:produce_ack, ref, ack}` to `reply_to` — even on exhausted retries or an
  unexpected crash — so the table can never hang waiting for an ack.

  ## Broker seam

  The actual append is a `broker` function `(table_id, [binary]) -> {:ok, offset}
  | {:error, reason}`. It defaults to the in-memory `PokerStream.Producer.Log`;
  the production swap is a `:brod` produce-sync to the MSK topic (partition key =
  `table_id`) here, with nothing else changing. `produce_sync/3` is the
  synchronous, fully-injectable core (broker + sleep) the tests drive.
  """

  @behaviour PokerCore.Producer

  alias PokerCore.Events.Codec
  alias PokerStream.Producer.Log

  @transient [:timeout, :closed, :econnrefused, :unavailable, :no_leader, :request_timed_out]

  # ── PokerCore.Producer behaviour ──────────────────────────────────

  @impl true
  def produce(table_id, events, opts) do
    ref = Keyword.fetch!(opts, :ref)
    reply_to = Keyword.fetch!(opts, :reply_to)

    {:ok, _pid} =
      Task.Supervisor.start_child(PokerStream.ProducerTasks, fn ->
        ack =
          try do
            produce_sync(table_id, events)
          rescue
            e -> {:error, {:producer_crash, Exception.message(e)}}
          end

        send(reply_to, {:produce_ack, ref, ack})
      end)

    :ok
  end

  # ── synchronous, injectable core ──────────────────────────────────

  @doc """
  Encode and append `events` to `table_id`, retrying transient broker errors.
  Returns `{:ok, offset}` or `{:error, reason}`.

  Opts (all injectable for tests): `:broker` (default `Log.append/2`),
  `:max_attempts` (default config), `:sleep` (default `Process.sleep/1`).
  """
  @spec produce_sync(any(), [PokerCore.Events.Event.t()], keyword()) ::
          {:ok, non_neg_integer()} | {:error, term()}
  def produce_sync(table_id, events, opts \\ []) do
    payloads = Enum.map(events, &Codec.encode/1)
    broker = Keyword.get(opts, :broker, &Log.append/2)
    max_attempts = Keyword.get(opts, :max_attempts, config(:max_attempts, 5))
    sleep = Keyword.get(opts, :sleep, &Process.sleep/1)
    attempt(table_id, payloads, broker, max_attempts, sleep, 1)
  end

  @doc "Read back the decoded event tail for a table (oldest first) — feeds U6 replay."
  @spec consume(any()) :: [PokerCore.Events.Event.t()]
  def consume(table_id), do: table_id |> Log.fetch() |> Enum.map(&Codec.decode/1)

  defp attempt(table_id, payloads, broker, max_attempts, sleep, n) do
    case broker.(table_id, payloads) do
      {:ok, offset} ->
        {:ok, offset}

      {:error, reason} ->
        if transient?(reason) and n < max_attempts do
          sleep.(backoff_ms(n))
          attempt(table_id, payloads, broker, max_attempts, sleep, n + 1)
        else
          {:error, reason}
        end
    end
  end

  @doc false
  def transient?(reason), do: reason in @transient

  # Exponential backoff with full jitter, in ms.
  defp backoff_ms(n) do
    base = config(:backoff_base_ms, 10)
    ceiling = base * Bitwise.bsl(1, n - 1)
    ceiling + :rand.uniform(base)
  end

  defp config(key, default), do: Application.get_env(:poker_stream, :producer, [])[key] || default
end
