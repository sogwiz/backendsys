using System.Collections.Concurrent;
using Arya.Archive;
using Arya.Domain.Cards;
using Arya.Domain.Events;
using Arya.Domain.Hand;
using Arya.Ledger;
using Arya.Lobby;
using Arya.Streaming;
using Microsoft.Extensions.Logging.Abstractions;

namespace Arya.Integration.Tests;

/// <summary>
/// The event archive (U11) — Docker-free: the consumer's archive logic over an
/// in-memory sink. The real-Kafka path reuses the same shared KafkaConsumerLoop
/// the EndToEndTests already exercise; here we prove full fidelity, the partition
/// layout, and consumer-group isolation.
/// </summary>
public sealed class ArchiveConsumerTests
{
    private sealed class InMemoryArchiveSink : IArchiveSink
    {
        public ConcurrentQueue<ArchiveRecord> Records { get; } = new();

        public Task Write(ArchiveRecord record, CancellationToken cancellationToken = default)
        {
            Records.Enqueue(record);
            return Task.CompletedTask;
        }
    }

    private static readonly DateTime FixedDay = new(2026, 6, 19, 13, 0, 0, DateTimeKind.Utc);

    private static ArchiveConsumer Consumer(IArchiveSink sink) =>
        new(sink, new ArchiveConsumerOptions(), NullLogger<ArchiveConsumer>.Instance, () => FixedDay);

    [Fact]
    public async Task ArchivesHandRevealed_AtFullFidelity_PartitionedByDayAndTable()
    {
        var sink = new InMemoryArchiveSink();

        // the audit-only event: contesting hole cards + the raw shuffle seed
        var revealed = new HandRevealed(
            [new RevealedHand(0, "alice", [new Card(14, Suit.Hearts), new Card(14, Suit.Spades)])],
            Seed: [1, 2, 3]);

        await Consumer(sink).Archive(EgressFormat.EventEnvelope("t42", 7, revealed));

        var rec = Assert.Single(sink.Records);
        Assert.Equal("dt=2026-06-19/table_id=t42", rec.Partition); // matches the Glue/Athena DDL
        Assert.Equal("t42", rec.TableId);
        Assert.Equal(7, rec.Version);
        Assert.Equal("HandRevealed", rec.Type);

        // full fidelity: the hole cards (rank 14 = ace) and the seed survive into the archive
        Assert.Contains("\"rank\":14", rec.Envelope);
        Assert.Contains("\"seed\"", rec.Envelope);
    }

    [Fact]
    public async Task ArchivesEveryEventType_NotJustMoneyBoundaries()
    {
        var sink = new InMemoryArchiveSink();
        var consumer = Consumer(sink);

        // unlike the ledger (PotAwarded only) / lobby (a few types), the archive keeps everything
        await consumer.Archive(EgressFormat.EventEnvelope("t1", 1, new HandStarted(1, 0, [9, 9])));
        await consumer.Archive(EgressFormat.EventEnvelope("t1", 2, new PlayerBet(0, 50)));
        await consumer.Archive(EgressFormat.EventEnvelope("t1", 3, new StreetDealt(Phase.Flop, [])));

        Assert.Equal(3, sink.Records.Count);
        Assert.All(sink.Records, r => Assert.Equal("dt=2026-06-19/table_id=t1", r.Partition));
    }

    [Fact]
    public void ArchiveConsumer_UsesItsOwnConsumerGroup_IsolatedFromLedgerAndLobby()
    {
        // distinct groups => independent Kafka offsets => a slow/stopped archive can't
        // stall the ledger/lobby/egress consumers or the turn path (KTD-11).
        Assert.Equal("arya-archive", new ArchiveConsumerOptions().GroupId);
        Assert.NotEqual(new LedgerConsumerOptions().GroupId, new ArchiveConsumerOptions().GroupId);
        Assert.NotEqual(new LobbyConsumerOptions().GroupId, new ArchiveConsumerOptions().GroupId);
    }
}
