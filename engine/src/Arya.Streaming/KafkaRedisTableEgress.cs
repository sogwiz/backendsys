using Arya.Grains.Abstractions;
using Confluent.Kafka;
using StackExchange.Redis;

namespace Arya.Streaming;

/// <summary>
/// Production egress (U7): produces each event to the `table.events` audit topic
/// (keyed by `table_id`, so a table's events stay ordered in one partition) and
/// sharded-publishes the public view to Redis `updates:&lt;table&gt;` — the channel
/// the edge's RedisShardedBus consumes (SSUBSCRIBE), correlated by action id.
/// </summary>
public sealed class KafkaRedisTableEgress(IProducer<string, string> kafka, IConnectionMultiplexer redis)
    : ITableEgress
{
    public async Task Publish(EgressBatch batch, CancellationToken cancellationToken = default)
    {
        // Audit: one record per event, in order (awaited serially -> single-partition order).
        for (int i = 0; i < batch.Events.Count; i++)
        {
            var envelope = EgressFormat.EventEnvelope(batch.TableId, batch.FirstVersion + i, batch.Events[i]);
            await kafka.ProduceAsync(
                EgressFormat.EventsTopic,
                new Message<string, string> { Key = batch.TableId, Value = envelope },
                cancellationToken);
        }

        // Player egress: sharded publish to updates:<table> (matches the edge's SSUBSCRIBE).
        var channel = RedisChannel.Sharded(EgressFormat.RedisChannel(batch.TableId));
        await redis.GetSubscriber().PublishAsync(channel, EgressFormat.PlayerMessage(batch.View, batch.ActionId));
    }
}
