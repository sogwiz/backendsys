using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arya.Ledger;

public sealed class LedgerConsumerOptions
{
    public string BootstrapServers { get; set; } = "127.0.0.1:9092";
    public string Topic { get; set; } = "table.events";
    public string GroupId { get; set; } = "arya-ledger";
    public TimeSpan TransientBackoff { get; set; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// The async Aurora ledger consumer (U8). Its own consumer group reads the full
/// `table.events` stream and routes money boundaries to the ledger — never on the
/// turn path (R4). Manual offset commit: a transient DB failure leaves the offset
/// uncommitted and reprocesses; the ledger's <c>(stream_id, version)</c> anchor
/// makes that idempotent (no double-credit).
/// </summary>
public sealed class LedgerConsumer(
    LedgerEventRouter router,
    LedgerConsumerOptions options,
    ILogger<LedgerConsumer> logger) : BackgroundService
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
        logger.LogInformation("Ledger consumer subscribed to {Topic} (group {GroupId})", options.Topic, options.GroupId);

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
                    await router.Route(result.Message.Value, stoppingToken);
                    consumer.Commit(result);
                }
                catch (Exception ex)
                {
                    // transient DB failure: leave the offset uncommitted and reprocess (idempotent anchor)
                    logger.LogError(ex, "Transient ledger write failure — will reprocess");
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
