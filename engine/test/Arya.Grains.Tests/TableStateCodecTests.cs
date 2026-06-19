using Arya.Domain.Hand;
using Arya.Grains;

namespace Arya.Grains.Tests;

public class TableStateCodecTests
{
    private static TableState PopulatedState()
    {
        var players = Enumerable
            .Range(0, 3)
            .ToDictionary(
                seat => seat,
                seat => new Player { Id = seat, Seat = seat, Stack = 200, UserId = $"u{seat}", Status = PlayerStatus.SittingOut });

        // a real dealt hand + one applied action -> populates hole cards, blinds,
        // committed chips, seed, AppliedActions, version-carrying state.
        var dealt = Engine.StartHand(TableState.New("t") with { Players = players }, [7, 7, 7, 7]).State!;
        var afterCall = Engine
            .ApplyAction(dealt, new PlayerAction(dealt.ToAct!.Value, ActionType.Call, ActionId: "a1"))
            .State!;
        return afterCall;
    }

    [Fact]
    public void RoundTrip_PreservesTheFullState()
    {
        var s = PopulatedState();

        var restored = TableStateCodec.Deserialize(TableStateCodec.Serialize(s));

        Assert.Equal(s.TableId, restored.TableId);
        Assert.Equal(s.Phase, restored.Phase);
        Assert.Equal(s.HandNo, restored.HandNo);
        Assert.Equal(s.Button, restored.Button);
        Assert.Equal(s.ToAct, restored.ToAct);
        Assert.Equal(s.CurrentBet, restored.CurrentBet);
        Assert.Equal(s.MinRaise, restored.MinRaise);
        Assert.Equal(s.Version, restored.Version);
        Assert.Equal(s.Seed, restored.Seed);
        Assert.Equal(s.Board, restored.Board);
        Assert.Equal(s.AppliedActions, restored.AppliedActions);

        Assert.Equal(s.Players.Count, restored.Players.Count);
        foreach (var (seat, p) in s.Players)
        {
            var r = restored.Players[seat];
            Assert.Equal(p.Stack, r.Stack);
            Assert.Equal(p.Status, r.Status);
            Assert.Equal(p.CommittedTotal, r.CommittedTotal);
            Assert.Equal(p.CommittedRound, r.CommittedRound);
            Assert.Equal(p.HasActed, r.HasActed);
            Assert.Equal(p.UserId, r.UserId);
            Assert.Equal(p.Hole, r.Hole); // private cards survive (persisted, never broadcast)
        }
    }

    [Fact]
    public void RoundTrip_PreservesAppliedActions_ForIdempotency()
    {
        var s = PopulatedState();
        Assert.Contains("a1", s.AppliedActions);

        var restored = TableStateCodec.Deserialize(TableStateCodec.Serialize(s));

        // replaying the persisted action after restore is a no-op (R3)
        var replay = Engine.ApplyAction(restored, new PlayerAction(0, ActionType.Call, ActionId: "a1"));
        Assert.True(replay.IsOk);
        Assert.Empty(replay.Events);
    }
}
