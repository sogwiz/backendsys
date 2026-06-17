defmodule PokerCore.Pot.SidePot do
  @moduledoc """
  Side-pot calculation and pot distribution — the highest-risk money path.

  When players go all-in for different amounts, the chips form layered pots:
  a player who is all-in for less can only win the portion of each opponent's
  bet up to their own contribution. `calculate/1` peels these layers and
  records, per pot, which (non-folded) players are eligible to win it. Folded
  players' chips remain in the pots as dead money but the folded players are
  not eligible — so chip totals are always conserved.

  `distribute/2` splits a single pot among tied winners, assigning any odd-chip
  remainder deterministically (to the earliest winner in seat order).
  """

  @type entry :: %{player: any(), contributed: non_neg_integer(), folded: boolean()}
  @type pot :: %{amount: pos_integer(), eligible: [any()]}

  @doc """
  Compute ordered pots (main pot first, then side pots) from per-player
  contributions.

  `entries` is a list of `%{player: id, contributed: amount, folded: bool}`.
  Returns a list of `%{amount: amount, eligible: [player_id]}`. The sum of pot
  amounts always equals the sum of all contributions (chip conservation).
  """
  @spec calculate([entry()]) :: [pot()]
  def calculate(entries) do
    contributors = Enum.filter(entries, &(&1.contributed > 0))

    levels =
      contributors
      |> Enum.map(& &1.contributed)
      |> Enum.uniq()
      |> Enum.sort()

    {pots, _prev} =
      Enum.reduce(levels, {[], 0}, fn level, {pots, prev} ->
        at_or_above = Enum.filter(contributors, &(&1.contributed >= level))
        amount = (level - prev) * length(at_or_above)

        eligible =
          at_or_above
          |> Enum.reject(& &1.folded)
          |> Enum.map(& &1.player)

        {[%{amount: amount, eligible: eligible} | pots], level}
      end)

    pots
    |> Enum.reverse()
    |> Enum.reject(&(&1.amount == 0))
    |> merge_adjacent()
  end

  @doc """
  Distribute `amount` chips among `winners` (in seat order).

  Splits evenly; the remainder of `amount / length(winners)` is given one chip
  at a time to the earliest winners, so the result is fully deterministic.
  Returns a map of `player_id => chips`.
  """
  @spec distribute(non_neg_integer(), [any()]) :: %{any() => non_neg_integer()}
  def distribute(amount, winners) when is_integer(amount) and amount >= 0 and winners != [] do
    n = length(winners)
    base = div(amount, n)
    remainder = rem(amount, n)

    winners
    |> Enum.with_index()
    |> Map.new(fn {winner, idx} ->
      {winner, base + if(idx < remainder, do: 1, else: 0)}
    end)
  end

  # Merge consecutive pots that have the same eligible set — they are
  # contested by exactly the same players and need not be tracked separately.
  defp merge_adjacent(pots) do
    pots
    |> Enum.reduce([], fn pot, acc ->
      case acc do
        [prev | rest] ->
          if Enum.sort(prev.eligible) == Enum.sort(pot.eligible) do
            [%{prev | amount: prev.amount + pot.amount} | rest]
          else
            [pot | acc]
          end

        [] ->
          [pot]
      end
    end)
    |> Enum.reverse()
  end
end
