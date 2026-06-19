using System.Text.Json;
using Arya.Domain.Hand;
using Arya.Grains.Abstractions;

namespace Arya.Streaming;

/// <summary>
/// Parses the edge's action command (the JSON value on `table.commands`) into a
/// grain <see cref="ActionCommand"/>. The edge sends
/// <c>{tableId, userId, type, amount, actionId, ts}</c> (camelCase); the actor is
/// the authenticated <c>userId</c>, and the grain resolves the seat (U6a).
/// </summary>
public static class CommandCodec
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Parse an action command; returns null for a malformed/unknown message (poison).</summary>
    public static ActionCommand? ParseAction(string json)
    {
        WireCommand? msg;
        try
        {
            msg = JsonSerializer.Deserialize<WireCommand>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (msg is null || string.IsNullOrEmpty(msg.UserId) || string.IsNullOrEmpty(msg.Type))
        {
            return null;
        }

        if (!TryParseType(msg.Type, out var type))
        {
            return null;
        }

        return new ActionCommand
        {
            UserId = msg.UserId,
            Type = type,
            Amount = msg.Amount,
            ActionId = msg.ActionId,
        };
    }

    /// <summary>Map the edge's lowercase action string ("bet", "call", …) to <see cref="ActionType"/>.</summary>
    public static bool TryParseType(string value, out ActionType type) =>
        Enum.TryParse(value, ignoreCase: true, out type) && Enum.IsDefined(type);

    private sealed record WireCommand(string? TableId, string? UserId, string? Type, int? Amount, string? ActionId);
}
