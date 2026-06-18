defmodule PokerCore.Producer.InMemory do
  @moduledoc """
  Dependency-free, immediate-ack producer — the default when no broker is
  configured (`PokerCore.Producer.resolve/0`). It powers `poker_core`'s tests
  and the IEx demo so the durable-before-ack path runs end-to-end with no Kafka.

  It does not retain a log (the production-shaped `PokerStream.Producer` is the
  adapter that keeps a replayable log). It simply delivers the ack as a separate
  message, which still exercises the table's deferred-reply machinery: the ack is
  processed on the next mailbox turn, not inline with the produce call. The
  reported offset stands in for the broker offset using the batch's last stream
  version.
  """

  @behaviour PokerCore.Producer

  @impl true
  def produce(_table_id, events, opts) do
    ref = Keyword.fetch!(opts, :ref)
    reply_to = Keyword.fetch!(opts, :reply_to)
    send(reply_to, {:produce_ack, ref, {:ok, offset(events)}})
    :ok
  end

  defp offset([]), do: 0
  defp offset(events), do: List.last(events).version
end
