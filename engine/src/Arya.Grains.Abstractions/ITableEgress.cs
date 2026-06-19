using Arya.Domain.Events;

namespace Arya.Grains.Abstractions;

/// <summary>
/// One mutation's egress: the immutable engine events (for the `table.events`
/// audit topic, stamped with a monotonic stream version) plus the public
/// <see cref="TableView"/> (hole cards stripped, R7) to fan to players,
/// correlated by the originating <see cref="ActionId"/> (KTD-9).
/// </summary>
public sealed record EgressBatch(
    string TableId,
    long FirstVersion,
    IReadOnlyList<IGameEvent> Events,
    TableView View,
    string? ActionId);

/// <summary>
/// The egress port (U7) — the grain depends on this, never on Kafka/Redis
/// directly. The production adapter (`KafkaRedisTableEgress`) produces events to
/// `table.events` and publishes the player view to Redis `updates:&lt;table&gt;`;
/// the dev/test default is a no-op / recording implementation.
///
/// The grain calls <see cref="Publish"/> **before** persisting its snapshot
/// (emit-then-persist): events reach the durable log first, so a crash before
/// persist re-emits the same <c>(table_id, version)</c> on reprocess, which
/// downstream consumers dedupe (KTD-5/KTD-7) — at-least-once, never lost.
/// </summary>
public interface ITableEgress
{
    Task Publish(EgressBatch batch, CancellationToken cancellationToken = default);
}
