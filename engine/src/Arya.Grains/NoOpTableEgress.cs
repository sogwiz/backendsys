using Arya.Grains.Abstractions;

namespace Arya.Grains;

/// <summary>
/// The dev/default egress: drops the batch. Used when no broker is wired (dev
/// silo boot, grain unit tests that don't assert egress). Production registers
/// the Kafka+Redis adapter; tests that assert egress register a recording one.
/// </summary>
public sealed class NoOpTableEgress : ITableEgress
{
    public Task Publish(EgressBatch batch, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
