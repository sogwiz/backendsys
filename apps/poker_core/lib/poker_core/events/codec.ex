defmodule PokerCore.Events.Codec do
  @moduledoc """
  (De)serialization at the durable-log boundary (U4).

  The wire format is centralized here so the Kafka boundary has a single seam.
  It currently uses the BEAM's `term_to_binary` — exact, dependency-free, and
  sufficient while every consumer (Aurora ledger U9, Redis projector U10,
  spectator feed U12) is Elixir. The production target is JSON once a
  cross-language consumer appears; only this module changes.

  `decode/1` runs in `:safe` mode (no new atoms created) — the log is internal
  and trusted, but `:safe` is cheap defense against a malformed record.
  """

  alias PokerCore.Events.Event

  @spec encode(Event.t()) :: binary()
  def encode(%Event{} = event), do: :erlang.term_to_binary(event)

  @spec decode(binary()) :: Event.t()
  def decode(bin) when is_binary(bin) do
    %Event{} = :erlang.binary_to_term(bin, [:safe])
  end
end
