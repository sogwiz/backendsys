using Confluent.Kafka;
using Microsoft.Extensions.Logging;

namespace Arya.Messaging;

/// <summary>Shared Kafka consume → handle → commit-or-rewind loop.</summary>
public static class KafkaConsumerLoop
{
    /// <summary>
    /// The one durable-before-process consumer loop behind every engine consumer
    /// (commands, ledger, lobby). Auto-commit is off: the offset is committed
    /// <b>only after</b> <paramref name="handle"/> reports success, so a failure
    /// rewinds the partition and the message reprocesses (idempotently, by design
    /// of each handler) after <paramref name="transientBackoff"/>.
    ///
    /// <paramref name="handle"/> returns <c>true</c> to commit (handled, or
    /// deliberately skipped) and <c>false</c> to rewind. A throwing handler is
    /// treated as <c>false</c> — a transient failure to retry, not a poison-pill
    /// drop. Messages for one key stay ordered within a partition.
    /// </summary>
    public static async Task Run(
        string bootstrapServers,
        string topic,
        string groupId,
        TimeSpan transientBackoff,
        Func<ConsumeResult<string, string>, CancellationToken, Task<bool>> handle,
        ILogger logger,
        CancellationToken stoppingToken)
    {
        var config = new ConsumerConfig
        {
            BootstrapServers = bootstrapServers,
            GroupId = groupId,
            EnableAutoCommit = false, // we commit only after the handler succeeds
            AutoOffsetReset = AutoOffsetReset.Earliest,
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(topic);
        logger.LogInformation("Consumer subscribed to {Topic} (group {GroupId})", topic, groupId);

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

                bool commit;
                try
                {
                    commit = await handle(result, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    // transient handler failure: leave the offset uncommitted and reprocess
                    logger.LogError(ex, "Handler failed on {Topic} — will reprocess", topic);
                    commit = false;
                }

                if (commit)
                {
                    consumer.Commit(result);
                }
                else
                {
                    // Uncommitted: rewind so the same offset re-delivers, after a short backoff.
                    consumer.Seek(result.TopicPartitionOffset);
                    await Task.Delay(transientBackoff, stoppingToken);
                }
            }
        }
        finally
        {
            consumer.Close();
        }
    }
}
