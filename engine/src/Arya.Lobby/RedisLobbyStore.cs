using StackExchange.Redis;

namespace Arya.Lobby;

/// <summary>
/// Redis-backed lobby read model (U9): a hash per table (<c>lobby:&lt;table&gt;</c>)
/// plus a set of known tables (<c>lobby:tables</c>) for enumeration. Avg pot is
/// kept as running pot-sum + hand-count and computed on read.
/// </summary>
public sealed class RedisLobbyStore(IConnectionMultiplexer redis) : ILobbyStore
{
    private const string TablesSet = "lobby:tables";

    private IDatabase Db => redis.GetDatabase();

    private static string Key(string tableId) => $"lobby:{tableId}";

    public async Task SetStatus(string tableId, string status, CancellationToken cancellationToken = default)
    {
        await Db.SetAddAsync(TablesSet, tableId);
        await Db.HashSetAsync(Key(tableId), "status", status);
    }

    public async Task SetHand(string tableId, int handNo, CancellationToken cancellationToken = default)
    {
        await Db.SetAddAsync(TablesSet, tableId);
        await Db.HashSetAsync(Key(tableId), "hand_no", handNo);
    }

    public async Task SetPlayers(string tableId, int players, CancellationToken cancellationToken = default)
    {
        await Db.SetAddAsync(TablesSet, tableId);
        await Db.HashSetAsync(Key(tableId), "players", players);
    }

    public async Task RecordPot(string tableId, long pot, CancellationToken cancellationToken = default)
    {
        await Db.SetAddAsync(TablesSet, tableId);
        await Db.HashIncrementAsync(Key(tableId), "pot_sum", pot);
        await Db.HashIncrementAsync(Key(tableId), "hand_count", 1);
    }

    public async Task<IReadOnlyList<LobbyEntry>> List(CancellationToken cancellationToken = default)
    {
        var ids = await Db.SetMembersAsync(TablesSet);
        var entries = new List<LobbyEntry>(ids.Length);
        foreach (var id in ids)
        {
            var entry = await Get(id.ToString(), cancellationToken);
            if (entry is not null)
            {
                entries.Add(entry);
            }
        }

        return entries;
    }

    public async Task<LobbyEntry?> Get(string tableId, CancellationToken cancellationToken = default)
    {
        var hash = await Db.HashGetAllAsync(Key(tableId));
        if (hash.Length == 0)
        {
            return null;
        }

        var map = hash.ToDictionary(e => e.Name.ToString(), e => e.Value);
        long potSum = map.TryGetValue("pot_sum", out var ps) ? (long)ps : 0;
        long handCount = map.TryGetValue("hand_count", out var hc) ? (long)hc : 0;

        return new LobbyEntry(
            tableId,
            map.TryGetValue("status", out var s) ? s.ToString() : "waiting",
            map.TryGetValue("players", out var p) ? (int)p : 0,
            map.TryGetValue("hand_no", out var h) ? (int)h : 0,
            handCount > 0 ? potSum / handCount : 0);
    }
}
