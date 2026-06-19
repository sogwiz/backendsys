using System.Text.Json;
using Arya.Domain.Hand;
using Arya.Grains.Abstractions;
using Arya.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arya.Integration.Tests;

/// <summary>
/// Fast, deterministic tests of the U6 command-routing + commit logic with a fake
/// grain (no Kafka/Orleans). The real Kafka-container round-trip is exercised in
/// U10's end-to-end gates.
/// </summary>
public class CommandConsumerTests
{
    private sealed class FakeTableGrain : ITableGrain
    {
        public List<ActionCommand> Applied { get; } = [];
        public Func<ActionCommand, Task<ApplyResult>>? OnApply { get; init; }

        public Task<ApplyResult> Apply(ActionCommand command)
        {
            Applied.Add(command);
            return OnApply?.Invoke(command) ?? Task.FromResult(new ApplyResult(true, null, null));
        }

        public Task<JoinResult> Join(string userId, int seat, int stack) => Task.FromResult(new JoinResult(true, null));
        public Task<ApplyResult> StartHand() => Task.FromResult(new ApplyResult(true, null, null));
        public Task<TableView> GetView() => Task.FromResult(new TableView { TableId = "t1" });
    }

    private static CommandRouter Router(ITableGrain grain) =>
        new(_ => grain, NullLogger<CommandRouter>.Instance);

    private static string ActionJson(string userId, string type, int? amount = null, string? actionId = null) =>
        JsonSerializer.Serialize(new { tableId = "t1", userId, type, amount, actionId });

    // ── execution note: commit only AFTER the grain has applied ────────
    [Fact]
    public async Task OffsetNotCommittedUntilTheGrainApplies()
    {
        var release = new TaskCompletionSource();
        var entered = false;
        var grain = new FakeTableGrain
        {
            OnApply = async _ =>
            {
                entered = true;
                await release.Task;
                return new ApplyResult(true, null, null);
            },
        };

        var routeTask = Router(grain).Route("t1", ActionJson("alice", "call", actionId: "a1"));
        await Task.Delay(50);

        Assert.True(entered);              // the grain is mid-Apply...
        Assert.False(routeTask.IsCompleted); // ...so Route hasn't returned -> the consumer hasn't committed

        release.SetResult();
        Assert.Equal(RouteOutcome.Processed, await routeTask); // only now would the offset commit
    }

    [Fact]
    public void Consumer_CommitsUnlessTransient()
    {
        Assert.True(CommandConsumer.ShouldCommit(RouteOutcome.Processed));
        Assert.True(CommandConsumer.ShouldCommit(RouteOutcome.Skipped));
        Assert.False(CommandConsumer.ShouldCommit(RouteOutcome.Transient));
    }

    [Fact]
    public async Task ValidAction_IsAppliedToTheGrain_AndCommitted()
    {
        var grain = new FakeTableGrain();
        var outcome = await Router(grain).Route("t1", ActionJson("alice", "bet", 500, "a1"));

        Assert.Equal(RouteOutcome.Processed, outcome);
        var cmd = Assert.Single(grain.Applied);
        Assert.Equal("alice", cmd.UserId);
        Assert.Equal(ActionType.Bet, cmd.Type);
        Assert.Equal(500, cmd.Amount);
        Assert.Equal("a1", cmd.ActionId);
    }

    [Fact]
    public async Task ValidationRejection_StillCommits()
    {
        // out-of-turn / not-seated is terminal — it won't succeed on replay, so commit.
        var grain = new FakeTableGrain { OnApply = _ => Task.FromResult(new ApplyResult(false, "out_of_turn", null)) };
        Assert.Equal(RouteOutcome.Processed, await Router(grain).Route("t1", ActionJson("alice", "check")));
    }

    [Fact]
    public async Task TransientGrainFailure_IsNotCommitted_SoItReprocesses()
    {
        var grain = new FakeTableGrain { OnApply = _ => throw new InvalidOperationException("silo busy") };
        var outcome = await Router(grain).Route("t1", ActionJson("alice", "call"));

        Assert.Equal(RouteOutcome.Transient, outcome);
        Assert.False(CommandConsumer.ShouldCommit(outcome));
    }

    [Fact]
    public async Task MalformedMessage_IsSkipped_AndNeverReachesTheGrain()
    {
        var grain = new FakeTableGrain();
        Assert.Equal(RouteOutcome.Skipped, await Router(grain).Route("t1", "{not valid json"));
        Assert.Empty(grain.Applied);
    }

    // ── codec ───────────────────────────────────────────────────────────
    [Theory]
    [InlineData("fold", ActionType.Fold)]
    [InlineData("check", ActionType.Check)]
    [InlineData("call", ActionType.Call)]
    [InlineData("bet", ActionType.Bet)]
    [InlineData("raise", ActionType.Raise)]
    public void Codec_MapsEdgeActionStrings(string wire, ActionType expected)
    {
        Assert.True(CommandCodec.TryParseType(wire, out var type));
        Assert.Equal(expected, type);
    }

    [Fact]
    public void Codec_ParsesEdgeJson()
    {
        var cmd = CommandCodec.ParseAction(ActionJson("alice", "raise", 40, "a9"));
        Assert.NotNull(cmd);
        Assert.Equal("alice", cmd!.UserId);
        Assert.Equal(ActionType.Raise, cmd.Type);
        Assert.Equal(40, cmd.Amount);
        Assert.Equal("a9", cmd.ActionId);
    }

    [Fact]
    public void Codec_ReturnsNullForUnknownType() =>
        Assert.Null(CommandCodec.ParseAction(ActionJson("alice", "teleport")));
}
