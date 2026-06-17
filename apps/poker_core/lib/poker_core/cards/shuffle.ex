defmodule PokerCore.Cards.Shuffle do
  @moduledoc """
  Deterministic, auditable shuffle (KTD-6).

  The shuffle is a Fisher-Yates permutation driven entirely by a 256-bit
  `seed`. The same seed always derives the same deck, which is what makes
  event replay deterministic: the `HandStarted` event carries the seed, and
  recovery re-derives the identical deck rather than re-randomizing.

  `new_seed/0` uses a CSPRNG (`:crypto.strong_rand_bytes`), never `:rand`.
  `commitment/1` supports provable-fairness: the server publishes the hash of
  its seed before the hand and reveals the seed after, so players can verify
  the deck was not altered.

  The per-step index is derived as `SHA-256(<<i::32, seed>>)` rather than from
  Erlang's `:rand`, so the permutation is reproducible across OTP versions and
  independent of any RNG implementation detail — important for audit.
  """

  alias PokerCore.Cards.Deck

  @doc "Cryptographically strong 32-byte seed."
  @spec new_seed() :: binary()
  def new_seed, do: :crypto.strong_rand_bytes(32)

  @doc "Provable-fairness commitment: SHA-256 of the seed."
  @spec commitment(binary()) :: binary()
  def commitment(seed) when is_binary(seed), do: :crypto.hash(:sha256, seed)

  @doc "Deterministically derive a shuffled standard deck from a seed."
  @spec derive_deck(binary()) :: [Deck.card()]
  def derive_deck(seed) when is_binary(seed), do: shuffle(Deck.standard(), seed)

  @doc """
  Deterministic Fisher-Yates shuffle of `cards`, keyed by `seed`.

  Same `(cards, seed)` always returns the same ordering.
  """
  @spec shuffle([any()], binary()) :: [any()]
  def shuffle(cards, _seed) when is_list(cards) and length(cards) < 2, do: cards

  def shuffle(cards, seed) when is_list(cards) and is_binary(seed) do
    arr = List.to_tuple(cards)
    n = tuple_size(arr)

    (n - 1)..1//-1
    |> Enum.reduce(arr, fn i, acc ->
      j = rem(index_for(seed, i), i + 1)
      swap(acc, i, j)
    end)
    |> Tuple.to_list()
  end

  defp index_for(seed, i) do
    <<x::unsigned-integer-size(256)>> = :crypto.hash(:sha256, <<i::32, seed::binary>>)
    x
  end

  defp swap(t, i, i), do: t

  defp swap(t, i, j) do
    vi = elem(t, i)
    vj = elem(t, j)
    t |> put_elem(i, vj) |> put_elem(j, vi)
  end
end
