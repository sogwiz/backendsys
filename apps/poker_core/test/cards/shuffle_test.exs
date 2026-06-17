defmodule PokerCore.Cards.ShuffleTest do
  use ExUnit.Case, async: true

  alias PokerCore.Cards.{Deck, Shuffle}

  describe "determinism (replay safety)" do
    test "same seed always derives the same deck" do
      seed = Shuffle.new_seed()
      assert Shuffle.derive_deck(seed) == Shuffle.derive_deck(seed)
    end

    test "different seeds derive different orderings" do
      a = Shuffle.derive_deck(<<1, 2, 3>>)
      b = Shuffle.derive_deck(<<3, 2, 1>>)
      refute a == b
    end

    test "shuffle/2 is a pure function of (cards, seed)" do
      seed = <<42, 7, 99>>
      cards = Deck.standard()
      assert Shuffle.shuffle(cards, seed) == Shuffle.shuffle(cards, seed)
    end
  end

  describe "validity" do
    test "derived deck is a permutation of the 52-card standard deck" do
      deck = Shuffle.derive_deck(Shuffle.new_seed())
      assert length(deck) == 52
      assert Enum.sort(deck) == Enum.sort(Deck.standard())
      assert length(Enum.uniq(deck)) == 52
    end

    test "lists shorter than 2 are returned unchanged" do
      assert Shuffle.shuffle([], <<1>>) == []
      assert Shuffle.shuffle([:only], <<1>>) == [:only]
    end
  end

  describe "provable fairness" do
    test "commitment is the SHA-256 of the seed and is stable" do
      seed = <<0, 1, 2, 3>>
      assert Shuffle.commitment(seed) == :crypto.hash(:sha256, seed)
      assert byte_size(Shuffle.commitment(seed)) == 32
    end

    test "new_seed produces 32 distinct bytes (CSPRNG)" do
      assert byte_size(Shuffle.new_seed()) == 32
      refute Shuffle.new_seed() == Shuffle.new_seed()
    end
  end
end
