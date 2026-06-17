defmodule PokerCore.Cards.EvaluatorTest do
  use ExUnit.Case, async: true

  alias PokerCore.Cards.Evaluator

  # Helpers to keep hands readable: "Th" => {10, :hearts}, etc.
  defp c(str), do: {rank(String.slice(str, 0..-2//1)), suit(String.last(str))}
  defp h(strs), do: Enum.map(strs, &c/1)

  defp rank("A"), do: 14
  defp rank("K"), do: 13
  defp rank("Q"), do: 12
  defp rank("J"), do: 11
  defp rank("T"), do: 10
  defp rank(n), do: String.to_integer(n)

  defp suit("c"), do: :clubs
  defp suit("d"), do: :diamonds
  defp suit("h"), do: :hearts
  defp suit("s"), do: :spades

  describe "category detection" do
    test "straight flush" do
      assert {8, [14]} = Evaluator.evaluate(h(~w(Th Jh Qh Kh Ah)))
    end

    test "four of a kind ranks quad then kicker" do
      assert {7, [9, 2]} = Evaluator.evaluate(h(~w(9h 9d 9c 9s 2h)))
    end

    test "full house ranks trips then pair" do
      assert {6, [9, 2]} = Evaluator.evaluate(h(~w(9h 9d 9c 2s 2h)))
    end

    test "flush ranks high to low" do
      assert {5, [13, 9, 7, 5, 2]} = Evaluator.evaluate(h(~w(2h 5h 7h 9h Kh)))
    end

    test "straight" do
      assert {4, [6]} = Evaluator.evaluate(h(~w(2h 3d 4c 5s 6h)))
    end

    test "wheel straight (A-2-3-4-5) is five-high" do
      assert {4, [5]} = Evaluator.evaluate(h(~w(Ah 2d 3c 4s 5h)))
    end

    test "three of a kind" do
      assert {3, [9, 4, 2]} = Evaluator.evaluate(h(~w(9h 9d 9c 4s 2h)))
    end

    test "two pair: high pair, low pair, kicker" do
      assert {2, [9, 4, 2]} = Evaluator.evaluate(h(~w(9h 9d 4c 4s 2h)))
    end

    test "one pair: pair then three kickers" do
      assert {1, [9, 5, 4, 2]} = Evaluator.evaluate(h(~w(9h 9d 5c 4s 2h)))
    end

    test "high card" do
      assert {0, [9, 7, 5, 4, 2]} = Evaluator.evaluate(h(~w(9h 7d 5c 4s 2h)))
    end

    test "category_name maps the value" do
      assert :full_house == Evaluator.category_name(Evaluator.evaluate(h(~w(9h 9d 9c 2s 2h))))
    end
  end

  describe "ordering and tiebreaks" do
    test "category ordering: straight flush beats four of a kind" do
      sf = Evaluator.evaluate(h(~w(Th Jh Qh Kh Ah)))
      quads = Evaluator.evaluate(h(~w(9h 9d 9c 9s Ah)))
      assert sf > quads
    end

    test "kicker decides equal pairs" do
      aces_king = Evaluator.evaluate(h(~w(Ah Ad Kc 4s 2h)))
      aces_queen = Evaluator.evaluate(h(~w(Ah Ad Qc 4s 2h)))
      assert aces_king > aces_queen
    end

    test "higher straight beats lower straight" do
      six_high = Evaluator.evaluate(h(~w(2h 3d 4c 5s 6h)))
      five_high = Evaluator.evaluate(h(~w(Ah 2d 3c 4s 5h)))
      assert six_high > five_high
    end

    test "identical hands tie" do
      assert Evaluator.evaluate(h(~w(Ah Kd 5c 4s 2h))) ==
               Evaluator.evaluate(h(~w(As Kc 5d 4h 2s)))
    end
  end

  describe "best-of-seven selection" do
    test "picks the flush available among 7 cards" do
      assert {5, [14, 13, 9, 7, 2]} = Evaluator.evaluate(h(~w(Ah Kh 9h 7h 2h 3d 4s)))
    end

    test "picks the best straight when board plays toward it" do
      # 7 cards containing T-J-Q-K-A
      assert {4, [14]} = Evaluator.evaluate(h(~w(Td Jc Qh Ks Ad 2c 3h)))
    end

    test "five-card input is evaluated directly" do
      assert {1, [10, 14, 13, 12]} = Evaluator.evaluate(h(~w(Th Td Ac Ks Qh)))
    end
  end
end
