defmodule PokerCore.Cards.Deck do
  @moduledoc """
  Standard 52-card deck.

  A card is the tuple `{rank, suit}` where `rank` is an integer `2..14`
  (11=J, 12=Q, 13=K, 14=A) and `suit` is one of `#{inspect([:clubs, :diamonds, :hearts, :spades])}`.

  Cards are plain tuples (not structs) so they compare with Erlang term
  ordering and serialize trivially into the event log.
  """

  @ranks Enum.to_list(2..14)
  @suits [:clubs, :diamonds, :hearts, :spades]

  @type rank :: 2..14
  @type suit :: :clubs | :diamonds | :hearts | :spades
  @type card :: {rank(), suit()}

  @spec ranks() :: [rank()]
  def ranks, do: @ranks

  @spec suits() :: [suit()]
  def suits, do: @suits

  @doc "The standard ordered 52-card deck."
  @spec standard() :: [card()]
  def standard do
    for suit <- @suits, rank <- @ranks, do: {rank, suit}
  end

  @spec rank(card()) :: rank()
  def rank({r, _s}), do: r

  @spec suit(card()) :: suit()
  def suit({_r, s}), do: s
end
