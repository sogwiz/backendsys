namespace Arya.Domain.Cards;

/// <summary>
/// Texas Hold'em hand evaluator. <see cref="Evaluate"/> takes 5..7 cards and
/// returns the best 5-card <see cref="HandValue"/>. For 7 cards it scores all 21
/// five-card combinations and keeps the best.
/// </summary>
public static class Evaluator
{
    private static readonly IReadOnlyDictionary<int, string> Categories = new Dictionary<int, string>
    {
        [8] = "straight_flush",
        [7] = "four_of_a_kind",
        [6] = "full_house",
        [5] = "flush",
        [4] = "straight",
        [3] = "three_of_a_kind",
        [2] = "two_pair",
        [1] = "one_pair",
        [0] = "high_card",
    };

    /// <summary>Best 5-card hand value from 5..7 cards.</summary>
    public static HandValue Evaluate(IReadOnlyList<Card> cards)
    {
        if (cards.Count is < 5 or > 7)
        {
            throw new ArgumentException("evaluate expects 5 to 7 cards", nameof(cards));
        }

        HandValue? best = null;
        foreach (var combo in Combinations(cards, 5))
        {
            var v = Score5(combo);
            if (best is null || v > best.Value)
            {
                best = v;
            }
        }

        return best!.Value;
    }

    /// <summary>Human-readable category name for a hand value.</summary>
    public static string CategoryName(HandValue value) => Categories[value.Category];

    private static HandValue Score5(IReadOnlyList<Card> cards)
    {
        var ranks = cards.Select(c => c.Rank).OrderByDescending(r => r).ToList();
        bool flush = cards.Select(c => c.Suit).Distinct().Count() == 1;
        var (isStraight, straightHigh) = Straight(ranks);

        // Groups sorted by (count, rank) descending — quad/trip/pair first, then
        // kickers high-to-low. The rank order within equal counts is the tiebreak.
        var groups = ranks
            .GroupBy(r => r)
            .Select(g => (Rank: g.Key, Count: g.Count()))
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.Rank)
            .ToList();

        var counts = groups.Select(g => g.Count).ToList();
        var groupRanks = groups.Select(g => g.Rank).ToList();

        if (isStraight && flush)
        {
            return new HandValue(8, [straightHigh]);
        }

        if (Counts(counts, 4, 1))
        {
            return new HandValue(7, groupRanks);
        }

        if (Counts(counts, 3, 2))
        {
            return new HandValue(6, groupRanks);
        }

        if (flush)
        {
            return new HandValue(5, ranks);
        }

        if (isStraight)
        {
            return new HandValue(4, [straightHigh]);
        }

        if (Counts(counts, 3, 1, 1))
        {
            return new HandValue(3, groupRanks);
        }

        if (Counts(counts, 2, 2, 1))
        {
            return new HandValue(2, groupRanks);
        }

        if (Counts(counts, 2, 1, 1, 1))
        {
            return new HandValue(1, groupRanks);
        }

        return new HandValue(0, ranks);
    }

    // ranks: descending, length 5.
    private static (bool IsStraight, int High) Straight(List<int> ranksDesc)
    {
        var uniq = ranksDesc.Distinct().ToList();

        if (uniq.Count == 5 && uniq[0] - uniq[^1] == 4)
        {
            return (true, uniq[0]);
        }

        // wheel: A-2-3-4-5 plays as a five-high straight.
        if (uniq.SequenceEqual([14, 5, 4, 3, 2]))
        {
            return (true, 5);
        }

        return (false, 0);
    }

    private static bool Counts(List<int> counts, params int[] pattern) => counts.SequenceEqual(pattern);

    private static IEnumerable<IReadOnlyList<Card>> Combinations(IReadOnlyList<Card> cards, int k)
    {
        int n = cards.Count;
        var idx = new int[k];
        for (int i = 0; i < k; i++)
        {
            idx[i] = i;
        }

        while (true)
        {
            yield return idx.Select(i => cards[i]).ToList();

            int p = k - 1;
            while (p >= 0 && idx[p] == n - k + p)
            {
                p--;
            }

            if (p < 0)
            {
                yield break;
            }

            idx[p]++;
            for (int j = p + 1; j < k; j++)
            {
                idx[j] = idx[j - 1] + 1;
            }
        }
    }
}
