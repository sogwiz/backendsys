namespace Arya.Lobby;

/// <summary>
/// The lobby read path (U9, R9): active tables + a single table's metadata, served
/// exclusively from the Redis read model — never from the Aurora ledger.
/// </summary>
public sealed class LobbyReadApi(ILobbyStore store)
{
    public Task<IReadOnlyList<LobbyEntry>> ActiveTables(CancellationToken cancellationToken = default) =>
        store.List(cancellationToken);

    public Task<LobbyEntry?> Table(string tableId, CancellationToken cancellationToken = default) =>
        store.Get(tableId, cancellationToken);
}
