using System.Text.Json;
using Arya.Messaging;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Arya.Archive;

public sealed class ArchiveConsumerOptions
{
    public string BootstrapServers { get; set; } = "127.0.0.1:9092";
    public string Topic { get; set; } = "table.events";
    public string GroupId { get; set; } = "arya-archive";
    public TimeSpan TransientBackoff { get; set; } = TimeSpan.FromMilliseconds(250);
}

/// <summary>
/// The long-term event archive consumer (U11) — a <b>dedicated consumer group</b>
/// on the full <c>table.events</c> stream with its own offset, so a slow or stopped
/// archive can never stall the ledger/lobby/egress consumers or the turn path
/// (R12, KTD-11). Persists every event at full fidelity — including the audit-only
/// <c>HandRevealed</c> (hole cards + raw seed) — to immutable cold storage,
/// partitioned <c>dt=&lt;date&gt;/table_id=&lt;id&gt;</c>, for the analytics team:
/// table-health profiles, player-behavior, and collusion/cheating detection.
///
/// The primary production sink is the managed MSK Connect S3 Sink; this is the .NET
/// alternative behind <see cref="IArchiveSink"/>.
/// </summary>
public sealed class ArchiveConsumer(
    IArchiveSink sink,
    ArchiveConsumerOptions options,
    ILogger<ArchiveConsumer> logger,
    Func<DateTime>? utcNow = null) : BackgroundService
{
    private readonly Func<DateTime> _utcNow = utcNow ?? (() => DateTime.UtcNow);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        KafkaConsumerLoop.Run(
            options.BootstrapServers, options.Topic, options.GroupId, options.TransientBackoff,
            async (result, ct) => { await Archive(result.Message.Value, ct); return true; },
            logger, stoppingToken);

    /// <summary>Archive one audit envelope under its day/table partition (append-only, full fidelity).</summary>
    public async Task Archive(string envelopeJson, CancellationToken cancellationToken = default)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(envelopeJson);
        }
        catch (JsonException)
        {
            // our own egress always emits valid envelopes; never block the archive on a poison record
            logger.LogWarning("Dropping unparseable archive event");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            var tableId = root.GetProperty("streamId").GetString()!;
            var version = root.GetProperty("version").GetInt64();
            var type = root.GetProperty("type").GetString()!;
            var partition = ArchivePartition.For(_utcNow(), tableId);
            await sink.Write(new ArchiveRecord(partition, tableId, version, type, envelopeJson), cancellationToken);
        }
    }
}
