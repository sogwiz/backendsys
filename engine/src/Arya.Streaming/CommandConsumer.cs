using Arya.Grains.Abstractions;
using Confluent.Kafka;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arya.Streaming;

public sealed class CommandConsumerOptions
{
    public string BootstrapServers { get; set; } = "127.0.0.1:9092";
    public string Topic { get; set; } = "table.commands";
    public string GroupId { get; set; } = "arya-engine";

    /// <summary>Backoff before re-consuming after a transient grain failure.</summary>
    public TimeSpan TransientBackoff { get; set; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// Consumes `table.commands` and routes each to its table grain (U6). Manual
/// offset commit: the offset is committed **only after the grain has applied and
/// persisted** the command (R2 — durable-before-process at ingress). A transient
/// failure leaves the offset uncommitted and rewinds, so the command reprocesses
/// (idempotently, KTD-7). The partition key is `table_id`, so commands for a
/// table stay ordered within one partition.
/// </summary>
public sealed class CommandConsumer(
    IGrainFactory grains,
    CommandConsumerOptions options,
    ILogger<CommandConsumer> logger,
    ILogger<CommandRouter> routerLogger) : BackgroundService
{
    private readonly CommandRouter _router = new(id => grains.GetGrain<ITableGrain>(id), routerLogger);

    /// <summary>The offset is committed for every outcome except a transient failure.</summary>
    public static bool ShouldCommit(RouteOutcome outcome) => outcome != RouteOutcome.Transient;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = options.BootstrapServers,
            GroupId = options.GroupId,
            EnableAutoCommit = false, // we commit only after the grain persists
            AutoOffsetReset = AutoOffsetReset.Earliest,
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(options.Topic);
        logger.LogInformation("Command consumer subscribed to {Topic} (group {GroupId})", options.Topic, options.GroupId);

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

                var outcome = await _router.Route(result.Message.Key, result.Message.Value);

                if (ShouldCommit(outcome))
                {
                    consumer.Commit(result);
                }
                else
                {
                    // Uncommitted: rewind so the same offset re-delivers, after a short backoff.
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
