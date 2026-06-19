using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arya.Lobby;

public sealed class LobbyConsumerOptions
{
    public string BootstrapServers { get; set; } = "127.0.0.1:9092";
    public string Topic { get; set; } = "table.events";
    public string GroupId { get; set; } = "arya-lobby";
    public TimeSpan TransientBackoff { get; set; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// The lobby projector's consumer (U9). Its own consumer group reads the full
/// `table.events` stream and updates the Redis read model — independent of the
/// ledger/egress, never on the turn path. Eventual consistency is fine; a
/// transient failure rewinds and reprocesses (status/players/hand are idempotent;
/// a re-applied pot is a negligible skew on an approximate lobby average).
/// </summary>
public sealed class LobbyConsumer(
    LobbyProjector projector,
    LobbyConsumerOptions options,
    ILogger<LobbyConsumer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            GroupId = options.GroupId,
            EnableAutoCommit = false,
            AutoOffsetReset = AutoOffsetReset.Earliest,
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(options.Topic);
        logger.LogInformation("Lobby consumer subscribed to {Topic} (group {GroupId})", options.Topic, options.GroupId);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string> result;
                try
                {
                    result = consumer.Consume(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (result?.Message is null)
                {
                    continue;
                }

                try
                {
                    await projector.Project(result.Message.Value, stoppingToken);
                    consumer.Commit(result);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Transient lobby projection failure — will reprocess");
                    consumer.Seek(result.TopicPartitionOffset);
                    await Task.Delay(options.TransientBackoff, stoppingToken);
                }
            }
        }
        finally
        {
            consumer.Close();
        }
    }
}
