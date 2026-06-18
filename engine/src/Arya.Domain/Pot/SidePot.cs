namespace Arya.Domain.Pot;

/// <summary>One player's contribution to the pot this hand.</summary>
public readonly record struct PotEntry(int Seat, int Contributed, bool Folded);

/// <summary>A pot layer: its chip <see cref="Amount"/> and the seats eligible to win it.</summary>
public readonly record struct Pot(int Amount, IReadOnlyList<int> Eligible);

/// <summary>
/// Side-pot calculation and distribution — the highest-risk money path.
///
/// When players go all-in for different amounts the chips form layered pots: a
/// player all-in for less can only win each opponent's bet up to their own
/// contribution. <see cref="Calculate"/> peels these layers and records, per pot,
/// which non-folded players may win it. Folded players' chips stay in the pots as
/// dead money but they are not eligible — so chip totals are always conserved.
/// </summary>
public static class SidePot
{
    /// <summary>
    /// Compute ordered pots (main pot first, then side pots) from per-player
    /// contributions. The sum of pot amounts always equals the sum of all
    /// contributions (chip conservation).
    /// </summary>
    public static IReadOnlyList<Pot> Calculate(IReadOnlyList<PotEntry> entries)
    {
        var contributors = entries.Where(e => e.Contributed > 0).ToList();

        var levels = contributors
            .Select(e => e.Contributed)
            .Distinct()
            .OrderBy(x => x)
            .ToList();

        var pots = new List<Pot>();
        int prev = 0;
        foreach (var level in levels)
        {
            var atOrAbove = contributors.Where(e => e.Contributed >= level).ToList();
            int amount = (level - prev) * atOrAbove.Count;
            var eligible = atOrAbove.Where(e => !e.Folded).Select(e => e.Seat).ToList();
            pots.Add(new Pot(amount, eligible));
            prev = level;
        }

        return MergeAdjacent(pots.Where(p => p.Amount != 0).ToList());
    }

    /// <summary>
    /// Distribute <paramref name="amount"/> chips among <paramref name="winners"/>
    /// (in seat order). Splits evenly; the remainder is given one chip at a time to
    /// the earliest winners, so the result is fully deterministic.
    /// </summary>
    public static IReadOnlyDictionary<int, int> Distribute(int amount, IReadOnlyList<int> winners)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(amount);
        if (winners.Count == 0)
        {
            throw new ArgumentException("at least one winner is required", nameof(winners));
        }

        int n = winners.Count;
        int baseShare = amount / n;
        int remainder = amount % n;

        var result = new Dictionary<int, int>(n);
        for (int i = 0; i < n; i++)
        {
            result[winners[i]] = baseShare + (i < remainder ? 1 : 0);
        }

        return result;
    }

    // Merge consecutive pots with the same eligible set — contested by exactly
    // the same players, so they need not be tracked separately.
    private static IReadOnlyList<Pot> MergeAdjacent(List<Pot> pots)
    {
        var merged = new List<Pot>(pots.Count);
        foreach (var pot in pots)
        {
            if (merged.Count > 0 && SameEligibility(merged[^1].Eligible, pot.Eligible))
            {
                merged[^1] = merged[^1] with { Amount = merged[^1].Amount + pot.Amount };
            }
            else
            {
                merged.Add(pot);
            }
        }

        return merged;
    }

    private static bool SameEligibility(IReadOnlyList<int> a, IReadOnlyList<int> b) =>
        a.Count == b.Count && a.OrderBy(x => x).SequenceEqual(b.OrderBy(x => x));
}
