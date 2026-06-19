using Arya.Domain.Pot;

namespace Arya.Domain.Tests;

public class SidePotTests
{
    // players are seat ids (ints), matching the engine's seat model
    private static PotEntry E(int seat, int contributed, bool folded = false) =>
        new(seat, contributed, folded);

    private static int[] Sorted(IEnumerable<int> seats) => seats.OrderBy(x => x).ToArray();

    // ── calculate: happy path ──────────────────────────────────────────
    [Fact]
    public void NoAllIn_SingleMainPotEligibleToAll()
    {
        var pots = SidePot.Calculate([E(0, 100), E(1, 100), E(2, 100)]);
        var pot = Assert.Single(pots);
        Assert.Equal(300, pot.Amount);
        Assert.Equal([0, 1, 2], Sorted(pot.Eligible));
    }

    [Fact]
    public void EmptyOrZeroContributions_ProduceNoPots()
    {
        Assert.Empty(SidePot.Calculate([]));
        Assert.Empty(SidePot.Calculate([E(0, 0), E(1, 0)]));
    }

    // ── calculate: side pots ───────────────────────────────────────────
    [Fact]
    public void SingleShortAllIn_MainPotAndOneSidePot()
    {
        var pots = SidePot.Calculate([E(0, 50), E(1, 100), E(2, 100)]);
        Assert.Equal(2, pots.Count);
        Assert.Equal(150, pots[0].Amount);
        Assert.Equal([0, 1, 2], Sorted(pots[0].Eligible));
        Assert.Equal(100, pots[1].Amount);
        Assert.Equal([1, 2], Sorted(pots[1].Eligible));
    }

    [Fact]
    public void StaggeredAllIns_LayeredCorrectly()
    {
        var pots = SidePot.Calculate([E(0, 50), E(1, 100), E(2, 200)]);
        Assert.Equal(3, pots.Count);
        Assert.Equal(150, pots[0].Amount);
        Assert.Equal([0, 1, 2], Sorted(pots[0].Eligible));
        Assert.Equal(100, pots[1].Amount);
        Assert.Equal([1, 2], Sorted(pots[1].Eligible));
        Assert.Equal(100, pots[2].Amount);
        Assert.Equal([2], pots[2].Eligible);
    }

    // ── folded players ─────────────────────────────────────────────────
    [Fact]
    public void FoldedContributorChipsStay_ButCannotWin()
    {
        var pots = SidePot.Calculate([E(0, 100, folded: true), E(1, 100), E(2, 100)]);
        var pot = Assert.Single(pots);
        Assert.Equal(300, pot.Amount);
        Assert.Equal([1, 2], Sorted(pot.Eligible));
    }

    [Fact]
    public void AdjacentLayersWithIdenticalEligibility_Merge()
    {
        // seat 2 is all-in for 50 and folded; 0 and 1 each put in 100.
        var pots = SidePot.Calculate([E(0, 100), E(1, 100), E(2, 50, folded: true)]);
        var pot = Assert.Single(pots);
        Assert.Equal(250, pot.Amount);
        Assert.Equal([0, 1], Sorted(pot.Eligible));
    }

    // ── chip conservation invariant ────────────────────────────────────
    [Theory]
    [MemberData(nameof(Shapes))]
    public void SumOfPots_EqualsSumOfContributions(PotEntry[] shape)
    {
        var pots = SidePot.Calculate(shape);
        Assert.Equal(shape.Sum(e => e.Contributed), pots.Sum(p => p.Amount));
    }

    public static IEnumerable<object[]> Shapes()
    {
        yield return [new[] { E(0, 100), E(1, 100), E(2, 100) }];
        yield return [new[] { E(0, 50), E(1, 100), E(2, 200) }];
        yield return [new[] { E(0, 100, folded: true), E(1, 100), E(2, 100) }];
        yield return [new[] { E(0, 25), E(1, 75), E(2, 75, folded: true), E(3, 200) }];
        yield return [new[] { E(0, 10), E(1, 10), E(2, 10), E(3, 10), E(4, 10) }];
    }

    // ── distribute (odd-chip remainder) ────────────────────────────────
    [Fact]
    public void Distribute_EvenSplit()
    {
        var d = SidePot.Distribute(300, [0, 1, 2]);
        Assert.Equal(100, d[0]);
        Assert.Equal(100, d[1]);
        Assert.Equal(100, d[2]);
    }

    [Fact]
    public void Distribute_RemainderGoesToEarliestWinners()
    {
        var d1 = SidePot.Distribute(301, [0, 1, 2]);
        Assert.Equal(101, d1[0]);
        Assert.Equal(100, d1[1]);
        Assert.Equal(100, d1[2]);

        var d2 = SidePot.Distribute(302, [0, 1, 2]);
        Assert.Equal(101, d2[0]);
        Assert.Equal(101, d2[1]);
        Assert.Equal(100, d2[2]);
    }

    [Fact]
    public void Distribute_SingleWinnerTakesWholePot()
    {
        var d = SidePot.Distribute(175, [0]);
        Assert.Equal(175, d[0]);
    }

    [Fact]
    public void Distribute_ConservesChips()
    {
        var d = SidePot.Distribute(307, [0, 1, 2, 3]);
        Assert.Equal(307, d.Values.Sum());
    }
}
