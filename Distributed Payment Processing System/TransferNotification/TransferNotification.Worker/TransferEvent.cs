using System.Text.Json;
using System.Text.Json.Serialization;

namespace TransferNotification.Worker;

// The consumer owns its versioned wire contract, not the Transfer domain model.
public sealed record TransferEvent(
    [property: JsonRequired] int SchemaVersion,
    [property: JsonRequired] Guid EventId,
    [property: JsonRequired] Guid TransferId,
    [property: JsonRequired] long TransferVersion,
    [property: JsonRequired] string Status,
    [property: JsonRequired] DateTimeOffset OccurredAt)
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    [JsonIgnore]
    public bool IsTerminal => Status is "Succeeded" or "Failed" or "Rejected" or "Cancelled";
    private static readonly HashSet<string> Statuses = new(StringComparer.Ordinal)
    {
        "Created", "Processing", "FundsReserved", "FundsDebited", "CompensationPending",
        "Succeeded", "Failed", "Rejected", "Cancelled"
    };

    public static TransferEvent Parse(string? key, string? json)
    {
        var message = json is null ? null : JsonSerializer.Deserialize<TransferEvent>(json, Options);
        if (message is null || message.SchemaVersion != 1 || message.EventId == Guid.Empty ||
            message.TransferId == Guid.Empty || message.TransferVersion < 0 ||
            message.OccurredAt == default || !Statuses.Contains(message.Status) ||
            !Guid.TryParseExact(key, "D", out var id) || id != message.TransferId)
            throw new InvalidDataException("Invalid transfer status event or partition key.");

        return message;
    }
}
