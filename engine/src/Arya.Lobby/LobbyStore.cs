using System.Collections.Concurrent;

namespace Arya.Lobby;

/// <summary>A table's public lobby metadata (the CQRS read model, R6/R9).</summary>
public sealed record LobbyEntry(string TableId, string Status, int Players, int HandNo, long AvgPot);

/// <summary>
/// The lobby read-model store (U9). The port keeps the projector/read API free of
/// Redis specifics; <see cref="RedisLobbyStore"/> is production, the in-memory one
/// powers Docker-free tests and dev. Lobby reads come from here only — never Aurora.
/// </summary>
public interface ILobbyStore
{
    Task SetStatus(string tableId, string status, CancellationToken cancellationToken = default);
    Task SetHand(string tableId, int handNo, CancellationToken cancellationToken = default);
    Task SetPlayers(string tableId, int players, CancellationToken cancellationToken = default);
    Task RecordPot(string tableId, long pot, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LobbyEntry>> List(CancellationToken cancellationToken = default);
    Task<LobbyEntry?> Get(string tableId, CancellationToken cancellationToken = default);
}

/// <summary>In-memory lobby store (dev/tests). Avg pot = pot-sum / hand-count.</summary>
public sealed class InMemoryLobbyStore : ILobbyStore
{
    private sealed class Row
    {
        public string Status = "waiting";
        public int Players;
        public int HandNo;
        public long PotSum;
        public int HandCount;
    }

    private readonly ConcurrentDictionary<string, Row> _tables = new();

    private Row RowOf(string tableId) => _tables.GetOrAdd(tableId, _ => new Row());

    public Task SetStatus(string tableId, string status, CancellationToken cancellationToken = default)
    {
        RowOf(tableId).Status = status;
        return Task.CompletedTask;
    }

    public Task SetHand(string tableId, int handNo, CancellationToken cancellationToken = default)
    {
        RowOf(tableId).HandNo = handNo;
        return Task.CompletedTask;
    }

    public Task SetPlayers(string tableId, int players, CancellationToken cancellationToken = default)
    {
        RowOf(tableId).Players = players;
        return Task.CompletedTask;
    }

    public Task RecordPot(string tableId, long pot, CancellationToken cancellationToken = default)
    {
        var row = RowOf(tableId);
        row.PotSum += pot;
        row.HandCount++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<LobbyEntry>> List(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<LobbyEntry>>(_tables.Select(kv => ToEntry(kv.Key, kv.Value)).ToArray());

    public Task<LobbyEntry?> Get(string tableId, CancellationToken cancellationToken = default) =>
        Task.FromResult(_tables.TryGetValue(tableId, out var row) ? ToEntry(tableId, row) : null);

    private static LobbyEntry ToEntry(string id, Row r) =>
        new(id, r.Status, r.Players, r.HandNo, r.HandCount > 0 ? r.PotSum / r.HandCount : 0);
}
