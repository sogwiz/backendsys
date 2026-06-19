using Arya.Grains.Abstractions;
using Microsoft.Extensions.Logging;

namespace Arya.Streaming;

/// <summary>What the consumer should do with a message's offset after routing.</summary>
public enum RouteOutcome
{
    /// <summary>Applied or validly rejected by the grain — commit the offset.</summary>
    Processed,

    /// <summary>Malformed/poison message — commit to skip (never persisted; can't succeed on retry).</summary>
    Skipped,

    /// <summary>Transient failure (grain unavailable / persist failed) — do NOT commit; reprocess.</summary>
    Transient,
}

/// <summary>
/// Routes a `table.commands` message to its table grain. The grain resolves the
/// seat from the command's <c>userId</c> (U6a) and persists before returning
/// (persist-before-ack, U5) — so this router only returns the offset disposition
/// **after** <see cref="ITableGrain.Apply"/> has completed.
/// </summary>
public sealed class CommandRouter(Func<string, ITableGrain> tableGrain, ILogger<CommandRouter> logger)
{
    public async Task<RouteOutcome> Route(string tableId, string json)
    {
        var command = CommandCodec.ParseAction(json);
        if (command is null)
        {
            logger.LogWarning("Dropping unparseable command for table {TableId}", tableId);
            return RouteOutcome.Skipped;
        }

        try
        {
            var result = await tableGrain(tableId).Apply(command);
            if (!result.Ok)
            {
                // A validation rejection (out-of-turn, not-seated, …) is terminal — the command
                // was processed and won't succeed on replay, so the offset still commits.
                logger.LogInformation("Table {TableId} rejected action: {Error}", tableId, result.Error);
            }

            return RouteOutcome.Processed;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Transient failure applying command to table {TableId} — will reprocess", tableId);
            return RouteOutcome.Transient;
        }
    }
}
