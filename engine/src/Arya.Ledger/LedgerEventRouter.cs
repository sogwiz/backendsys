using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Arya.Ledger;

/// <summary>
/// Filters the `table.events` stream to the **money boundaries** and applies them
/// to the ledger (U8). Reads every event (Kafka delivers the whole topic) but only
/// `PotAwarded` causes a write — mid-hand events (PlayerBet, StreetDealt) and the
/// HandEnded summary are ignored, so ledger writes scale with hands/payouts, not
/// action volume (R4, the flat-writes mechanism).
/// </summary>
public sealed class LedgerEventRouter(LedgerWriter writer, ILogger<LedgerEventRouter> logger)
{
    /// <summary>Apply an envelope if it's a money boundary; returns true if it caused a write.</summary>
    public async Task<bool> Route(string envelopeJson, CancellationToken cancellationToken = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(envelopeJson);
        }
        catch (JsonException)
        {
            logger.LogWarning("Dropping unparseable ledger event");
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.GetProperty("type").GetString() != "PotAwarded")
            {
                return false; // not a money boundary -> no DB write
            }

            var streamId = root.GetProperty("streamId").GetString()!;
            var version = root.GetProperty("version").GetInt64();
            var data = root.GetProperty("data");
            string? userId = data.TryGetProperty("userId", out var u) && u.ValueKind == JsonValueKind.String
                ? u.GetString()
                : null;
            long amount = data.GetProperty("amount").GetInt64();

            if (userId is null)
            {
                logger.LogWarning("PotAwarded without userId on {Stream}/{Version}; skipping", streamId, version);
                return false;
            }

            await writer.ApplyPotAward(streamId, version, userId, amount, cancellationToken);
            return true;
        }
    }
}
