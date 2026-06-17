defmodule PokerCore.Cards.Evaluator do
  @moduledoc """
  Texas Hold'em hand evaluator.

  `evaluate/1` takes 5 to 7 cards and returns the best 5-card hand as a
  `{category, tiebreakers}` tuple where `category` is an integer 0..8
  (8 = straight flush ... 0 = high card). The tuple is directly comparable
  with Erlang term ordering: a higher tuple is a stronger hand, and equal
  tuples are ties. This lets callers pick winners with plain `>=` / `Enum.max`.

  For 7 cards it scores all 21 five-card combinations and keeps the best.
  """

  alias PokerCore.Cards.Deck

  @categories %{
    8 => :straight_flush,
    7 => :four_of_a_kind,
    6 => :full_house,
    5 => :flush,
    4 => :straight,
    3 => :three_of_a_kind,
    2 => :two_pair,
    1 => :one_pair,
    0 => :high_card
  }

  @type hand_value :: {0..8, [Deck.rank()]}

  @doc "Best 5-card hand value from 5..7 cards."
  @spec evaluate([Deck.card()]) :: hand_value()
  def evaluate(cards) when is_list(cards) and length(cards) in 5..7 do
    cards
    |> combinations(5)
    |> Enum.map(&score5/1)
    |> Enum.max()
  end

  @doc "Human-readable category name for a hand value."
  @spec category_name(hand_value()) :: atom()
  def category_name({cat, _tiebreak}), do: Map.fetch!(@categories, cat)

  # Score exactly 5 cards.
  defp score5(cards) do
    ranks = cards |> Enum.map(&Deck.rank/1) |> Enum.sort(:desc)
    suits = Enum.map(cards, &Deck.suit/1)
    flush? = match?([_single], Enum.uniq(suits))
    {straight?, straight_high} = straight(ranks)

    groups =
      ranks
      |> Enum.frequencies()
      |> Enum.sort_by(fn {rank, count} -> {count, rank} end, :desc)

    counts = Enum.map(groups, fn {_r, c} -> c end)
    group_ranks = Enum.map(groups, fn {r, _c} -> r end)

    cond do
      straight? and flush? -> {8, [straight_high]}
      counts == [4, 1] -> {7, group_ranks}
      counts == [3, 2] -> {6, group_ranks}
      flush? -> {5, ranks}
      straight? -> {4, [straight_high]}
      counts == [3, 1, 1] -> {3, group_ranks}
      counts == [2, 2, 1] -> {2, group_ranks}
      counts == [2, 1, 1, 1] -> {1, group_ranks}
      true -> {0, ranks}
    end
  end

  # `ranks` sorted descending, length 5.
  defp straight(ranks) do
    uniq = Enum.uniq(ranks)

    cond do
      length(uniq) == 5 and hd(uniq) - List.last(uniq) == 4 -> {true, hd(uniq)}
      # wheel: A-2-3-4-5, where Ace plays low and the straight is 5-high
      uniq == [14, 5, 4, 3, 2] -> {true, 5}
      true -> {false, nil}
    end
  end

  defp combinations(_list, 0), do: [[]]
  defp combinations([], _k), do: []

  defp combinations([h | t], k) do
    for(rest <- combinations(t, k - 1), do: [h | rest]) ++ combinations(t, k)
  end
end
