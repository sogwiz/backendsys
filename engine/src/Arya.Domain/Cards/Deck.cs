namespace Arya.Domain.Cards;

/// <summary>Standard 52-card deck. Ordered suit-major, rank-ascending.</summary>
public static class Deck
{
    public static IReadOnlyList<int> Ranks { get; } = Enumerable.Range(2, 13).ToArray(); // 2..14
    public static IReadOnlyList<Suit> Suits { get; } =
        [Suit.Clubs, Suit.Diamonds, Suit.Hearts, Suit.Spades];

    /// <summary>The standard ordered 52-card deck.</summary>
    public static IReadOnlyList<Card> Standard()
    {
        var cards = new List<Card>(52);
        foreach (var suit in Suits)
        {
            foreach (var rank in Ranks)
            {
                cards.Add(new Card(rank, suit));
            }
        }

        return cards;
    }
}
