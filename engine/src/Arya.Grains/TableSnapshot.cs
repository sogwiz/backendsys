using System.Text.Json;
using Arya.Domain.Hand;

namespace Arya.Grains;

/// <summary>
/// The persisted grain snapshot (KTD-3). Orleans serializes only this thin
/// wrapper — the pure domain <see cref="TableState"/> is held as a JSON blob so
/// the Domain project stays free of any Orleans/serialization coupling. Recovery
/// restores the last snapshot; there is no Kafka event-replay (Kafka is audit).
/// </summary>
[GenerateSerializer]
public sealed class TableSnapshot
{
    [Id(0)]
    public string? Json { get; set; }
}

/// <summary>Serializes the domain <see cref="TableState"/> to/from the snapshot JSON blob.</summary>
public static class TableStateCodec
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.General);

    public static string Serialize(TableState state) => JsonSerializer.Serialize(state, Options);

    public static TableState Deserialize(string json) =>
        JsonSerializer.Deserialize<TableState>(json, Options)
        ?? throw new InvalidOperationException("snapshot JSON deserialized to null");
}
