using Arya.Domain.Hand;
using Arya.Grains.Abstractions;
using Orleans.Runtime;

namespace Arya.Grains.Tests;

/// <summary>
/// Grain persistence (U5): a confirmed mutation is snapshotted before the call
/// returns (persist-before-ack, R2), and a deactivated grain restores its last
/// snapshot on reactivation (R3). Uses in-memory grain storage, which survives
/// deactivation; the Redis provider is exercised end-to-end in U10.
/// </summary>
public sealed class PersistenceTests(ClusterFixture fixture) : IClassFixture<ClusterFixture>
{
    private ITableGrain Grain(string id) => fixture.Cluster.GrainFactory.GetGrain<ITableGrain>(id);

    private static ActionCommand Action(string userId, ActionType type, string? actionId = null) =>
        new() { UserId = userId, Type = type, ActionId = actionId };

    // Dealt() seats alice@0, bob@1, carol@2 — map a seat back to its user.
    private static string User(int seat) => new[] { "alice", "bob", "carol" }[seat];

    // Force Orleans to collect idle activations, so the next call reactivates
    // from the persisted snapshot rather than the in-RAM field.
    private Task DeactivateIdleGrains() =>
        fixture.Cluster.Client.GetGrain<IManagementGrain>(0).ForceActivationCollection(TimeSpan.Zero);

    private async Task<ITableGrain> Dealt(string id)
    {
        var g = Grain(id);
        await g.Join("alice", 0, 200);
        await g.Join("bob", 1, 200);
        await g.Join("carol", 2, 200);
        await g.StartHand();
        return g;
    }

    [Fact]
    public async Task State_SurvivesDeactivationAndReactivation()
    {
        var g = await Dealt("t_persist");
        int actor = (await g.GetView()).ToAct!.Value;
        await g.Apply(Action(User(actor), ActionType.Call, "p1"));
        var before = await g.GetView();

        await DeactivateIdleGrains();

        // a fresh activation must rebuild from the snapshot
        var restored = await Grain("t_persist").GetView();
        Assert.Equal(before.HandNo, restored.HandNo);
        Assert.Equal(before.Phase, restored.Phase);
        Assert.Equal(before.ToAct, restored.ToAct);
        Assert.Equal(before.Pot, restored.Pot);
        Assert.Equal(before.CurrentBet, restored.CurrentBet);
        foreach (var seat in before.Seats)
        {
            Assert.Equal(seat.Stack, restored.Seats.Single(s => s.Seat == seat.Seat).Stack);
        }
    }

    [Fact]
    public async Task ReprocessedActionId_AfterReactivation_IsIdempotent()
    {
        var g = await Dealt("t_persist_idem");
        int actor = (await g.GetView()).ToAct!.Value;
        await g.Apply(Action(User(actor), ActionType.Call, "dup1"));
        var afterFirst = await g.GetView();

        await DeactivateIdleGrains();

        // Kafka redelivery after a crash: same action_id, applied to the restored
        // state -> the engine dedupes (AppliedActions persisted) -> no double-apply.
        var replay = await Grain("t_persist_idem").Apply(Action(User(actor), ActionType.Call, "dup1"));
        Assert.True(replay.Ok);
        Assert.Equal(afterFirst.ToAct, replay.View!.ToAct);
        Assert.Equal(afterFirst.Pot, replay.View.Pot);
    }
}
