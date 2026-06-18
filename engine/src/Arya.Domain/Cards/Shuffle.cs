using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace Arya.Domain.Cards;

/// <summary>
/// Deterministic, auditable shuffle (KTD-6, R8).
///
/// A Fisher–Yates permutation driven entirely by a 256-bit <c>seed</c>. The same
/// seed always derives the same deck — what makes replay deterministic: the
/// <c>HandStarted</c> event carries the seed and recovery re-derives the identical
/// deck rather than re-randomizing.
///
/// The per-step index is <c>SHA-256(uint32-BE(i) ++ seed)</c> interpreted as an
/// unsigned big-endian integer, not a language RNG, so the permutation is
/// reproducible across runtimes — important for audit / provable fairness.
/// </summary>
public static class Shuffle
{
    /// <summary>Cryptographically strong 32-byte seed (CSPRNG, never a PRNG).</summary>
    public static byte[] NewSeed() => RandomNumberGenerator.GetBytes(32);

    /// <summary>Provable-fairness commitment: SHA-256 of the seed.</summary>
    public static byte[] Commitment(ReadOnlySpan<byte> seed) => SHA256.HashData(seed);

    /// <summary>Deterministically derive a shuffled standard deck from a seed.</summary>
    public static IReadOnlyList<Card> DeriveDeck(ReadOnlySpan<byte> seed) =>
        ShuffleList(Deck.Standard(), seed);

    /// <summary>
    /// Deterministic Fisher–Yates shuffle of <paramref name="cards"/> keyed by
    /// <paramref name="seed"/>. Same (cards, seed) always returns the same ordering.
    /// </summary>
    public static IReadOnlyList<T> ShuffleList<T>(IReadOnlyList<T> cards, ReadOnlySpan<byte> seed)
    {
        if (cards.Count < 2)
        {
            return cards;
        }

        var arr = cards.ToArray();
        for (int i = arr.Length - 1; i >= 1; i--)
        {
            int j = (int)(IndexFor(seed, i) % (i + 1));
            (arr[i], arr[j]) = (arr[j], arr[i]);
        }

        return arr;
    }

    private static BigInteger IndexFor(ReadOnlySpan<byte> seed, int i)
    {
        Span<byte> input = stackalloc byte[4 + seed.Length];
        BinaryPrimitives.WriteUInt32BigEndian(input, (uint)i);
        seed.CopyTo(input[4..]);

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(input, hash);
        return new BigInteger(hash, isUnsigned: true, isBigEndian: true);
    }
}
