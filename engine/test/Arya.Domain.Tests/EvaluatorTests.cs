using Arya.Domain.Cards;

namespace Arya.Domain.Tests;

public class EvaluatorTests
{
    // "Th" => Card(10, Hearts), "As" => Card(14, Spades), etc.
    private static Card C(string s)
    {
        int rank = s[..^1] switch
        {
            "A" => 14,
            "K" => 13,
            "Q" => 12,
            "J" => 11,
            "T" => 10,
            var n => int.Parse(n),
        };
        Suit suit = s[^1] switch
        {
            'c' => Suit.Clubs,
            'd' => Suit.Diamonds,
            'h' => Suit.Hearts,
            's' => Suit.Spades,
            _ => throw new ArgumentException($"bad suit in {s}"),
        };
        return new Card(rank, suit);
    }

    private static IReadOnlyList<Card> H(params string[] cards) => cards.Select(C).ToList();

    private static HandValue V(int category, params int[] tiebreakers) => new(category, tiebreakers);

    // ── category detection ─────────────────────────────────────────────
    [Fact]
    public void StraightFlush() => Assert.Equal(V(8, 14), Evaluator.Evaluate(H("Th", "Jh", "Qh", "Kh", "Ah")));

    [Fact]
    public void FourOfAKind_QuadThenKicker() =>
        Assert.Equal(V(7, 9, 2), Evaluator.Evaluate(H("9h", "9d", "9c", "9s", "2h")));

    [Fact]
    public void FullHouse_TripsThenPair() =>
        Assert.Equal(V(6, 9, 2), Evaluator.Evaluate(H("9h", "9d", "9c", "2s", "2h")));

    [Fact]
    public void Flush_HighToLow() =>
        Assert.Equal(V(5, 13, 9, 7, 5, 2), Evaluator.Evaluate(H("2h", "5h", "7h", "9h", "Kh")));

    [Fact]
    public void Straight() => Assert.Equal(V(4, 6), Evaluator.Evaluate(H("2h", "3d", "4c", "5s", "6h")));

    [Fact]
    public void WheelStraight_IsFiveHigh() =>
        Assert.Equal(V(4, 5), Evaluator.Evaluate(H("Ah", "2d", "3c", "4s", "5h")));

    [Fact]
    public void ThreeOfAKind() =>
        Assert.Equal(V(3, 9, 4, 2), Evaluator.Evaluate(H("9h", "9d", "9c", "4s", "2h")));

    [Fact]
    public void TwoPair_HighLowKicker() =>
        Assert.Equal(V(2, 9, 4, 2), Evaluator.Evaluate(H("9h", "9d", "4c", "4s", "2h")));

    [Fact]
    public void OnePair_PairThenThreeKickers() =>
        Assert.Equal(V(1, 9, 5, 4, 2), Evaluator.Evaluate(H("9h", "9d", "5c", "4s", "2h")));

    [Fact]
    public void HighCard() =>
        Assert.Equal(V(0, 9, 7, 5, 4, 2), Evaluator.Evaluate(H("9h", "7d", "5c", "4s", "2h")));

    [Fact]
    public void CategoryName_MapsTheValue() =>
        Assert.Equal("full_house", Evaluator.CategoryName(Evaluator.Evaluate(H("9h", "9d", "9c", "2s", "2h"))));

    // ── ordering and tiebreaks ─────────────────────────────────────────
    [Fact]
    public void StraightFlush_BeatsFourOfAKind()
    {
        var sf = Evaluator.Evaluate(H("Th", "Jh", "Qh", "Kh", "Ah"));
        var quads = Evaluator.Evaluate(H("9h", "9d", "9c", "9s", "Ah"));
        Assert.True(sf > quads);
    }

    [Fact]
    public void Kicker_DecidesEqualPairs()
    {
        var acesKing = Evaluator.Evaluate(H("Ah", "Ad", "Kc", "4s", "2h"));
        var acesQueen = Evaluator.Evaluate(H("Ah", "Ad", "Qc", "4s", "2h"));
        Assert.True(acesKing > acesQueen);
    }

    [Fact]
    public void HigherStraight_BeatsLower()
    {
        var sixHigh = Evaluator.Evaluate(H("2h", "3d", "4c", "5s", "6h"));
        var fiveHigh = Evaluator.Evaluate(H("Ah", "2d", "3c", "4s", "5h"));
        Assert.True(sixHigh > fiveHigh);
    }

    [Fact]
    public void IdenticalHands_Tie() =>
        Assert.Equal(
            Evaluator.Evaluate(H("Ah", "Kd", "5c", "4s", "2h")),
            Evaluator.Evaluate(H("As", "Kc", "5d", "4h", "2s")));

    // ── best-of-seven selection ────────────────────────────────────────
    [Fact]
    public void PicksTheFlushAmongSeven() =>
        Assert.Equal(V(5, 14, 13, 9, 7, 2), Evaluator.Evaluate(H("Ah", "Kh", "9h", "7h", "2h", "3d", "4s")));

    [Fact]
    public void PicksTheBestStraightWhenBoardPlays() =>
        Assert.Equal(V(4, 14), Evaluator.Evaluate(H("Td", "Jc", "Qh", "Ks", "Ad", "2c", "3h")));

    [Fact]
    public void FiveCardInput_IsEvaluatedDirectly() =>
        Assert.Equal(V(1, 10, 14, 13, 12), Evaluator.Evaluate(H("Th", "Td", "Ac", "Ks", "Qh")));
}
