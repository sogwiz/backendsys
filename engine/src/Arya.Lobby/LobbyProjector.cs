using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Arya.Lobby;

/// <summary>
/// Projects `table.events` into the lobby read model (U9). Eventual + approximate
/// by design: status from HandStarted/HandEnded, hand number from HandStarted,
/// players-in-hand from HoleCardsDealt, and a running pot from HandEnded (avg
/// computed on read). Mid-hand events are ignored.
///
/// (Precise seated count / stakes need a PlayerJoined event — Join doesn't emit
/// today; a documented refinement.)
/// </summary>
public sealed class LobbyProjector(ILobbyStore store, ILogger<LobbyProjector> logger)
{
    public async Task Project(string envelopeJson, CancellationToken cancellationToken = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(envelopeJson);
        }
        catch (JsonException)
        {
            logger.LogWarning("Dropping unparseable lobby event");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            var tableId = root.GetProperty("streamId").GetString()!;
            var data = root.GetProperty("data");

            switch (root.GetProperty("type").GetString())
            {
                case "HandStarted":
                    await store.SetHand(tableId, data.GetProperty("handNo").GetInt32(), cancellationToken);
                    await store.SetStatus(tableId, "playing", cancellationToken);
                    break;

                case "HoleCardsDealt":
                    await store.SetPlayers(tableId, data.GetProperty("seats").GetArrayLength(), cancellationToken);
                    break;

                case "HandEnded":
                    await store.SetStatus(tableId, "waiting", cancellationToken);
                    long pot = 0;
                    foreach (var winner in data.GetProperty("results").GetProperty("winners").EnumerateObject())
                    {
                        pot += winner.Value.GetInt64();
                    }

                    await store.RecordPot(tableId, pot, cancellationToken);
                    break;

                // mid-hand events (PlayerBet, StreetDealt, PotAwarded, …) don't affect the lobby
            }
        }
    }
}
