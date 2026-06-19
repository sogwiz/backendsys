using System.Text.Json;
using Arya.Domain.Events;
using Arya.Grains.Abstractions;

namespace Arya.Streaming;

/// <summary>
/// Pure wire-format for the egress (U7) — the serialization seam, isolated from
/// the Kafka/Redis I/O so it's unit-testable.
///
///  * Audit: each event → `table.events` as an envelope
///    `{streamId, version, type, data}` (the ledger U8, lobby U9, archive U11 read this).
///  * Player egress: the public view + originating action id → Redis
///    `updates:&lt;table&gt;`, the exact channel the edge's RedisShardedBus subscribes to.
/// </summary>
public static class EgressFormat
{
    public const string EventsTopic = "table.events";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The Redis channel the edge subscribes to for a table's public updates.</summary>
    public static string RedisChannel(string tableId) => $"updates:{tableId}";

    /// <summary>The player-facing message: the public view (no hole cards, R7) + the action id (KTD-9).</summary>
    public static string PlayerMessage(TableView view, string? actionId) =>
        JsonSerializer.Serialize(new { view, actionId }, Json);

    /// <summary>One audit-stream record: the event wrapped with its stream identity + version.</summary>
    public static string EventEnvelope(string tableId, long version, IGameEvent evt) =>
        JsonSerializer.Serialize(
            new
            {
                streamId = tableId,
                version,
                type = evt.GetType().Name,
                data = JsonSerializer.SerializeToElement(evt, evt.GetType(), Json),
            },
            Json);
}
