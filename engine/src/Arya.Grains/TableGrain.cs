using Arya.Domain.Events;
using Arya.Domain.Hand;
using Arya.Grains.Abstractions;
using Orleans.Runtime;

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
/// Persistence (U5, KTD-3): every safe mutation snapshots the state via
/// <c>WriteStateAsync</c> **before** the call returns — persist-before-ack (R2).
/// On activation the grain restores its last snapshot (R3); recovery is the
/// snapshot, not Kafka replay (Kafka is audit). U7 produces the engine's events
/// to Kafka (audit) + Redis egress.
/// </summary>
public sealed class TableGrain(
    [PersistentState("table", "tableStore")] IPersistentState<TableSnapshot> store,
    ITableEgress egress)
    : Grain, ITableGrain
{
    private TableState _state = null!;

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _state = store.State.Json is { } json
            ? TableStateCodec.Deserialize(json)
            : TableState.New(this.GetPrimaryKeyString());
        return Task.CompletedTask;
    }

    public async Task<JoinResult> Join(string userId, int seat, int stack)
    {
        if (_state.Players.ContainsKey(seat))
        {
            return new JoinResult(false, "seat_taken");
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
        await Commit(_state with { Players = players });
        return new JoinResult(true, null);
    }

    public async Task<ApplyResult> StartHand()
    {
        var result = Engine.StartHand(_state);
        if (!result.IsOk)
        {
            return new ApplyResult(false, result.Error, null);
        }

        return new ApplyResult(true, null, await EmitThenCommit(result.State!, result.Events, actionId: null));
    }

    public async Task<ApplyResult> Apply(ActionCommand command)
    {
        // Resolve the acting seat from the authenticated user — never trust a
        // client-supplied seat (a player must not be able to act for another).
        var seat = _state.Players.Values.FirstOrDefault(p => p.UserId == command.UserId)?.Seat;
        if (seat is null)
        {
            return new ApplyResult(false, "not_seated", null);
        }

        var action = new PlayerAction(seat.Value, command.Type, command.Amount, command.ActionId);
        var result = Engine.ApplyAction(_state, action);
        if (!result.IsOk)
        {
            return new ApplyResult(false, result.Error, null);
        }

        // Idempotent replay (no new events): state unchanged, nothing to emit/persist.
        if (result.Events.Count == 0)
        {
            return new ApplyResult(true, null, View());
        }

        return new ApplyResult(true, null, await EmitThenCommit(result.State!, result.Events, command.ActionId));
    }

    public Task<TableView> GetView() => Task.FromResult(View());

    // Stamp the engine's events with monotonic stream versions, emit them (audit +
    // player egress) **before** persisting (emit-then-persist — events reach the
    // durable log first; a crash before persist re-emits the same (table_id,
    // version) on reprocess, which downstream consumers dedupe — at-least-once,
    // never lost), then persist the snapshot and advance in-RAM state.
    private async Task<TableView> EmitThenCommit(TableState next, IReadOnlyList<IGameEvent> events, string? actionId)
    {
        long firstVersion = _state.Version + 1;
        var committed = next with { Version = _state.Version + events.Count };
        var view = TableViewMapper.ToView(committed);

        await egress.Publish(new EgressBatch(committed.TableId, firstVersion, events, view, actionId));
        await Commit(committed);
        return view;
    }

    // Persist the snapshot, then advance in-RAM state — a storage failure leaves
    // the activation consistent with the durable snapshot (R2).
    private async Task Commit(TableState candidate)
    {
        store.State.Json = TableStateCodec.Serialize(candidate);
        await store.WriteStateAsync();
        _state = candidate;
    }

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
