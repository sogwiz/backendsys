namespace Arya.Archive;

/// <summary>
/// Dependency-free reference sink: append-only NDJSON under the partition layout,
/// mirroring what the MSK Connect S3 Sink lands in object storage. Immutable
/// history — records are only ever appended, never rewritten.
/// </summary>
public sealed class FileSystemArchiveSink(string rootDirectory) : IArchiveSink
{
    public async Task Write(ArchiveRecord record, CancellationToken cancellationToken = default)
    {
        var dir = Path.Combine(rootDirectory, record.Partition);
        Directory.CreateDirectory(dir);
        await File.AppendAllTextAsync(Path.Combine(dir, "events.ndjson"), record.Envelope + "\n", cancellationToken);
    }
}
