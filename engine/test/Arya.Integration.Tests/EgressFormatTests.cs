using System.Text.Json;
using Arya.Domain.Events;
using Arya.Domain.Hand;
using Arya.Grains.Abstractions;
using Arya.Streaming;

namespace Arya.Integration.Tests;

public class EgressFormatTests
{
    private static TableView SampleView() => new()
    {
        TableId = "t1",
        Phase = Phase.Flop,
        HandNo = 3,
        ToAct = 1,
        CurrentBet = 20,
        Board = ["Ah", "Kd", "7c"],
        Seats = [new SeatView(0, "alice", 198, PlayerStatus.Active, 0, false)],
        Pot = 60,
        Version = 12,
    };

    [Fact]
    public void RedisChannel_MatchesTheEdgesSubscription()
    {
        // edge: const channel = (tableId) => `updates:${tableId}`
        Assert.Equal("updates:t1", EgressFormat.RedisChannel("t1"));
    }

    [Fact]
    public void PlayerMessage_CarriesViewAndActionId()
    {
        var json = EgressFormat.PlayerMessage(SampleView(), "a1");
        using var doc = JsonDocument.Parse(json);

        Assert.Equal("a1", doc.RootElement.GetProperty("actionId").GetString());
        var view = doc.RootElement.GetProperty("view");
        Assert.Equal("t1", view.GetProperty("tableId").GetString());
        Assert.Equal(1, view.GetProperty("seats").GetArrayLength());
        Assert.Equal(3, view.GetProperty("board").GetArrayLength());
    }

    [Fact]
    public void PlayerMessage_NeverLeaksHoleCards()
    {
        var json = EgressFormat.PlayerMessage(SampleView(), "a1");
        // the public view type carries no hole-card field — verify it's nowhere in the wire form
        Assert.DoesNotContain("hole", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EventEnvelope_WrapsEventWithStreamIdentityAndVersion()
    {
        var json = EgressFormat.EventEnvelope("t1", 5, new PlayerBet(Seat: 2, Amount: 50));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("t1", root.GetProperty("streamId").GetString());
        Assert.Equal(5, root.GetProperty("version").GetInt64());
        Assert.Equal("PlayerBet", root.GetProperty("type").GetString());
        Assert.Equal(2, root.GetProperty("data").GetProperty("seat").GetInt32());
        Assert.Equal(50, root.GetProperty("data").GetProperty("amount").GetInt32());
    }
}
