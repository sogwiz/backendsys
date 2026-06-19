namespace Arya.Grains.Abstractions;

/// <summary>
/// One grain per poker table, keyed by <c>table_id</c>. Orleans guarantees a
/// single activation cluster-wide — that single-activation is the one-writer
/// invariant (R1, KTD-1). The grain holds live hand state in RAM and drives the
/// pure domain engine; the durable money guarantee is anchored below it (KTD-5).
/// </summary>
public interface ITableGrain : IGrainWithStringKey
{
    /// <summary>Seat a player with a buy-in stack (takes effect on the next hand).</summary>
    Task<JoinResult> Join(string userId, int seat, int stack);

    /// <summary>Deal a new hand.</summary>
    Task<ApplyResult> StartHand();

    /// <summary>Apply a player action (idempotent on <see cref="ActionCommand.ActionId"/>).</summary>
    Task<ApplyResult> Apply(ActionCommand command);

    /// <summary>The current public table view (hole cards stripped).</summary>
    Task<TableView> GetView();
}
