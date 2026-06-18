namespace Arya.Domain.Cards;

/// <summary>
/// A scored 5-card hand: a <see cref="Category"/> (0=high card .. 8=straight
/// flush) plus rank <see cref="Tiebreakers"/> in priority order. Ordered so a
/// higher value is a stronger hand and equal values tie — callers pick winners
/// with <c>&gt;=</c> / max, exactly like the Elixir tuple-ordering original.
/// </summary>
public readonly struct HandValue : IComparable<HandValue>, IEquatable<HandValue>
{
    public int Category { get; }
    public IReadOnlyList<int> Tiebreakers { get; }

    public HandValue(int category, IReadOnlyList<int> tiebreakers)
    {
        Category = category;
        Tiebreakers = tiebreakers;
    }

    public int CompareTo(HandValue other)
    {
        if (Category != other.Category)
        {
            return Category.CompareTo(other.Category);
        }

        int n = Math.Min(Tiebreakers.Count, other.Tiebreakers.Count);
        for (int i = 0; i < n; i++)
        {
            int c = Tiebreakers[i].CompareTo(other.Tiebreakers[i]);
            if (c != 0)
            {
                return c;
            }
        }

        return Tiebreakers.Count.CompareTo(other.Tiebreakers.Count);
    }

    public bool Equals(HandValue other) => CompareTo(other) == 0;

    public override bool Equals(object? obj) => obj is HandValue h && Equals(h);

    public override int GetHashCode()
    {
        var hc = default(HashCode);
        hc.Add(Category);
        foreach (var t in Tiebreakers)
        {
            hc.Add(t);
        }

        return hc.ToHashCode();
    }

    public override string ToString() => $"({Category}, [{string.Join(", ", Tiebreakers)}])";

    public static bool operator >(HandValue a, HandValue b) => a.CompareTo(b) > 0;

    public static bool operator <(HandValue a, HandValue b) => a.CompareTo(b) < 0;

    public static bool operator >=(HandValue a, HandValue b) => a.CompareTo(b) >= 0;

    public static bool operator <=(HandValue a, HandValue b) => a.CompareTo(b) <= 0;

    public static bool operator ==(HandValue a, HandValue b) => a.Equals(b);

    public static bool operator !=(HandValue a, HandValue b) => !a.Equals(b);
}
