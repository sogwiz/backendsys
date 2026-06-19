using Arya.Messaging;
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
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        KafkaConsumerLoop.Run(
            options.BootstrapServers, options.Topic, options.GroupId, options.TransientBackoff,
            // a throwing route (transient DB failure) rewinds; the (stream_id, version) anchor keeps reprocessing idempotent
            async (result, ct) => { await router.Route(result.Message.Value, ct); return true; },
            logger, stoppingToken);
}
