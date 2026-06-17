defmodule PokerCore.Pot.SidePotTest do
  use ExUnit.Case, async: true

  alias PokerCore.Pot.SidePot

  defp entry(player, contributed, folded \\ false),
    do: %{player: player, contributed: contributed, folded: folded}

  defp total_contributed(entries), do: Enum.sum(Enum.map(entries, & &1.contributed))
  defp total_pots(pots), do: Enum.sum(Enum.map(pots, & &1.amount))

  describe "calculate/1 happy path" do
    test "no all-in: a single main pot eligible to all" do
      entries = [entry(:a, 100), entry(:b, 100), entry(:c, 100)]
      assert [%{amount: 300, eligible: elig}] = SidePot.calculate(entries)
      assert Enum.sort(elig) == [:a, :b, :c]
    end

    test "empty / zero contributions produce no pots" do
      assert SidePot.calculate([]) == []
      assert SidePot.calculate([entry(:a, 0), entry(:b, 0)]) == []
    end
  end

  describe "calculate/1 side pots" do
    test "single short all-in creates a main pot and one side pot" do
      entries = [entry(:a, 50), entry(:b, 100), entry(:c, 100)]

      assert [main, side] = SidePot.calculate(entries)
      assert main.amount == 150
      assert Enum.sort(main.eligible) == [:a, :b, :c]
      assert side.amount == 100
      assert Enum.sort(side.eligible) == [:b, :c]
    end

    test "multiple staggered all-ins create correctly layered pots" do
      entries = [entry(:a, 50), entry(:b, 100), entry(:c, 200)]

      assert [main, side1, side2] = SidePot.calculate(entries)
      assert main.amount == 150
      assert Enum.sort(main.eligible) == [:a, :b, :c]
      assert side1.amount == 100
      assert Enum.sort(side1.eligible) == [:b, :c]
      assert side2.amount == 100
      assert side2.eligible == [:c]
    end
  end

  describe "folded players" do
    test "folded contributor's chips stay in the pot but they cannot win it" do
      entries = [entry(:a, 100, true), entry(:b, 100), entry(:c, 100)]

      assert [%{amount: 300, eligible: elig}] = SidePot.calculate(entries)
      assert Enum.sort(elig) == [:b, :c]
    end

    test "adjacent layers with identical eligibility merge into one pot" do
      # c is all-in for 50 and folded; a and b each put in 100.
      entries = [entry(:a, 100), entry(:b, 100), entry(:c, 50, true)]

      assert [%{amount: 250, eligible: elig}] = SidePot.calculate(entries)
      assert Enum.sort(elig) == [:a, :b]
    end
  end

  describe "chip conservation invariant" do
    test "sum of pots equals sum of contributions across many shapes" do
      shapes = [
        [entry(:a, 100), entry(:b, 100), entry(:c, 100)],
        [entry(:a, 50), entry(:b, 100), entry(:c, 200)],
        [entry(:a, 100, true), entry(:b, 100), entry(:c, 100)],
        [entry(:a, 25), entry(:b, 75), entry(:c, 75, true), entry(:d, 200)],
        [entry(:a, 10), entry(:b, 10), entry(:c, 10), entry(:d, 10), entry(:e, 10)]
      ]

      for shape <- shapes do
        assert total_pots(SidePot.calculate(shape)) == total_contributed(shape),
               "conservation failed for #{inspect(shape)}"
      end
    end
  end

  describe "distribute/2 (odd-chip remainder)" do
    test "even split" do
      assert SidePot.distribute(300, [:a, :b, :c]) == %{a: 100, b: 100, c: 100}
    end

    test "remainder goes to earliest winners deterministically" do
      assert SidePot.distribute(301, [:a, :b, :c]) == %{a: 101, b: 100, c: 100}
      assert SidePot.distribute(302, [:a, :b, :c]) == %{a: 101, b: 101, c: 100}
    end

    test "single winner takes the whole pot" do
      assert SidePot.distribute(175, [:a]) == %{a: 175}
    end

    test "distributing a pot conserves chips" do
      dist = SidePot.distribute(307, [:a, :b, :c, :d])
      assert dist |> Map.values() |> Enum.sum() == 307
    end
  end
end
