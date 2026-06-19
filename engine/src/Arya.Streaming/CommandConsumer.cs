using Arya.Grains.Abstractions;
using Arya.Messaging;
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

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        KafkaConsumerLoop.Run(
            options.BootstrapServers, options.Topic, options.GroupId, options.TransientBackoff,
            async (result, _) => ShouldCommit(await _router.Route(result.Message.Key, result.Message.Value)),
            logger, stoppingToken);
}
