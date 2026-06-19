using System.Security.Cryptography;
using Arya.Domain.Cards;

namespace Arya.Domain.Tests;

public class ShuffleTests
{
    // ── determinism (replay safety) ────────────────────────────────────
    [Fact]
    public void SameSeed_DerivesSameDeck()
    {
        var seed = Shuffle.NewSeed();
        Assert.Equal(Shuffle.DeriveDeck(seed), Shuffle.DeriveDeck(seed));
    }

    [Fact]
    public void DifferentSeeds_DeriveDifferentOrderings()
    {
        var a = Shuffle.DeriveDeck([1, 2, 3]);
        var b = Shuffle.DeriveDeck([3, 2, 1]);
        Assert.NotEqual(a, b);
    }

    [Fact]
    public void ShuffleList_IsPureFunctionOfCardsAndSeed()
    {
        byte[] seed = [42, 7, 99];
        var cards = Deck.Standard();
        Assert.Equal(Shuffle.ShuffleList(cards, seed), Shuffle.ShuffleList(cards, seed));
    }

    // ── validity ───────────────────────────────────────────────────────
    [Fact]
    public void DerivedDeck_IsAPermutationOfTheStandard52()
    {
        var deck = Shuffle.DeriveDeck(Shuffle.NewSeed());
        Assert.Equal(52, deck.Count);
        Assert.Equal(52, deck.Distinct().Count());

        static IEnumerable<Card> Sorted(IEnumerable<Card> cards) =>
            cards.OrderBy(c => c.Suit).ThenBy(c => c.Rank);
        Assert.Equal(Sorted(Deck.Standard()), Sorted(deck));
    }

    [Fact]
    public void ListsShorterThanTwo_AreReturnedUnchanged()
    {
        Assert.Empty(Shuffle.ShuffleList(Array.Empty<int>(), [1]));
        Assert.Equal([7], Shuffle.ShuffleList([7], [1]));
    }

    // ── provable fairness ──────────────────────────────────────────────
    [Fact]
    public void Commitment_IsSha256OfSeedAndStable()
    {
        byte[] seed = [0, 1, 2, 3];
        Assert.Equal(SHA256.HashData(seed), Shuffle.Commitment(seed));
        Assert.Equal(32, Shuffle.Commitment(seed).Length);
    }

    [Fact]
    public void NewSeed_Is32CsprngBytes()
    {
        Assert.Equal(32, Shuffle.NewSeed().Length);
        Assert.NotEqual(Shuffle.NewSeed(), Shuffle.NewSeed());
    }
}
