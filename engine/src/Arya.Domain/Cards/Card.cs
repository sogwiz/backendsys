namespace Arya.Domain.Cards;

public enum Suit
{
    Clubs,
    Diamonds,
    Hearts,
    Spades,
}

/// <summary>
/// A playing card. <see cref="Rank"/> is 2..14 (11=J, 12=Q, 13=K, 14=A).
/// A value type with value equality so it compares and serializes trivially
/// into the event log.
/// </summary>
public readonly record struct Card(int Rank, Suit Suit)
{
    public override string ToString()
    {
        var r = Rank switch
        {
            14 => "A",
            13 => "K",
            12 => "Q",
            11 => "J",
            10 => "T",
            _ => Rank.ToString(),
        };
        return $"{r}{char.ToLowerInvariant(Suit.ToString()[0])}";
    }
}
