using Arya.Domain.Hand;
using Arya.Grains.Abstractions;

namespace Arya.Grains;

/// <summary>
/// The table actor: one Orleans grain per <c>table_id</c>, holding live hand
/// state in RAM (R1). A thin driver over the pure <see cref="Engine"/> — it
/// routes commands into the engine, holds the resulting state, and projects the
/// public view. Orleans single-activation is the one-writer invariant (KTD-1).
///
/// Idempotency (KTD-7) is inherent: the engine dedupes on
/// <see cref="PlayerAction.ActionId"/> via <see cref="TableState.AppliedActions"/>.
///
/// U5 adds Redis grain persistence (persist-before-ack). U7 produces the engine's
/// events to Kafka (audit) + Redis egress.
/// </summary>
public sealed class TableGrain : Grain, ITableGrain
{
    private TableState _state = null!;

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _state = TableState.New(this.GetPrimaryKeyString());
        return Task.CompletedTask;
    }

    public Task<JoinResult> Join(string userId, int seat, int stack)
    {
        if (_state.Players.ContainsKey(seat))
        {
            return Task.FromResult(new JoinResult(false, "seat_taken"));
        }

        var players = new Dictionary<int, Player>(_state.Players)
        {
            [seat] = new Player
            {
                Id = seat,
                Seat = seat,
                Stack = stack,
                UserId = userId,
                Status = PlayerStatus.SittingOut,
            },
        };
        _state = _state with { Players = players };
        return Task.FromResult(new JoinResult(true, null));
    }

    public Task<ApplyResult> StartHand()
    {
        var result = Engine.StartHand(_state);
        if (!result.IsOk)
        {
            return Task.FromResult(new ApplyResult(false, result.Error, null));
        }

        _state = result.State!;
        return Task.FromResult(new ApplyResult(true, null, View()));
    }

    public Task<ApplyResult> Apply(ActionCommand command)
    {
        var action = new PlayerAction(command.Seat, command.Type, command.Amount, command.ActionId);
        var result = Engine.ApplyAction(_state, action);
        if (!result.IsOk)
        {
            return Task.FromResult(new ApplyResult(false, result.Error, null));
        }

        _state = result.State!;
        // U7: produce result.Events to Kafka (audit topic) + Redis sharded egress here.
        return Task.FromResult(new ApplyResult(true, null, View()));
    }

    public Task<TableView> GetView() => Task.FromResult(View());

    private TableView View() => TableViewMapper.ToView(_state);
}

/// <summary>Projects domain <see cref="TableState"/> to the public <see cref="TableView"/> (hole cards stripped, R7).</summary>
internal static class TableViewMapper
{
    public static TableView ToView(TableState s) => new()
    {
        TableId = s.TableId,
        Phase = s.Phase,
        HandNo = s.HandNo,
        Button = s.Button,
        ToAct = s.ToAct,
        CurrentBet = s.CurrentBet,
        Board = s.Board.Select(c => c.ToString()).ToArray(),
        Seats = s.Seats
            .Select(seat => s.Players[seat])
            .Select(p => new SeatView(p.Seat, p.UserId, p.Stack, p.Status, p.CommittedRound, p.HasActed))
            .ToArray(),
        Pot = s.Players.Values.Sum(p => p.CommittedTotal),
        Version = s.Version,
    };
}
