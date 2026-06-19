using Arya.Messaging;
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
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        KafkaConsumerLoop.Run(
            options.BootstrapServers, options.Topic, options.GroupId, options.TransientBackoff,
            // a throwing projection rewinds; re-applied status/players/hand are idempotent (a re-applied pot is negligible skew)
            async (result, ct) => { await projector.Project(result.Message.Value, ct); return true; },
            logger, stoppingToken);
}
