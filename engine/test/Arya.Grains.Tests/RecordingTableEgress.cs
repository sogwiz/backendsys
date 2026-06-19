using System.Collections.Concurrent;
using Arya.Grains.Abstractions;

namespace Arya.Grains.Tests;

/// <summary>
/// Test egress that records published batches per table (the silo and test share
/// the process, so a static sink is readable from the test). Tests use unique
/// table ids to avoid cross-test interference.
/// </summary>
public sealed class RecordingTableEgress : ITableEgress
{
    private static readonly ConcurrentDictionary<string, ConcurrentQueue<EgressBatch>> Batches = new();

    public Task Publish(EgressBatch batch, CancellationToken cancellationToken = default)
    {
        Batches.GetOrAdd(batch.TableId, _ => new ConcurrentQueue<EgressBatch>()).Enqueue(batch);
        return Task.CompletedTask;
    }

    public static IReadOnlyList<EgressBatch> For(string tableId) =>
        Batches.TryGetValue(tableId, out var q) ? q.ToArray() : [];
}
