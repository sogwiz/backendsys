namespace Arya.Archive;

/// <summary>One archived audit record, placed under its Hive-style partition.</summary>
public sealed record ArchiveRecord(string Partition, string TableId, long Version, string Type, string Envelope);

/// <summary>
/// The archive sink port (U11). The .NET <see cref="ArchiveConsumer"/> depends on
/// this, never on a concrete store — production can be S3/MinIO, the reference impl
/// is the local filesystem, tests use an in-memory sink. (The PRIMARY production
/// path is the managed MSK Connect S3 Sink; this .NET consumer is the alternative.)
/// </summary>
public interface IArchiveSink
{
    Task Write(ArchiveRecord record, CancellationToken cancellationToken = default);
}

/// <summary>
/// The cold-storage partition layout, shared verbatim by the .NET consumer, the
/// MSK Connect S3 Sink, and the Glue/Athena DDL: <c>dt=&lt;date&gt;/table_id=&lt;id&gt;</c>.
/// Day-first so old partitions tier to Glacier by date; table-second so analytics
/// can scan a single table cheaply.
/// </summary>
public static class ArchivePartition
{
    public static string For(DateTime utcDate, string tableId) => $"dt={utcDate:yyyy-MM-dd}/table_id={tableId}";
}
